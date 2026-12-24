using Formlight.Execution;
using static Check;
using static WorkspaceFixture;

internal static class SessionChecks
{
    private static readonly SessionCaller Owner = new("owner", "chat-a");

    internal static async Task RunAsync(DirectoryInfo fixture, CancellationToken token)
    {
        using var roots = new WorkspaceFixture(fixture);
        var catalog = await roots.CreateCatalogAsync(token);
        var (first, second, plain) = (roots.FirstRoot, roots.SecondRoot, roots.PlainRoot);
        await CheckCatalogAsync(fixture, roots.Settings, roots.Recovery, first, plain, token);
        await CheckReadsAsync(catalog, token);
        await CheckSearchAsync(catalog, plain, token);
        await CheckProjectSkillsAsync(catalog, plain, token);
        await CheckLifetimeAsync(catalog, token);
        await CheckShutdownAsync(catalog, token);
        await CheckRootReplacementAsync(catalog, plain, token);

        foreach (var (path, branch, expected) in new[] { (first, "task-a", "甲"), (second, "task-b", "乙") })
        {
            Assert(await GitAsync(path, token, "branch", "--show-current") == branch, "The original branch is checked out.");
            Assert(await GitAsync(path, token, "status", "--porcelain") == "?? README.md", "Uncommitted work survives close.");
            Assert(await File.ReadAllTextAsync(Path.Combine(path, "README.md"), token) == $"title\n{expected}\r\nend",
                "The uncommitted file is unchanged.");
        }
        Assert(await GitAsync(roots.MainRoot, token, "status", "--porcelain") == "", "The main worktree is clean.");
        Assert(!Directory.Exists(roots.Recovery), "Read-only sessions never create recovery storage.");
    }

    private static async Task CheckCatalogAsync(DirectoryInfo fixture, string settings, string recovery,
        string first, string plain, CancellationToken token)
    {
        Task Invalid(params ProjectDefinition[] projects)
        {
            return RejectAsync(() => WorkspaceCatalog.CreateAsync(projects, recovery, token, [settings]));
        }

        await Invalid();
        await Invalid(new ProjectDefinition(Repo, []));
        await Invalid(new ProjectDefinition(new("Upper"), [new(First, first)]));
        await Invalid(new ProjectDefinition(Repo, [new(new("../bad"), first)]));
        await Invalid(new(Repo, [new(First, first)]), new(Repo, [new(Second, plain)]));
        await Invalid(new ProjectDefinition(Repo, [new(First, first), new(First, plain)]));
        await Invalid(new ProjectDefinition(Repo, [new(First, Path.Combine(plain, "missing"))]));
        await Invalid(new ProjectDefinition(Repo, [new(First, ".")]));
        await Invalid(new(Repo, [new(First, first)]), new(Plain, [new(First, Path.Combine(first, "."))]));
        var nested = Directory.CreateDirectory(Path.Combine(plain, "child")).FullName;
        await Invalid(new(Repo, [new(First, nested)]), new(Plain, [new(First, plain)]));
        await Invalid(new ProjectDefinition(Repo, [new(First, fixture.FullName)]));
        await RejectAsync(() => WorkspaceCatalog.CreateAsync([new(Plain, [new(First, plain)])],
            Path.Combine(plain, "history"), token, [settings]));
        await RejectAsync(() => WorkspaceCatalog.CreateAsync([new(Plain, [new(First, plain)])],
            recovery, token, [settings, Path.Combine(plain, "tunnel-token")]));

        var other = fixture.CreateSubdirectory("other-repo").FullName;
        await GitAsync(other, token, "init", "-q");
        await Invalid(new ProjectDefinition(Repo, [new(First, first), new(Second, other)]));
    }

