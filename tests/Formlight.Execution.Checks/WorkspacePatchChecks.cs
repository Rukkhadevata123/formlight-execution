using System.Text.Json;
using System.Text.Json.Nodes;
using Formlight.Execution.Processes;
using Formlight.Execution.Recovery;
using Formlight.Execution.Patching;
using Formlight.Execution;
using static Check;
using static ExecutionScript;
using static Formlight.Execution.ExecutionRuntime;
using static WorkspaceFixture;

internal static class WorkspacePatchChecks
{
    private static readonly SessionCaller Owner = new("owner", "chat-a");
    private static readonly SessionCaller Other = new("owner", "chat-b");

    internal static async Task RunAsync(DirectoryInfo fixture, CancellationToken token)
    {
        using var roots = new WorkspaceFixture(fixture);
        var catalog = await roots.CreateCatalogAsync(token);
        var previous = await CheckWorktreesAsync(catalog, roots, token);
        var fresh = await WorkspaceCatalog.CreateAsync([new(Plain, [new(First, roots.PlainRoot)])],
            roots.Recovery, token, [roots.Settings]);
        await CheckRestartAsync(fresh, roots, previous, token);
        await CheckFaultsAsync(fresh, roots, token);
    }

    private static async Task CheckPreviewRevisionAsync(string root, ExecutionSession writer, ExecutionSession other,
        CancellationToken token)
    {
        const string patch = """
            *** Begin Patch
            *** Add File: new.txt
            +never written
            *** Update File: revision.txt
            @@
            -before
            +after
            *** Update File: moving.txt
            *** Move to: moved.txt
            *** End Patch
            """;
        var path = Path.Combine(root, "revision.txt");
        var moving = Path.Combine(root, "moving.txt");
        var moved = Path.Combine(root, "moved.txt");
        var added = Path.Combine(root, "new.txt");
        const string original = "before\n1\n2\n3\n4\n5\n6\n7\n8\n9\nold\n";
        var changed = original.Replace("old", "new", StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, original, token);
        await File.WriteAllTextAsync(moving, "move", token);
        var preview = (await writer.ApplyPatch(patch, true, token).Completion).Value!;
        var revision = preview.Revision ?? throw new InvalidOperationException("Missing patch revision.");
        Assert((await other.ApplyPatch(patch, false, token, revision).Completion).Outcome == CallOutcome.Conflict,
            "Revision crossed session boundaries.");
        Assert((await writer.ApplyPatch(patch.Replace("+after", "+different", StringComparison.Ordinal),
            false, token, revision).Completion).Outcome == CallOutcome.Conflict, "Different patch reused a revision.");
        await File.WriteAllTextAsync(path, changed, token);
        var fresh = (await writer.ApplyPatch(patch, true, token).Completion).Value!;
        Assert(preview.Diff == fresh.Diff && fresh.Revision != revision, "An edit outside display context must change the revision.");
        Assert((await writer.ApplyPatch(patch, false, token, revision).Completion).Outcome == CallOutcome.Conflict &&
            await File.ReadAllTextAsync(path, token) == changed && !File.Exists(added) && File.Exists(moving),
            "A stale batch changed files.");
        await File.WriteAllTextAsync(moved, "occupied", token);
        Assert((await writer.ApplyPatch(patch, false, token, fresh.Revision).Completion).Outcome == CallOutcome.Conflict &&
            !File.Exists(added) && await File.ReadAllTextAsync(moved, token) == "occupied", "Move destination was overwritten.");
    }

