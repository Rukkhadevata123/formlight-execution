using System.Diagnostics;
using Formlight.Execution.Processes;
using Formlight.Execution.Patching;
using Formlight.Execution;
using static Check;
using static WorkspaceFixture;

internal sealed record OwnershipTarget(string Root, string Recovery)
{
    internal Task<WorkspaceCatalog> OpenAsync(CancellationToken token)
    {
        return WorkspaceCatalog.CreateAsync([new(Plain, [new(First, Root)])], Recovery, token);
    }
}

// A separate process owns the runtime. The parent uses stdin/stdout as barriers and can kill
// just this process to exercise OS cleanup without running DisposeAsync.
internal sealed class OwnershipHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task<string> _errors;

    internal OwnershipHost(OwnershipTarget target, string scenario)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            InheritedHandles = []
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(OwnershipHost).Assembly.Location);
        start.ArgumentList.Add("--ownership-fixture");
        start.ArgumentList.Add(target.Root);
        start.ArgumentList.Add(target.Recovery);
        start.ArgumentList.Add(scenario);
        _process = Process.Start(start)!;
        _errors = _process.StandardError.ReadToEndAsync();
    }

    internal async Task ExpectAsync(string expected, CancellationToken token)
    {
        var line = await _process.StandardOutput.ReadLineAsync(token)
            ?? throw new InvalidOperationException($"Ownership fixture exited before {expected}: {await _errors.WaitAsync(token)}");
        Assert(line == expected && !_process.HasExited, $"Expected a live fixture reporting {expected}, received {line}.");
    }

    internal async Task StopRuntimeAsync(CancellationToken token)
    {
        await _process.StandardInput.WriteLineAsync("stop");
        await ExpectAsync("stopped", token);
    }

    internal async Task CrashAsync(CancellationToken token)
    {
        _process.Kill();
        await _process.WaitForExitAsync(token);
        Assert(_process.ExitCode != 0, "The test host was terminated without normal shutdown.");
    }

    public async ValueTask DisposeAsync()
    {
        using var process = _process;
        if (!process.HasExited)
        {
            process.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var status = await process.SafeHandle.WaitForExitOrKillOnCancellationAsync(deadline.Token);
            Assert(!status.Canceled && status.ExitCode == 0, $"Fixture shutdown failed: {await _errors}");
        }
    }

    internal static async Task<int> RunAsync(OwnershipTarget target, string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        // Only the temporary ownership fixture may run these fixed write scenarios.
        var fixture = new DirectoryInfo(target.Recovery).Parent?.Parent;
        if (fixture?.Name != "ownership" || fixture.Parent?.Name.StartsWith("execution-checks-", StringComparison.Ordinal) != true
            || !ProjectWorkspace.ContainsPath(fixture.FullName, target.Root)
            || !ProjectWorkspace.ContainsPath(fixture.FullName, target.Recovery))
        {
            return 2;
        }
        var catalog = await target.OpenAsync(token);
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new ExecutionRuntime(catalog, BashExecutable.Find(null), 1, TimeSpan.FromMinutes(1),
            (stage, _) =>
            {
                if (stage != PatchCommitStage.Installed)
                    return Task.CompletedTask;
                installed.SetResult();
                return release.Task.WaitAsync(token);
            });
        var session = await runtime.OpenAsync(Plain, First, new("fixture"), SessionAccess.Bash | SessionAccess.Patch, token);

        if (scenario == "shell")
        {
            var command = session.Bash("""
                (
                    pid=$BASHPID
                    if [[ -f /proc/$pid/winpid ]]; then read -r pid < /proc/$pid/winpid; fi
                    printf '%s' "$pid" > owner.pid
                    : > owner.ready
                    while [[ ! -f owner.go && $SECONDS -lt 35 ]]; do sleep 0.02; done
                    if [[ -f owner.go ]]; then : > owner.done; fi
                ) &
                wait
                """, timeoutSeconds: 40, token: token);
            await WaitForMarkerAsync(target.Root, "owner", token);
            Console.WriteLine("running");
            _ = await Console.In.ReadLineAsync(token);
            await runtime.DisposeAsync();
            Assert(await command.Completion is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.Complete },
                "Normal shutdown drains the command.");
        }
        else if (scenario == "patch")
        {
            var patch = session.ApplyPatch("*** Begin Patch\n*** Add File: installing.txt\n+installed\n*** End Patch", false, token);
            await installed.Task.WaitAsync(token);
            var stopping = runtime.DisposeAsync().AsTask();
            Console.WriteLine("draining");
            _ = await Console.In.ReadLineAsync(token);
            release.SetResult();
            await stopping.WaitAsync(token);
            Assert(await patch.Completion is { Outcome: CallOutcome.Completed, Patch.RecordVerified: true },
                "A late stop must wait for a verified final record.");
        }
        else
        {
            return 2;
        }

        Console.WriteLine("stopped");
        _ = await Console.In.ReadLineAsync(token);
        return 0;
    }
}
