using System.Diagnostics;
using System.Globalization;
using Formlight.Execution.Processes;
using Formlight.Execution;
using static Check;
using static ExecutionScript;
using static Formlight.Execution.ExecutionRuntime;
using static WorkspaceFixture;

internal static class ExecutionChecks
{
    private static readonly SessionCaller Owner = new("owner", "chat-a");
    private static readonly SessionCaller Other = new("owner", "chat-b");

    internal static async Task RunAsync(DirectoryInfo fixture, CancellationToken token)
    {
        using var roots = new WorkspaceFixture(fixture);
        var catalog = await roots.CreateCatalogAsync(token);
        await roots.SeedScriptAsync(token);
        await CheckStartFailureAsync(catalog, roots, token);
        await using var runtime = new ExecutionRuntime(catalog, BashExecutable.Find(null), 12, TimeSpan.FromMinutes(5));
        runtime.Activity.Changed += () => throw new InvalidOperationException("Observer failure");
        await CheckAccessAsync(runtime, roots, token);
        var a = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.Bash, token);
        var b = await runtime.OpenAsync(Repo, Second, Other, SessionAccess.Bash, token);
        var shared = await runtime.OpenAsync(Repo, First, Other, SessionAccess.Bash, token);
        var plain = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.Bash, token);
        await CheckSchedulingAsync(runtime, roots, a, b, shared, plain, token);
        await CheckCancellationAsync(runtime, roots.FirstRoot, a, shared, token);
        await CheckCloseAsync(runtime, roots.FirstRoot, shared, token);
        await CheckResultsAsync(plain, token);
        await CheckEnvironmentAsync(plain, roots.PlainRoot, token);
        await CheckBranchAsync(runtime, roots, a, shared, token);
        await CheckReplacementAsync(roots, plain, token);
        await CheckShutdownAsync(runtime, roots.SecondRoot, b, token);
        Assert(runtime.Activity.GetCalls().Count == 0, "No commands remain active after shutdown.");
        Assert(!Directory.Exists(roots.Recovery), "Reads and Bash do not create patch history.");
    }

    private static async Task CheckAccessAsync(ExecutionRuntime runtime, WorkspaceFixture roots, CancellationToken token)
    {
        var reader = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.ReadOnly, token);
        Assert(await ReadAssertionAsync(reader, token) == FirstAssertion, "A read-only script can follow the registry.");
        // Simulate an adapter receiving a mismatched handle from a client.
        var swapped = new ExecutionSession(runtime, reader.Handle with { Workspace = Second }, Owner);
        var denied = await reader.Bash(": > denied", token: token).Completion;
        Assert(denied is { Outcome: CallOutcome.Rejected, Value: null, Cleanup: ProcessCleanup.NotStarted }
            && !File.Exists(Path.Combine(roots.FirstRoot, "denied")) && runtime.Activity.LastCompleted is null,
            "Read-only access never enters the command queue.");
        Assert((await swapped.ReadFile(Registry, token: token).Completion).Outcome == CallOutcome.Rejected,
            "The caller cannot substitute the other worktree.");
        Assert((await reader.ReadFile("missing", token: token).Completion).Outcome == CallOutcome.Failed,
            "A missing file is distinct from a permission rejection.");
        await reader.CloseAsync();
        Assert((await reader.ReadFile(Registry, token: token).Completion).Outcome == CallOutcome.Rejected,
            "A closed binding cannot be reused.");
    }

    private static async Task CheckSchedulingAsync(ExecutionRuntime runtime, WorkspaceFixture roots, ExecutionSession a,
        ExecutionSession b, ExecutionSession shared, ExecutionSession plain, CancellationToken token)
    {
        var firstId = new ToolCallId("tool-2");
        var secondId = new ToolCallId("tool-1");
        var directory = Path.Combine(roots.FirstRoot, "checks");
        var first = ExecutionScript.RunAsync(a, firstId, token);
        await WaitForMarkerAsync(directory, "first", token);
        var running = runtime.Activity.GetCalls().Single();
        var queued = shared.Bash(": > queued", token: token);
        var survivor = shared.Bash("printf shared", token: token);
        var second = ExecutionScript.RunAsync(b, secondId, token);
        var otherProject = plain.Bash("printf '%s' \"$(<README.md)\"", token: token);
        var completed = await Task.WhenAny(first, second).WaitAsync(token);
        var reply = await completed;
        Assert(!first.IsCompleted && reply.Id == secondId && reply.Key.RunId == runtime.RunId
            && reply.Key.CallId != running.Id && reply.Result is { Outcome: CallOutcome.Completed, Cleanup: ProcessCleanup.Complete }
            && reply.Result.Value == new BashResult(0, "second/checks/title\n乙\r\nend", "", false, false),
            "The later same-name tool finishes first with the second worktree's own output.");
        Assert((await otherProject.Completion).Value == new BashResult(0, "title\n丙\r\nend", "", false, false),
            "A different project sharing the short workspace name runs independently.");
        Assert(await ReadAssertionAsync(shared, token) == FirstAssertion, "Reads overlap the running command.");
        Assert(queued.Phase == CallPhase.Queued && survivor.Phase == CallPhase.Queued && running.Running
            && runtime.Activity.GetCalls().Any(call => call.Id == queued.Key.CallId && !call.Running),
            "Both commands in the shared workspace wait on the running command.");
        Assert(!await runtime.CancelAsync(queued.Key with { RunId = Guid.NewGuid() }), "Stale runs cannot cancel a call.");
        Assert(await runtime.CancelAsync(queued.Key), "Cancel the matching waiting call.");
        Assert(await queued.Completion is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.NotStarted }
            && queued.Phase == CallPhase.Finished && !await runtime.CancelAsync(queued.Key)
            && !first.IsCompleted && survivor.Phase == CallPhase.Queued, "Cancellation is scoped to one queued call.");

        await File.WriteAllTextAsync(Path.Combine(directory, "first.go"), "", token);
        var earlier = await first;
        Assert(earlier.Id == firstId && earlier.Key == new CallKey(runtime.RunId, running.Id)
            && earlier.Result.Outcome == CallOutcome.Completed
            && earlier.Result.Value == new BashResult(0, "first/checks/title\n甲\r\nend", "", false, false),
            "The earlier call keeps its tool ID, runtime key and output when it completes last.");
        Assert((await survivor.Completion).Value?.Stdout == "shared" && !File.Exists(Path.Combine(roots.FirstRoot, "queued")),
            "The other queued call proceeds, with no late write from the cancelled call.");
    }

    private static async Task CheckCancellationAsync(ExecutionRuntime runtime, string root, ExecutionSession a,
        ExecutionSession shared, CancellationToken token)
    {
        var active = a.Bash("""
            (
                pid=$BASHPID
                if [[ -f /proc/$pid/winpid ]]; then read -r pid < /proc/$pid/winpid; fi
                printf '%s' "$pid" > child.pid
                : > child.ready
                while [[ ! -f child.go ]]; do sleep 0.02; done
                : > child.late
            ) &
            wait
            """, token: token);
        await WaitForMarkerAsync(root, "child", token);
        var pid = await File.ReadAllTextAsync(Path.Combine(root, "child.pid"), token);
        using var child = Process.GetProcessById(int.Parse(pid, CultureInfo.InvariantCulture));
        Assert(!child.HasExited && active.Phase == CallPhase.Running, "A real background child is waiting.");
        var waiting = shared.Bash("printf resumed", token: token);
        Assert(await runtime.CancelAsync(active.Key), "The host can cancel a running call by its key.");
        Assert(await active.Completion is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.Complete },
            "Cancellation waits for shell and pipe cleanup.");
        await File.WriteAllTextAsync(Path.Combine(root, "child.go"), "", token);
        await child.WaitForExitAsync(token);
        Assert(!File.Exists(Path.Combine(root, "child.late")) && (await waiting.Completion).Value?.Stdout == "resumed",
            "No child survives to write after cancellation and the next session can run.");
    }

    private static async Task CheckCloseAsync(ExecutionRuntime runtime, string root, ExecutionSession shared,
        CancellationToken token)
    {
        var closing = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.Bash, token);
        var wrongCaller = new ExecutionSession(runtime, closing.Handle, Other);
        var rejected = await wrongCaller.Bash(": > denied", token: token).Completion;
        Assert(rejected is { Outcome: CallOutcome.Rejected, Cleanup: ProcessCleanup.NotStarted }
            && !File.Exists(Path.Combine(root, "denied")), "A different conversation cannot use a writable session.");
        var active = closing.Bash(": > closing.ready; sleep 60", token: token);
        await WaitForMarkerAsync(root, "closing", token);
        var waiting = shared.Bash("printf continued", token: token);
        await closing.CloseAsync().WaitAsync(token);
        Assert(await active.Completion is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.Complete }
            && (await waiting.Completion).Value?.Stdout == "continued",
            "Closing a session drains its command and releases the workspace for another session.");
    }

    private static async Task CheckResultsAsync(ExecutionSession session, CancellationToken token)
    {
        var nonzero = await session.Bash("printf out; printf err >&2; exit 7", token: token).Completion;
        Assert(nonzero is { Outcome: CallOutcome.Completed, Cleanup: ProcessCleanup.Complete }
            && nonzero.Value == new BashResult(7, "out", "err", false, false), "Exit 7 is a completed process.");
        var output = new System.Text.StringBuilder();
        var error = new System.Text.StringBuilder();
        var capture = new BashCapture((chunk, stderr) => (stderr ? error : output).Append(chunk));
        var large = await session.Bash("printf '%020000d' 0 >&2 & printf '%020000d' 0; wait", token: token, capture: capture).Completion;
        var zeros = new string('0', 16000);
        Assert(large.Value == new BashResult(0, zeros, zeros, false, true), "Both output streams have separate limits.");
        Assert(output.Length == 20000 && error.Length == 20000 && !capture.OutputIncomplete,
            "A host can observe both streams beyond the result budget.");
        var broken = new BashCapture((_, _) => throw new IOException(), "../outside", _ => throw new Exception());
        var drained = await session.Bash("printf hello", token: token, capture: broken).Completion;
        Assert(drained is { Cleanup: ProcessCleanup.Complete, Value.Stdout: "hello" } && broken.OutputIncomplete &&
            !broken.ArtifactSaved, "An observer failure cannot break cleanup or a confirmed exit.");
        var timeout = await session.Bash("printf partial; sleep 60", timeoutSeconds: 2, token: token).Completion;
        Assert(timeout is { Outcome: CallOutcome.TimedOut, Cleanup: ProcessCleanup.Complete }
            && timeout.Value == new BashResult(null, "partial", "", true, false), "Timeout retains partial output.");
        var invalid = await session.Bash("pwd", "..", token: token).Completion;
        Assert(invalid is { Outcome: CallOutcome.Rejected, Cleanup: ProcessCleanup.NotStarted }, "A bad workdir is rejected.");
        var cancelled = await session.Bash("pwd", token: new CancellationToken(true)).Completion;
        Assert(cancelled is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.NotStarted },
            "Caller cancellation prevents dispatch.");
    }

    private static async Task CheckEnvironmentAsync(ExecutionSession session, string root, CancellationToken token)
    {
        const string probe = "FORMLIGHT_ENV_FILTER_PROBE";
        string[] windowsKeys = ["SystemDrive", "ProgramData", "ALLUSERSPROFILE"];
        var saved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            saved[probe] = Environment.GetEnvironmentVariable(probe);
            Environment.SetEnvironmentVariable(probe, "should-not-leak");
            foreach (var key in windowsKeys)
            {
                var current = Environment.GetEnvironmentVariable(key);
                saved[key] = current;
                if (string.IsNullOrEmpty(current))
                {
                    current = key == "SystemDrive" ? "C:" : @"C:\ProgramData";
                    Environment.SetEnvironmentVariable(key, current);
                }
                expected[key] = current;
            }

            var reply = await session.Bash("env -0", token: token).Completion;
            Assert(reply is { Outcome: CallOutcome.Completed, Cleanup: ProcessCleanup.Complete, Value.ExitCode: 0 },
                $"Environment probe command failed: {reply}");
            var observed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in reply.Value!.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var split = entry.IndexOf('=');
                if (split > 0)
                    observed[entry[..split]] = entry[(split + 1)..];
            }

            Assert(!observed.ContainsKey(probe), "Unlisted environment probe leaked into Bash.");
            Assert(observed.ContainsKey("PATH"), "Existing allowlisted PATH variable was missing.");
            Assert(!Directory.Exists(Path.Combine(root, "%SystemDrive%")), "Literal %SystemDrive% directory appeared in workspace.");

            foreach (var key in windowsKeys)
            {
                if (OperatingSystem.IsWindows())
                {
                    Assert(observed.TryGetValue(key, out var value) &&
                        string.Equals(value, expected[key], StringComparison.Ordinal),
                        $"Windows Bash missed or altered {key}: expected '{expected[key]}', actual '{value ?? "<missing>"}'.");
                }
                else
                {
                    Assert(!observed.ContainsKey(key), $"Windows-only variable {key} leaked on non-Windows.");
                }
            }
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static async Task CheckStartFailureAsync(WorkspaceCatalog catalog, WorkspaceFixture roots, CancellationToken token)
    {
        await using var runtime = new ExecutionRuntime(catalog, Path.Combine(roots.PlainRoot, "missing-bash"), 1,
            TimeSpan.FromMinutes(1));
        var session = await runtime.OpenAsync(Plain, First, Owner, SessionAccess.Bash, token);
        var result = await session.Bash(": > failed", token: token).Completion;
        Assert(result is { Outcome: CallOutcome.StartFailed, Value: null, Cleanup: ProcessCleanup.NotStarted }
            && runtime.Activity.LastCompleted is { Failed: true } && !File.Exists(Path.Combine(roots.PlainRoot, "failed")),
            "A missing executable never counts as a command exit.");
    }

    private static async Task CheckBranchAsync(ExecutionRuntime runtime, WorkspaceFixture roots, ExecutionSession a,
        ExecutionSession shared, CancellationToken token)
    {
        var root = roots.FirstRoot;
        var switcher = a.Bash("""
            : > branch.ready
            while [[ ! -f branch.go ]]; do sleep 0.02; done
            GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null git switch -q -c changed
            """, token: token);
        await WaitForMarkerAsync(root, "branch", token);
        var queued = shared.Bash(": > stale", token: token);
        Assert(queued.Phase == CallPhase.Queued, "The second session is waiting before checkout.");
        await File.WriteAllTextAsync(Path.Combine(root, "branch.go"), "", token);
        Assert((await switcher.Completion).Value?.ExitCode == 0 && await GitAsync(root, token, "branch", "--show-current") == "changed",
            "The first command changed the branch under the lock.");
        Assert(await queued.Completion is { Outcome: CallOutcome.Conflict, Cleanup: ProcessCleanup.NotStarted }
            && !File.Exists(Path.Combine(root, "stale")), "The queued command cannot follow a checkout.");

        await GitAsync(root, token, "switch", "--detach", "-q");
        var detached = await runtime.OpenAsync(Repo, First, Owner, SessionAccess.Bash, token);
        Assert((await detached.Bash("printf detached", token: token).Completion).Value?.Stdout == "detached",
            "A newly bound session recognizes the detached commit.");
        await GitAsync(root, token, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "detached");
        Assert((await detached.Bash(": > stale", token: token).Completion).Outcome == CallOutcome.Conflict
            && !File.Exists(Path.Combine(root, "stale")), "A detached session cannot write to a different commit.");
    }

    private static async Task CheckReplacementAsync(WorkspaceFixture roots, ExecutionSession plain, CancellationToken token)
    {
        // Leave the original directory so that Windows can rename it while Bash still owns the lock.
        var running = plain.Bash("""
            cd .. || exit 1
            : > replace.ready
            while [[ ! -f replace.go ]]; do sleep 0.02; done
            """, token: token);
        var parent = Path.GetDirectoryName(roots.PlainRoot)!;
        await WaitForMarkerAsync(parent, "replace", token);
        var queued = plain.Bash(": > stale", token: token);
        Assert(queued.Phase == CallPhase.Queued, "The command queued while the original root existed.");
        Directory.Move(roots.PlainRoot, roots.PlainRoot + "-original");
        Directory.CreateDirectory(roots.PlainRoot);
        await File.WriteAllTextAsync(Path.Combine(parent, "replace.go"), "", token);
        Assert((await running.Completion).Value?.ExitCode == 0
            && await queued.Completion is { Outcome: CallOutcome.Conflict, Cleanup: ProcessCleanup.NotStarted }
            && !File.Exists(Path.Combine(roots.PlainRoot, "stale")), "A replacement root cannot receive a queued command.");
    }

    private static async Task CheckShutdownAsync(ExecutionRuntime runtime, string root, ExecutionSession session,
        CancellationToken token)
    {
        var running = session.Bash(": > stop.ready; sleep 60", token: token);
        await WaitForMarkerAsync(root, "stop", token);
        var queued = session.Bash(": > stopped", token: token);
        await runtime.DisposeAsync().AsTask().WaitAsync(token);
        Assert(await running.Completion is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.Complete }
            && await queued.Completion is { Outcome: CallOutcome.Cancelled, Cleanup: ProcessCleanup.NotStarted }
            && !File.Exists(Path.Combine(root, "stopped")), "Shutdown drains running and queued commands.");
    }
}
