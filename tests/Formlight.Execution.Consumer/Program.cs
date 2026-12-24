using Formlight.Execution;
using Formlight.Execution.Processes;

// No friend access, server configuration, HTTP listener or test utilities.
var fixture = Directory.CreateTempSubdirectory("execution-consumer-");
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = timeout.Token;
    var root = fixture.CreateSubdirectory("repo").FullName;
    var file = Path.Combine(root, "target.txt");
    await File.WriteAllTextAsync(file, "header\nbase\n", token);
    var history = Path.Combine(fixture.FullName, "history");
    var project = new ProjectId("demo");
    var workspace = new WorkspaceId("main");
    ProjectDefinition[] projects = [new(project, [new(workspace, root)])];
    try
    {
        await WorkspaceCatalog.CreateAsync(projects, history, token, [Path.Combine(root, "host.secret")]);
        throw new InvalidOperationException("A host-protected path was admitted.");
    }
    catch (WorkspaceException) { }

    var catalog = await WorkspaceCatalog.CreateAsync(projects, history, token);
    var bash = BashExecutable.Find(null);
    var idle = TimeSpan.FromMinutes(1);
    await using (var engine = new ExecutionRuntime(catalog, bash, 2, idle))
    {
        var session = await engine.OpenAsync(project, workspace, new("local"), SessionAccess.Bash | SessionAccess.Patch, token);
        var read = await session.ReadFile("target.txt", 2, 2, token).Completion;
        if (read.Value?.File.Content != "base\n")
            throw new InvalidOperationException("Unexpected line range.");
        var listing = await session.ListDirectory(new(), token).Completion;
        if (listing.Value is not { Directories: [], Files: ["target.txt"], Truncated: false })
            throw new InvalidOperationException("Unexpected root directory listing.");

        const string patch = "*** Begin Patch\n*** Update File: target.txt\n@@\n-base\n+changed\n*** End Patch";
        var preview = await session.ApplyPatch(patch, true, token).Completion;
        if (preview.Value is not { DryRun: true, Commit: null, Revision: not null } || Directory.Exists(history)
            || await File.ReadAllTextAsync(file, token) != "header\nbase\n")
        {
            throw new InvalidOperationException("Preview failed or wrote to disk.");
        }

        var write = await session.ApplyPatch(patch, false, token, preview.Value.Revision).Completion;
        if (write is not { Outcome: CallOutcome.Completed, Patch.RecordVerified: true }
            || write.Value?.Diff != preview.Value.Diff || write.Patch.RunId != engine.RunId)
        {
            throw new InvalidOperationException("Missing verified patch receipt.");
        }

        var test = session.Bash("grep -qx changed target.txt", token: token);
        var result = await test.Completion;
        if (result is not { Outcome: CallOutcome.Completed, Cleanup: ProcessCleanup.Complete, Value.ExitCode: 0 }
            || test.Key.RunId != engine.RunId || test.Phase != CallPhase.Finished)
        {
            throw new InvalidOperationException("The test failed or did not drain.");
        }
        await session.CloseAsync();
        if (!engine.InspectSessions().IsEmpty)
            throw new InvalidOperationException("Closed session still registered.");
    }

    await using var next = new ExecutionRuntime(catalog, bash, 1, idle);
    if ((await next.Recovery(project, workspace).ListAsync(token)).Single().State != "Committed")
        throw new InvalidOperationException("A new host must see the previous commit.");
    Console.WriteLine("PASS public API: protected paths, read, preview, commit, test, close, reacquire and recover history");
}
finally
{
    fixture.Delete(recursive: true);
}
