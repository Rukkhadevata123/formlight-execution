using System.Diagnostics;
using Formlight.Execution.Recovery;
using Formlight.Execution.Patching;
using Formlight.Execution;
using static Check;

internal static class RecoveryStorageChecks
{
    private static string Edit(string from, string to)
    {
        return $"""
            *** Begin Patch
            *** Update File: storage-check.txt
            @@
            -{from}
            +{to}
            *** End Patch
            """;
    }

    internal static async Task RunAsync(WorkspaceLocation original, DirectoryInfo fixture, CancellationToken token)
    {
        CheckByteCapacity();
        var location = original with { RecoveryDirectory = Path.Combine(fixture.FullName, "history") };
        var workspace = new ProjectWorkspace(location.ProjectRoot);
        var store = new RecoveryStore(Guid.CreateVersion7(), location);
        var patches = new PatchService(workspace, store, CancellationToken.None);
        var session = new LocalRecoverySession(workspace, patches, store, CancellationToken.None);

        var file = Path.Combine(workspace.Root, "storage-check.txt");
        await File.WriteAllTextAsync(file, "original\n", token);
        var edit = await patches.ApplyAsync(Edit("original", "edited"), false, token);
        var changeId = edit.Commit!.ChangeId;
        var manifest = Path.Combine(location.RecoveryDirectory, changeId.ToString("N"), RecoveryStore.ManifestFileName);
        var originalManifest = await File.ReadAllBytesAsync(manifest, token);

        await CheckLinkedDirectoryAsync(fixture, location, patches, token);
        await AssertOriginalRecordAsync();
        await CheckFullStoreAsync();

        async Task AssertOriginalRecordAsync()
        {
            Assert((await File.ReadAllBytesAsync(file, token)).AsSpan().SequenceEqual("edited\n"u8), "Rejected operation preserves the edited project bytes.");
            Assert((await File.ReadAllBytesAsync(manifest, token)).SequenceEqual(originalManifest), "Original manifest bytes are unchanged.");
            var record = await store.LoadAsync(changeId, token);
            Assert(record.Backups.Single().Bytes.AsSpan().SequenceEqual("original\n"u8), "Original backup remains readable and intact.");
        }

        async Task CheckFullStoreAsync()
        {
            var history = location.RecoveryDirectory;
            var guard = new RecoveryStorageGuard(location);
            var usage = guard.Inspect(1, token);
            Assert(usage == new RecoveryStorageUsage(originalManifest.Length + "original\n"u8.Length, 1),
                "The committed manifest and backup consume one slot and their actual byte lengths.");

            // Unknown entries also occupy slots. The quota applies to the new record needed for an undo.
            for (var i = 1; i < RecoveryStorageLimits.MaxRecordSlots; i++)
            {
                token.ThrowIfCancellationRequested();
                File.WriteAllBytes(Path.Combine(history, $"occupied-{i}"), []);
            }
            var entries = Directory.GetFileSystemEntries(history).ToHashSet(StringComparer.Ordinal);
            var preparation = await session.PrepareAsync(changeId, token);
            try
            {
                await session.RestoreAsync(preparation, token);
                throw new InvalidOperationException("A restore at the record-slot limit was accepted.");
            }
            catch (IOException error) when (error.Message.Contains("no free record slots", StringComparison.Ordinal)) { }
            Assert(entries.SetEquals(Directory.EnumerateFileSystemEntries(history)), "Quota rejection leaves every entry in place.");
            await AssertOriginalRecordAsync();

            File.Delete(Path.Combine(history, "occupied-1"));
            var retry = await session.PrepareAsync(changeId, token);
            var restored = await session.RestoreAsync(retry, token);
            Assert(restored.ChangeId != changeId && restored.State == "Committed", "The last free slot accepts a new undo record.");
            Assert((await File.ReadAllBytesAsync(file, token)).AsSpan().SequenceEqual("original\n"u8), "Retry restores the original project bytes.");
        }
    }

    private static void CheckByteCapacity()
    {
        const int remaining = 512;
        var usage = new RecoveryStorageUsage(RecoveryStorageLimits.MaxStoreBytes - remaining, 1);
        usage.EnsureCanAdd(remaining);
        try
        {
            usage.EnsureCanAdd(remaining + 1);
            throw new InvalidOperationException("A record exceeding the byte budget by one byte was accepted.");
        }
        catch (IOException error) when (error.Message.Contains("byte capacity", StringComparison.Ordinal)) { }

        // Replacing a manifest temporarily requires space for both the old and the new file.
        usage.EnsureCanReplaceManifest(remaining, remaining, remaining);
        try
        {
            usage.EnsureCanReplaceManifest(remaining, remaining, remaining + 1);
            throw new InvalidOperationException("Replacement used the old manifest's bytes as free space.");
        }
        catch (IOException error) when (error.Message.Contains("temporary manifest", StringComparison.Ordinal)) { }
    }

    private static async Task CheckLinkedDirectoryAsync(DirectoryInfo fixture, WorkspaceLocation location, PatchService patches, CancellationToken token)
    {
        var outside = fixture.CreateSubdirectory("target");
        var marker = Path.Combine(outside.FullName, "marker");
        await File.WriteAllTextAsync(marker, "untouched", token);
        var history = location.RecoveryDirectory;
        var entries = Directory.GetFileSystemEntries(history).ToHashSet(StringComparer.Ordinal);
        var link = Path.Combine(history, "linked");
        if (OperatingSystem.IsWindows())
        {
            // Junctions work without Developer Mode. Both relative paths belong to this fixture.
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), @"/d /c mklink /J linked ..\target")
            {
                WorkingDirectory = history,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync(token);
            Assert(process.ExitCode == 0, "Windows created the junction fixture.");
        }
        else
        {
            Directory.CreateSymbolicLink(link, outside.FullName);
        }
        try
        {
            Assert(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint), "The fixture contains a real link.");
            try
            {
                await patches.ApplyAsync(Edit("edited", "unexpected"), false, token);
                throw new InvalidOperationException("A patch wrote through recovery storage containing a directory link.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("rejects links", StringComparison.Ordinal)) { }
            var throughLink = location with { RecoveryDirectory = Path.Combine(link, "missing-history") };
            try
            {
                new RecoveryStorageGuard(throughLink).Inspect(1, token);
                throw new InvalidOperationException("Inspection accepted a missing store under a linked ancestor.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("rejects links", StringComparison.Ordinal)) { }
            Assert(await File.ReadAllTextAsync(marker, token) == "untouched" && outside.GetFileSystemInfos().Length == 1,
                "Link target contents are unchanged.");
            Assert(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint), "Rejection preserves the link itself.");
        }
        finally
        {
            Directory.Delete(link);
        }
        Assert(entries.SetEquals(Directory.EnumerateFileSystemEntries(history)), "The rejected patch neither created nor removed a record.");
    }
}