    private static async Task CheckReadsAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        var other = new SessionCaller("owner", "chat-b");
        var local = new SessionCaller("local");
        SessionHandle shared;
        await using (var sessions = new WorkspaceSessions(catalog, 4, TimeSpan.FromMinutes(5)))
        {
            RejectOpen(sessions, Plain, Second, Owner);
            RejectOpen(sessions, Repo, First, default);
            var a = sessions.Open(Repo, First, Owner).Handle;
            var b = sessions.Open(Repo, Second, other).Handle;
            var c = sessions.Open(Plain, First, local).Handle;
            shared = sessions.Open(Repo, First, other).Handle;
            Assert(a.Id != shared.Id, "A second session on the same workspace has its own handle.");

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = new[] { ReadAsync(a, Owner, "甲"), ReadAsync(b, other, "乙"),
                ReadAsync(c, local, "丙"), ReadAsync(shared, other, "甲") };
            start.SetResult();
            await Task.WhenAll(readers);

            await RejectAsync(() => ReadFile(a with { Project = Plain }, Owner));
            await RejectAsync(() => ReadFile(a with { Workspace = Second }, Owner));
            await RejectAsync(() => ReadFile(a with { Id = b.Id }, Owner));
            await RejectAsync(() => ReadFile(a with { Id = default }, Owner));
            await RejectAsync(() => ReadFile(a, Owner with { Subject = "stranger" }));
            await RejectAsync(() => ReadFile(a, other));
            await RejectAsync(() => ReadFile(a, Owner with { Conversation = null }));
            await RejectAsync(() => sessions.CloseAsync(a.Id, other));
            await RejectAsync(() => ReadFile(a, Owner, ".git"));
            await RejectAsync(() => ReadFile(a, Owner, "../plain/README.md"));
            await CancelledAsync(sessions.ReadFileAsync(a, Owner, "README.md", 1, null, new CancellationToken(true)));
            await ReadFile(a, Owner);
            await sessions.CloseAsync(a.Id, Owner);
            await RejectAsync(() => ReadFile(a, Owner));
            await Task.WhenAll(ReadAsync(b, other, "乙"), ReadAsync(c, local, "丙"), ReadAsync(shared, other, "甲"));

            Task<SessionReadResult> ReadFile(SessionHandle handle, SessionCaller caller, string path = "README.md")
            {
                return sessions.ReadFileAsync(handle, caller, path, 2, 2, token);
            }

            async Task ReadAsync(SessionHandle handle, SessionCaller caller, string expected)
            {
                await start.Task.WaitAsync(token);
                for (var i = 0; i < 8; i++)
                {
                    var result = await ReadFile(handle, caller);
                    Assert(result.Project == handle.Project && result.Workspace == handle.Workspace
                        && result.File is { Path: "README.md", StartLine: 2, EndLine: 2, TotalLines: 3, Truncated: false }
                        && result.File.Content == expected + "\r\n", "The correct workspace supplied the requested line.");
                }
            }
        }

