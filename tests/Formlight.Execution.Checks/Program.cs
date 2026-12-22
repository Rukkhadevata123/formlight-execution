using Formlight.Execution;

if (args is ["--ownership-fixture", var root, var recovery, var scenario])
    return await OwnershipHost.RunAsync(new OwnershipTarget(root, recovery), scenario);

var checks = new Dictionary<string, Func<DirectoryInfo, CancellationToken, Task>>
{
    ["sessions"] = SessionChecks.RunAsync,
    ["execution"] = ExecutionChecks.RunAsync,
    ["workspace_patches"] = WorkspacePatchChecks.RunAsync,
    ["ownership"] = OwnershipChecks.RunAsync,
    ["patch_faults"] = CheckFaultsAsync
};
if (args.Length != 0 && (args is not ["--filter", var filter] || !checks.ContainsKey(filter)))
{
    Console.Error.WriteLine($"Usage: Formlight.Execution.Checks [--filter {string.Join('|', checks.Keys)}]");
    return 2;
}

var fixture = Directory.CreateTempSubdirectory("execution-checks-");
try
{
    foreach (var (name, run) in checks)
    {
        if (args.Length != 0 && args[1] != name)
            continue;
        Console.WriteLine($"RUN {name}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await run(fixture.CreateSubdirectory(name), deadline.Token);
        Console.WriteLine($"PASS {name}");
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL: {error}");
    return 1;
}
finally
{
    fixture.Delete(recursive: true);
}

static async Task CheckFaultsAsync(DirectoryInfo fixture, CancellationToken token)
{
    var location = new WorkspaceLocation(fixture.CreateSubdirectory("project").FullName,
        Path.Combine(fixture.FullName, "history"));
    await PatchFaultChecks.RunAsync(location, token);
    await RecoveryStorageChecks.RunAsync(location, fixture.CreateSubdirectory("storage-checks"), token);
}