    private static async Task<Guid> CheckWorktreesAsync(WorkspaceCatalog catalog, WorkspaceFixture roots, CancellationToken token)
    {
        await using var runtime = new ExecutionRuntime(catalog, BashExecutable.Find(null), 8, TimeSpan.FromMinutes(1));
        var reader = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.ReadOnly, token);
        var bash = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.Bash, token);
        var writer = await runtime.OpenAsync(Repo, First, Other, SessionAccess.Patch, token);
        var a = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.Bash | SessionAccess.Patch, token);
        var b = await runtime.OpenAsync(Repo, Second, Other, SessionAccess.Bash | SessionAccess.Patch, token);
        var historyA = runtime.Recovery(Repo, First);
        var historyB = runtime.Recovery(Repo, Second);
        await CheckPreviewRevisionAsync(roots.FirstRoot, writer, a, token);
        Assert((await historyA.ListAsync(token)).IsEmpty, "A stale preview created a recovery record.");
        Assert((await reader.ApplyPatch(EditFirst, false, token).Completion).Outcome == CallOutcome.Rejected
            && (await bash.ApplyPatch(EditFirst, false, token).Completion).Outcome == CallOutcome.Rejected
            && (await writer.Bash("exit 0", token: token).Completion).Outcome == CallOutcome.Rejected
            && !Directory.Exists(roots.Recovery), "The host grants read, Bash and patch access independently.");

        var held = bash.Bash("""
            : > patch.ready
            while [[ ! -f patch.go ]]; do sleep 0.02; done
            """, token: token);
        await WaitForMarkerAsync(roots.FirstRoot, "patch", token);
        var queued = writer.ApplyPatch(EditFirst, false, token);
        var second = await EditAndTestAsync(b, false, token);
        await VerifyEditAsync(roots, historyB, roots.SecondRoot, second, "task-b", "second", token);
        Assert(queued.Phase == CallPhase.Queued && !held.Completion.IsCompleted && await runtime.CancelAsync(queued.Key),
            "B finished while A held its workspace and a second A session waited.");
        Assert(await queued.Completion is { Outcome: CallOutcome.Cancelled, Patch: null }
            && (await historyA.ListAsync(token)).IsEmpty && Directory.GetDirectories(roots.Recovery).Length == 1,
            "A queued cancellation creates no history, even in a shared store.");
        await File.WriteAllTextAsync(Path.Combine(roots.FirstRoot, "patch.go"), "", token);
        Assert((await held.Completion).Value?.ExitCode == 0, "Cancelling a patch did not affect the running command.");
        var first = await EditAndTestAsync(a, true, token);
        await VerifyEditAsync(roots, historyA, roots.FirstRoot, first, "task-a", "first", token);
        Assert(first.RunId == runtime.RunId && second.RunId == runtime.RunId && first.ChangeId != second.ChangeId,
            "The two workspaces share a run but have distinct recovery records.");
        Assert((await writer.ApplyPatch(EditFirst, false, token).Completion).Outcome == CallOutcome.Conflict,
            "An obsolete patch context is a conflict.");
        await RejectAsync<JsonException>(() => historyA.PrepareAsync(second.ChangeId, token));
        var otherReview = await historyB.PrepareAsync(second.ChangeId, token);
        await RejectAsync<InvalidOperationException>(() => historyA.RestoreAsync(otherReview, token));
        await CheckBranchChangeAsync(roots, historyA, first, a, writer, token);

        var review = await historyA.PrepareAsync(first.ChangeId, token);
        var restored = await historyA.RestoreAsync(review, token).WaitAsync(token);
        Assert(restored.State == "Committed" && restored.ChangeId != first.ChangeId
            && restored.SourceChangeId == first.ChangeId && (await historyA.ListAsync(token)).Length == 2,
            "One confirmation records one inverse patch without reacquiring the same lock.");
        var inverse = await ReadManifestAsync(roots, restored.ChangeId, token);
        Assert(inverse.Workspace == (await ReadManifestAsync(roots, first.ChangeId, token)).Workspace,
            "The inverse record retains the same workspace binding.");
        Assert((await File.ReadAllBytesAsync(Path.Combine(roots.FirstRoot, "target.txt"), token)).AsSpan()
            .SequenceEqual("header\nbase\n"u8) && await GitAsync(roots.FirstRoot, token, "diff") == "",
            "Restoration reproduced the original bytes in A.");
        await VerifyEditAsync(roots, historyB, roots.SecondRoot, second, "task-b", "second", token);
        Assert(await GitAsync(roots.MainRoot, token, "status", "--porcelain") == ""
            && await GitAsync(roots.MainRoot, token, "branch", "--show-current") == "main",
            "The primary worktree is untouched.");
        return await CheckReplacementAsync(runtime, roots, token);
    }

    private static async Task VerifyEditAsync(WorkspaceFixture roots, LocalRecoverySession history, string root,
        PatchReceipt receipt, string branch, string expected, CancellationToken token)
    {
        var diff = await GitAsync(root, token, "diff", "--unified=0", "--", "target.txt");
        Assert(await GitAsync(root, token, "branch", "--show-current") == branch
            && diff.ReplaceLineEndings("\n").EndsWith($"\n-base\n+{expected}", StringComparison.Ordinal)
            && await GitAsync(root, token, "diff", "--cached") == ""
            && await GitAsync(root, token, "show", ":target.txt") == "header\nbase",
            "Only the working copy's second line changed, leaving its branch and index intact.");
        Assert(await File.ReadAllTextAsync(Path.Combine(root, "build", "result"), token) == expected + "\n",
            "Both worktrees have independent output directories.");
        var row = (await history.ListAsync(token)).Single();
        Assert(row.ChangeId == receipt.ChangeId && row.RecordRunId == receipt.RunId && row.State == "Committed",
            "The local history contains only this workspace's change.");
        var record = await ReadManifestAsync(roots, receipt.ChangeId, token);
        Assert(record.SchemaVersion == 2 && record.ProjectRoot == root && record.Workspace.Head == "refs/heads/" + branch
            && record.Workspace.Identity == RecoveryFileSystem.DirectoryIdentity(root), "The record identifies the workspace.");
        var backup = Path.Combine(roots.Recovery, receipt.ChangeId.ToString("N"), record.Paths.Single().BackupFile!);
        Assert((await File.ReadAllBytesAsync(backup, token)).AsSpan().SequenceEqual("header\nbase\n"u8),
            "The backup contains the exact original bytes.");
    }

    private static async Task CheckBranchChangeAsync(WorkspaceFixture roots, LocalRecoverySession history,
        PatchReceipt receipt, ExecutionSession a, ExecutionSession writer, CancellationToken token)
    {
        var root = roots.FirstRoot;
        var stale = await history.PrepareAsync(receipt.ChangeId, token);
        var holding = a.Bash("""
            : > checkout.ready
            while [[ ! -f checkout.go ]]; do sleep 0.02; done
            """, token: token);
        await WaitForMarkerAsync(root, "checkout", token);
        var confirmation = history.RestoreAsync(stale, token);
        var queued = writer.ApplyPatch("*** Begin Patch\n*** Add File: stale.txt\n+wrong\n*** End Patch", false, token);
        Assert(!confirmation.IsCompleted && queued.Phase == CallPhase.Queued, "Restore and patch wait behind Bash.");
        await GitAsync(root, token, "switch", "-q", "-c", "other");
        await File.WriteAllTextAsync(Path.Combine(root, "checkout.go"), "", token);
        Assert((await holding.Completion).Value?.ExitCode == 0, "The holding command exited.");
        await RejectAsync<WorkspaceConflictException>(() => confirmation);
        Assert(await queued.Completion is { Outcome: CallOutcome.Conflict, Patch: null }
            && !File.Exists(Path.Combine(root, "stale.txt")), "The queued patch cannot follow a checkout.");
        var review = await history.ReviewAsync(receipt.ChangeId, token);
        Assert(review.Preparation is null && review.Preview.Conflicts.Single().Reason == "WorkspaceChanged"
            && await File.ReadAllTextAsync(Path.Combine(root, "target.txt"), token) == "header\nfirst\n"
            && (await history.ListAsync(token)).Length == 1, "An identical file on another branch cannot authorize restoration.");
        await GitAsync(root, token, "switch", "-q", "task-a");
    }

    private static async Task<Guid> CheckReplacementAsync(ExecutionRuntime runtime, WorkspaceFixture roots, CancellationToken token)
    {
        var writer = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.Patch, token);
        const string remove = "*** Begin Patch\n*** Delete File: README.md\n*** End Patch";
        var deleted = await writer.ApplyPatch(remove, false, token).Completion;
        var id = deleted.Patch!.ChangeId;
        var history = runtime.Recovery(Plain, First);
        var stale = await history.PrepareAsync(id, token);
        // A deleted file is absent in both directories. File content alone cannot detect the substitution.
        Directory.Move(roots.PlainRoot, roots.PlainRoot + "-original");
        Directory.CreateDirectory(roots.PlainRoot);
        await RejectAsync<WorkspaceConflictException>(() => history.RestoreAsync(stale, token));
        Assert(!File.Exists(Path.Combine(roots.PlainRoot, "README.md")) && (await history.ListAsync(token)).Length == 1,
            "Replacing the root invalidates the review before another backup is created.");
        return id;
    }

    private static async Task CheckRestartAsync(WorkspaceCatalog catalog, WorkspaceFixture roots, Guid previous, CancellationToken token)
    {
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoring = false;
        await using var fresh = new ExecutionRuntime(catalog, BashExecutable.Find(null), 1, TimeSpan.FromMinutes(1),
            (stage, _) =>
            {
                if (!restoring || stage != PatchCommitStage.Installed)
                    return Task.CompletedTask;
                installed.TrySetResult();
                return release.Task.WaitAsync(token);
            });
        var history = fresh.Recovery(Plain, First);
        var review = await history.ReviewAsync(previous, token);
        Assert(review.Preparation is null && review.Preview.Conflicts.Single().Reason == "WorkspaceChanged",
            "Even a new run cannot apply history from the old directory to its replacement.");

        // Keep an old-format copy on disk. It must never grant permission to restore.
        var oldId = Guid.NewGuid();
        var copy = Directory.CreateDirectory(Path.Combine(roots.Recovery, oldId.ToString("N")));
        var oldFile = Path.Combine(copy.FullName, RecoveryStore.ManifestFileName);
        var old = JsonNode.Parse(RecoveryManifestJson.Serialize(await ReadManifestAsync(roots, previous, token)))!.AsObject();
        old.Remove("workspace");
        old["schemaVersion"] = 1;
        old["changeId"] = oldId;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(old);
        await File.WriteAllBytesAsync(oldFile, bytes, token);
        const string backup = "before-0000.bin";
        File.Copy(Path.Combine(roots.Recovery, previous.ToString("N"), backup), Path.Combine(copy.FullName, backup));
        await RejectAsync<JsonException>(() => history.PrepareAsync(oldId, token));
        Assert((await history.ListAsync(token)).Single(row => row.ChangeId == oldId).State == "Unavailable"
            && (await File.ReadAllBytesAsync(oldFile, token)).SequenceEqual(bytes), "Old records are preserved without migration.");

        var session = await fresh.OpenAsync(Plain, First, Owner, SessionAccess.Patch, token);
        var applied = await session.ApplyPatch("*** Begin Patch\n*** Add File: shutdown.txt\n+added\n*** End Patch", false, token).Completion;
        var preparation = await history.PrepareAsync(applied.Patch!.ChangeId, token);
        restoring = true;
        var restore = history.RestoreAsync(preparation, token);
        await installed.Task.WaitAsync(token);
        var stopping = fresh.DisposeAsync().AsTask();
        var drainedEarly = stopping.IsCompleted;
        release.SetResult();
        await stopping.WaitAsync(token);
        var restored = await restore;
        Assert(!drainedEarly && !File.Exists(Path.Combine(roots.PlainRoot, "shutdown.txt"))
            && (await ReadManifestAsync(roots, restored.ChangeId, token)).State == RecoveryRecordState.Committed,
            "Shutdown waits for an installing local restore and its final record.");
        await RejectAsync<OperationCanceledException>(() => history.ListAsync(token));
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private enum Fault { CancelBefore, CancelDuring, BeforeReplacement, AfterReplacement, InterruptedRollback }

    private static async Task CheckFaultsAsync(WorkspaceCatalog catalog, WorkspaceFixture roots, CancellationToken token)
    {
        foreach (var fault in Enum.GetValues<Fault>())
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var source = Path.Combine(roots.PlainRoot, fault + ".txt");
            var added = Path.Combine(roots.PlainRoot, fault + "-added.txt");
            await File.WriteAllTextAsync(source, "old\n", token);
            var patch = $"""
                *** Begin Patch
                *** Update File: {fault}.txt
                @@
                -old
                +new
                *** Add File: {fault}-added.txt
                +second
                *** End Patch
                """;

            var replacement = fault switch
            {
                Fault.BeforeReplacement => ManifestFault.OnFinalRecord(RecoveryManifestReplacementStage.BeforeTemporaryFile,
                    "Final record interrupted."),
                Fault.AfterReplacement => ManifestFault.OnFinalRecord(RecoveryManifestReplacementStage.Replaced,
                    "Final record interrupted."),
                _ => null
            };
            await using var runtime = new ExecutionRuntime(catalog, BashExecutable.Find(null), 1,
                TimeSpan.FromMinutes(1), InstallAsync, replacement);
            var session = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.Patch, token);
            (CallKey Key, CallOutcome Outcome)? observed = null;
            runtime.Completed += (key, status) =>
            {
                observed = (key, status);
                throw new InvalidOperationException("Diagnostic observer failed.");
            };
            var call = session.ApplyPatch(patch, false, cancel.Token);
            var result = await call.Completion;
            var (outcome, files, manifest) = fault switch
            {
                Fault.CancelBefore => (CallOutcome.Cancelled, PatchCommitState.RolledBack, RecoveryRecordState.RolledBack),
                Fault.CancelDuring => (CallOutcome.Completed, PatchCommitState.Committed, RecoveryRecordState.Committed),
                Fault.BeforeReplacement => (CallOutcome.Uncertain, PatchCommitState.Committed, RecoveryRecordState.Applying),
                Fault.AfterReplacement => (CallOutcome.Uncertain, PatchCommitState.Committed, RecoveryRecordState.Committed),
                _ => (CallOutcome.PartialFailure, PatchCommitState.Incomplete, RecoveryRecordState.Incomplete)
            };
            var verified = fault is not (Fault.BeforeReplacement or Fault.AfterReplacement);
            Assert(observed == (call.Key, result.Outcome), "An observer failure does not affect the actual outcome.");
            Assert(result.Outcome == outcome && result.Patch?.VerifiedState == files
                && result.Patch.RecordVerified == verified && result.Patch.RunId == runtime.RunId,
                $"{fault} returned {result.Outcome} and {result.Patch?.VerifiedState}, expected {outcome} and {files}.");
            Assert(cancel.IsCancellationRequested == (fault is Fault.CancelBefore or Fault.CancelDuring),
                "The cancellation checkpoint ran only for the selected case.");
            var record = await ReadManifestAsync(roots, result.Patch!.ChangeId, token);
            Assert(record.State == manifest && record.RunId == runtime.RunId && record.ChangeId == result.Patch.ChangeId,
                $"{fault} retains the real on-disk record and identifiers.");
            var expected = files switch
            {
                PatchCommitState.Committed => "new\n",
                PatchCommitState.RolledBack => "old\n",
                _ => "external\n"
            };
            Assert(await File.ReadAllTextAsync(source, token) == expected
                && (files == PatchCommitState.Committed ? await File.ReadAllTextAsync(added, token) == "second\n" : !File.Exists(added)),
                $"{fault} preserves the verified files or the newer external edit.");

            async Task InstallAsync(PatchCommitStage stage, int index)
            {
                if (index != 0)
                    return;
                if (fault == Fault.CancelBefore && stage == PatchCommitStage.BeforeInstall
                    || fault == Fault.CancelDuring && stage == PatchCommitStage.Installed)
                {
                    await cancel.CancelAsync();
                }
                if (fault == Fault.InterruptedRollback && stage == PatchCommitStage.Installed)
                {
                    await File.WriteAllTextAsync(source, "external\n", token);
                    throw new IOException("Interrupted after another writer edited the first file.");
                }
            }
        }
    }

    private static async Task<RecoveryManifest> ReadManifestAsync(WorkspaceFixture roots, Guid changeId, CancellationToken token)
    {
        var file = Path.Combine(roots.Recovery, changeId.ToString("N"), RecoveryStore.ManifestFileName);
        return RecoveryManifestJson.Parse(await File.ReadAllBytesAsync(file, token));
    }
}