        await using var restarted = new WorkspaceSessions(catalog, 1, TimeSpan.FromMinutes(1));
        await RejectAsync(() => restarted.ReadFileAsync(shared, other, "README.md", 1, null, token));
    }

    private static async Task CheckSearchAsync(WorkspaceCatalog catalog, string root, CancellationToken token)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "示例 src"));
        const string file = "示例 src/Test.cs";
        const string nested = "示例 src/child/Case.cs";
        source.CreateSubdirectory("child");
        await File.WriteAllTextAsync(Path.Combine(root, file), "\uFEFFbefore\r\nHit.*\r\nafter\nHit2", token);
        await File.WriteAllTextAsync(Path.Combine(root, nested), "hit3", token);
        foreach (var path in new[] { "obj/out.cs", ".private/out.cs", "test.key", "local-mcp-token" })
        {
            var full = Path.Combine(source.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "hit4", token);
        }
        if (OperatingSystem.IsLinux())
        {
            File.CreateSymbolicLink(Path.Combine(source.FullName, "link.cs"), Path.Combine(root, file));
            Directory.CreateSymbolicLink(Path.Combine(source.FullName, "linked"), root);
        }

        await using var runtime = new ExecutionRuntime(catalog, "", 1, TimeSpan.FromMinutes(1), readOnly: true);
        var session = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.ReadOnly, token);
        var files = session.FindFiles(new(source.Name, Glob: "**/*.CS"), token);
        Assert((await files.Completion).Value is { Paths: [file, nested], Skipped: 0, ScanLimited: false, Truncated: false }
            && runtime.InspectSessions().Single().LastCompleted is { Tool: "find_files" } call && call.Key == files.Key,
            "Read-only discovery includes direct and nested files, reports workspace paths and uses one call.");
        Assert((await session.FindFiles(new(source.Name, MaxDepth: 0, Limit: 1), token).Completion).Value
            is { Paths: [file], Truncated: false }, "Depth zero has no children and an exact fit is complete.");
        Assert((await session.FindFiles(new(Name: "CHILD/ca", Glob: "C?se.cs"), token).Completion).Value
            is { Paths: [nested] }, "Filter names and glob before applying the result limit.");
        Assert((await session.FindFiles(new(source.Name, Limit: 1), token).Completion).Value
            is { Paths: [file], Truncated: true }, "An omitted candidate makes the page partial.");
        var literal = await session.SearchText(new("Hit.*", ContextLines: 1), token).Completion;
        Assert(literal.Value is { Matches: [var hit], Skipped: 0, ScanLimited: false, Truncated: false }
            && hit == new TextMatch(file, 2, 1, "before\r\nHit.*\r\nafter"),
            "Literal search returns a one-based range without a BOM and preserves CRLF.");
        var pattern = new TextQuery(@"^hit\d$", Glob: "示例 src/**/*.cs", Regex: true);
        Assert((await session.SearchText(pattern, token).Completion).Value is { Matches: [{ Path: nested, Line: 1 }] },
            "Regex search defaults to matching case.");
        Assert((await session.SearchText(pattern with { CaseSensitive = false, Limit = 1 }, token).Completion).Value
            is { Matches: [{ Path: file, Line: 4, Content: "Hit2" }], Truncated: true },
            "Case folding can produce additional matches.");

        await CheckSearchLimitsAsync(session, source, token);
        await CheckDirectoryListingAsync(session, root, token);
        await session.CloseAsync();
        Assert((await session.SearchText(pattern, token).Completion).Outcome == CallOutcome.Rejected,
            "Search cannot reuse a closed session.");
        Assert((await session.ListDirectory(new(), token).Completion).Outcome == CallOutcome.Rejected,
            "Directory listing cannot reuse a closed session.");
    }

    private static async Task CheckDirectoryListingAsync(ExecutionRuntime.ExecutionSession session, string root,
        CancellationToken token)
    {
        var bench = Directory.CreateDirectory(Path.Combine(root, "dir-listing"));
        for (var i = 0; i < 205; i++)
            await File.WriteAllTextAsync(Path.Combine(bench.FullName, $"artifact-{i:D3}.txt"), "x\n", token);
        var module = Directory.CreateDirectory(Path.Combine(bench.FullName, "src", "module"));
        await File.WriteAllTextAsync(Path.Combine(module.FullName, "Entry.cs"), "class Entry {}\n", token);
        Directory.CreateDirectory(Path.Combine(bench.FullName, "empty-dir"));
        Directory.CreateDirectory(Path.Combine(bench.FullName, ".hidden"));
        Directory.CreateDirectory(Path.Combine(bench.FullName, "bin"));
        await File.WriteAllTextAsync(Path.Combine(bench.FullName, "secret.pem"), "key\n", token);
        await File.WriteAllTextAsync(Path.Combine(bench.FullName, "oversized.txt"),
            new string('x', ProjectWorkspace.MaxFileBytes + 1), token);
        File.CreateHardLink(Path.Combine(bench.FullName, "hardlink.txt"), Path.Combine(bench.FullName, "secret.pem"));
        if (OperatingSystem.IsLinux())
            Directory.CreateSymbolicLink(Path.Combine(bench.FullName, "linked-src"), Path.Combine(bench.FullName, "src"));

        var listing = (await session.ListDirectory(new("dir-listing"), token).Completion).Value;
        Assert(listing is { Truncated: true, ScanLimited: false }
            && listing.Directories.SequenceEqual(["dir-listing/empty-dir", "dir-listing/src"])
            && listing.Files.Length == 198
            && listing.Files[0] == "dir-listing/artifact-000.txt"
            && !listing.Files.Any(f => f.EndsWith("secret.pem", StringComparison.Ordinal)
                || f.EndsWith("hardlink.txt", StringComparison.Ordinal)
                || f.EndsWith("oversized.txt", StringComparison.Ordinal)),
            "Single-level listing must prioritize visible directories before files, truncate cleanly and exclude hidden/build/private entries.");

        var src = (await session.ListDirectory(new("dir-listing/src"), token).Completion).Value;
        Assert(src is { Directories: ["dir-listing/src/module"], Files: [], Truncated: false },
            "Subdirectory listing returns only immediate child directories.");
        var mod = (await session.ListDirectory(new("dir-listing/src/module"), token).Completion).Value;
        Assert(mod is { Directories: [], Files: ["dir-listing/src/module/Entry.cs"], Truncated: false },
            "Leaf directory listing returns direct files.");
        var skippedDir = Directory.CreateDirectory(Path.Combine(bench.FullName, "skipped-check"));
        await File.WriteAllTextAsync(Path.Combine(skippedDir.FullName, "ok.txt"), "ok\n", token);
        await File.WriteAllTextAsync(Path.Combine(skippedDir.FullName, "big.txt"),
            new string('x', ProjectWorkspace.MaxFileBytes + 1), token);
        File.CreateHardLink(Path.Combine(skippedDir.FullName, "link.txt"), Path.Combine(bench.FullName, "secret.pem"));
        var skipped = (await session.ListDirectory(new("dir-listing/skipped-check"), token).Completion).Value;
        Assert(skipped is { Directories: [], Files: ["dir-listing/skipped-check/ok.txt"], Skipped: 2, Truncated: false },
            "Oversized files and hard links are skipped cleanly without leaking.");
        var empty = (await session.ListDirectory(new("dir-listing/empty-dir"), token).Completion).Value;
        Assert(empty is { Directories: [], Files: [], Truncated: false },
            "Empty non-excluded directory lists cleanly.");

        foreach (var bad in new[] { new DirectoryQuery("../"), new("dir-listing/.hidden"), new("dir-listing/bin"),
            new("dir-listing", Limit: 0), new("dir-listing", Limit: 201) })
        {
            Assert((await session.ListDirectory(bad, token).Completion) is { Outcome: CallOutcome.Rejected, Value: null },
                $"Invalid directory query {bad} should be rejected.");
        }
        Assert((await session.ListDirectory(new("dir-listing"), new CancellationToken(true)).Completion).Outcome == CallOutcome.Cancelled,
            "Cancelled directory listing returns no result.");
    }

    private static async Task CheckSearchLimitsAsync(ExecutionRuntime.ExecutionSession session, DirectoryInfo source,
        CancellationToken token)
    {
        foreach (var query in new[] { new TextQuery("hit", "../"), new("hit", "示例 src/obj"), new("[", Regex: true),
            new("(?<=a)b", Regex: true), new("hit", ContextLines: 6), new("hit", Limit: 201) })
        {
            Assert((await session.SearchText(query, token).Completion) is { Outcome: CallOutcome.Rejected, Value: null },
                "Invalid or unsupported queries are rejected before scanning.");
        }
        Assert((await session.FindFiles(new(), new CancellationToken(true)).Completion).Outcome == CallOutcome.Cancelled,
            "Cancelled discovery returns no page.");
        var dir = source.CreateSubdirectory("limits").FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "empty.txt"), "", token);
        Assert((await session.FindFiles(new("示例 src/limits"), token).Completion).Value
            is { Paths: ["示例 src/limits/empty.txt"], Skipped: 0 }, "An empty placeholder is a discoverable file.");
        await File.WriteAllTextAsync(Path.Combine(dir, "secret.key"), "hidden", token);
        File.CreateHardLink(Path.Combine(dir, "alias.txt"), Path.Combine(dir, "secret.key"));
        await File.WriteAllBytesAsync(Path.Combine(dir, "invalid.txt"), [0xff, 0xff], token);
        await File.WriteAllTextAsync(Path.Combine(dir, "large.txt"), new string('x', ProjectWorkspace.MaxFileBytes + 1), token);
        Assert((await session.SearchText(new("hidden", "示例 src/limits"), token).Completion).Value
            is { Matches: [], Skipped: 4, Truncated: false, ScanLimited: false },
            "Empty files, hard links, invalid UTF-8 and large files are skipped without leaking content.");
        var lines = string.Concat(Enumerable.Repeat(new string('x', 8000) + "🎁end\n", 10));
        await File.WriteAllTextAsync(Path.Combine(dir, "long.txt"), lines, token);
        var page = (await session.SearchText(new("🎁", Glob: "long.txt"), token).Completion).Value;
        Assert(page is { Truncated: true, Matches.Length: 7 } && page.Matches.All(hit =>
            hit.Clipped && hit.Content.Length <= 2048 && hit.Content.EndsWith("🎁end", StringComparison.Ordinal)),
            "The text budget clips long lines around the hit before limiting the page.");
    }

    private static async Task CheckProjectSkillsAsync(WorkspaceCatalog catalog, string root, CancellationToken token)
    {
        await using var runtime = new ExecutionRuntime(catalog, "", 2, TimeSpan.FromMinutes(1), readOnly: true);
        var session = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.ReadOnly, token);
        var other = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.ReadOnly, token);
        var unlisted = await session.ReadSkill("build", token: token).Completion;
        Assert((await session.ListSkills(token).Completion).Value is { Skills: [], TooMany: false, Invalid: 0 },
            "No skill directory is an empty source.");
        var absent = await session.ReadSkill("build", token: token).Completion;
        Assert(unlisted is { Outcome: CallOutcome.Rejected, Error: not null } &&
            absent is { Outcome: CallOutcome.Rejected, Error: not null, Value: null } && absent.Error != unlisted.Error,
            "An empty index must distinguish an unknown name from a missing list request.");
        var source = Directory.CreateDirectory(Path.Combine(root, ".agents", "skills"));
        var build = source.CreateSubdirectory("build");
        var manifest = Path.Combine(build.FullName, "SKILL.md");
        const string body = "---\nname: build\ndescription: >-\n  build\n  tests\n---\n正文";
        await File.WriteAllTextAsync(manifest, body, token);
        await File.WriteAllTextAsync(Path.Combine(source.CreateSubdirectory("mismatch").FullName, "SKILL.md"), body, token);
        var text = new string('a', SkillDirectory.MaxDocumentBytes);
        await File.WriteAllTextAsync(Path.Combine(build.FullName, "guide.txt"), text, token);
        Assert((await session.ReadFile(".agents/skills/build/SKILL.md", token: token).Completion).Outcome == CallOutcome.Rejected,
            "Ordinary file access still excludes skill sources.");
        Assert((await session.ListSkills(token).Completion).Value is { Invalid: 1, TooMany: false, Skills: [var info] }
            && info == new SkillInfo("build", "build tests"), "Only valid matching headers are indexed.");
        var main = await session.ReadSkill("build", token: token).Completion;
        Assert(main.Value == new SkillFile("build", "build tests", "SKILL.md", body), "Read the selected skill.");
        await other.ListSkills(token).Completion;
        Assert((await other.ReadSkill("build", "guide.txt", token).Completion).Outcome == CallOutcome.Rejected,
            "Another session cannot reuse the first session's opened skill.");
        Assert((await session.ReadSkill("build", "guide.txt", token).Completion).Value?.Content == text,
            "A complete 64 KiB document fits.");
        await File.AppendAllTextAsync(Path.Combine(build.FullName, "guide.txt"), "x", token);
        Assert((await session.ReadSkill("build", "guide.txt", token).Completion) is { Value: null, Outcome: CallOutcome.Failed },
            "A larger document cannot be partially disclosed.");
        File.CreateHardLink(Path.Combine(build.FullName, "outside.md"), Path.Combine(root, "README.md"));
        var invalid = new List<string> { "../README.md", ".git/config.txt", "script.sh", "outside.md" };
        if (OperatingSystem.IsLinux())
        {
            File.CreateSymbolicLink(Path.Combine(build.FullName, "linked.md"), Path.Combine(root, "README.md"));
            invalid.Add("linked.md");
        }
        foreach (var file in invalid)
        {
            Assert((await session.ReadSkill("build", file, token).Completion).Value is null,
                "Private, linked or non-document paths cannot return content.");
        }
        await File.WriteAllTextAsync(manifest, body.Replace("tests", "changed"), token);
        Assert((await session.ReadSkill("build", token: token).Completion).Outcome == CallOutcome.Conflict,
            "Changed metadata invalidates the original selection.");
        for (var i = 2; i < SkillDirectory.MaxSkills; i++)
            source.CreateSubdirectory($"other-{i}");
        Assert((await session.ListSkills(token).Completion).Value is { Skills: [_], TooMany: false },
            "The last directory slot is usable.");
        source.CreateSubdirectory("overflow");
        Assert((await session.ListSkills(token).Completion).Value is { Skills: [], TooMany: true }
            && (await session.ReadSkill("build", token: token).Completion).Outcome == CallOutcome.Rejected,
            "An overfull source clears previous selections instead of exposing a partial index.");
    }

    private static async Task CheckLifetimeAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        var clock = new ManualClock();
        var timeout = TimeSpan.FromMinutes(1);
        await using var sessions = new WorkspaceSessions(catalog, 2, timeout, clock);
        var a = sessions.Open(Repo, First, Owner).Handle;
        var b = sessions.Open(Repo, First, Owner).Handle;
        RejectOpen(sessions, Plain, First, Owner);
        clock.Advance(TimeSpan.FromSeconds(40));
        await ReadAsync(a);
        clock.Advance(TimeSpan.FromSeconds(20));
        await RejectAsync(() => ReadAsync(b));
        Assert(sessions.Inspect() is [{ Display.Number: 1 }], "Inspection excludes expired sessions without extending their lifetime.");
        await ReadAsync(a);
        var c = sessions.Open(Repo, Second, Owner).Handle;

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = sessions.RunAsync(a, Owner, async (workspace, call) =>
        {
            using var registration = call.Register(() => cancelled.TrySetResult());
            await release.Task.WaitAsync(token);
            call.ThrowIfCancellationRequested();
            return workspace.Root;
        }, token);
        Task closing;
        try
        {
            clock.Advance(timeout);
            await RejectAsync(() => ReadAsync(c));
            var shared = sessions.Open(Repo, First, Owner).Handle;
            RejectOpen(sessions, Plain, First, Owner);
            closing = sessions.CloseAsync(a.Id, Owner);
            await cancelled.Task.WaitAsync(token);
            Assert(sessions.Inspect().Any(s => s is { Display.Number: 1, Closing: true })
                && sessions.Inspect().Any(s => s.Display.Number == 4), "Closing sessions remain visible and numbers are never recycled.");
            Assert(!closing.IsCompleted, "Close waits until the last cancelled call finishes.");
            await RejectAsync(() => ReadAsync(a));
            await ReadAsync(shared);
        }
        finally
        {
            release.SetResult();
        }
        await CancelledAsync(pending);
        await closing.WaitAsync(token);
        await ReadAsync(sessions.Open(Repo, Second, Owner).Handle);

        Task ReadAsync(SessionHandle handle)
        {
            return sessions.ReadFileAsync(handle, Owner, "README.md", 1, null, token);
        }
    }

    private static async Task CheckShutdownAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        await using var sessions = new WorkspaceSessions(catalog, 2, TimeSpan.FromMinutes(1));
        var a = sessions.Open(Repo, First, Owner).Handle;
        var b = sessions.Open(Plain, First, Owner).Handle;
        var first = HoldAsync(a);
        var second = HoldAsync(a);
        var third = HoldAsync(b);
        var closing = sessions.CloseAsync(a.Id, Owner);
        await sessions.DisposeAsync().AsTask().WaitAsync(token);
        await closing.WaitAsync(token);
        await CancelledAsync(first);
        await CancelledAsync(second);
        await CancelledAsync(third);

        Task HoldAsync(SessionHandle handle)
        {
            return sessions.RunAsync(handle, Owner, async (workspace, call) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call);
                return workspace.Root;
            }, token);
        }
    }

    private static async Task CheckRootReplacementAsync(WorkspaceCatalog catalog, string plain, CancellationToken token)
    {
        await using var sessions = new WorkspaceSessions(catalog, 1, TimeSpan.FromMinutes(1));
        var handle = sessions.Open(Plain, First, Owner).Handle;
        Directory.Move(plain, plain + "-original");
        Directory.CreateDirectory(plain);
        await File.WriteAllTextAsync(Path.Combine(plain, "README.md"), "replacement", token);
        await RejectAsync(() => sessions.ReadFileAsync(handle, Owner, "README.md", 1, null, token));
        await RejectAsync(() => sessions.RunAsync(handle, Owner, (ws, ct) => Task.FromResult(ws.ListDirectory(new(), ct)), token));
        await sessions.CloseAsync(handle.Id, Owner);
        RejectOpen(sessions, Plain, First, Owner);
    }

    private static void RejectOpen(WorkspaceSessions sessions, ProjectId project, WorkspaceId workspace, SessionCaller caller)
    {
        try
        {
            sessions.Open(project, workspace, caller);
            throw new InvalidOperationException("Expected session open to be rejected.");
        }
        catch (WorkspaceException) { }
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new InvalidOperationException("Expected the workspace operation to be rejected.");
        }
        catch (WorkspaceException) { }
    }

    private static async Task CancelledAsync(Task operation)
    {
        try
        {
            await operation;
            throw new InvalidOperationException("Expected cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            return _ticks;
        }
        internal void Advance(TimeSpan interval)
        {
            _ticks += interval.Ticks;
        }
    }
}
