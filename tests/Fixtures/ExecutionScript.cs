using Formlight.Execution.Patching;
using Formlight.Execution.Processes;
using Formlight.Execution;
using static Check;
using static Formlight.Execution.ExecutionRuntime;

// Inputs for direct C# execution and later MCP replay. Only the host knows the fixture paths.
internal static class ExecutionScript
{
    internal readonly record struct ToolCallId(string Value);
    internal sealed record Reply(ToolCallId Id, CallKey Key, ExecutionResult<BashResult> Result);

    internal const string Registry = "tests.list";
    internal const string Source = "checks/verify.txt";
    internal const string FirstAssertion = "Assert.Equal(\"甲\", actual)";
    internal const string SecondAssertion = "Assert.Equal(\"乙\", actual)";
    internal const string EditFirst = "*** Begin Patch\n*** Update File: target.txt\n@@\n-base\n+first\n*** End Patch";
    internal const string EditSecond = "*** Begin Patch\n*** Update File: target.txt\n@@\n-base\n+second\n*** End Patch";
    internal const string TestCommand = """
        set -e
        mkdir -p build
        tail -n 1 target.txt > build/result
        cat build/result
        """;

    internal static async Task<PatchReceipt> EditAndTestAsync(ExecutionSession session, bool first, CancellationToken token)
    {
        var input = await session.ReadFile("target.txt", token: token).Completion;
        Assert(input.Value?.File.Content == "header\nbase\n", "The script recognizes the checked-out input.");
        var patch = first ? EditFirst : EditSecond;
        var preview = await session.ApplyPatch(patch, true, token).Completion;
        Assert(preview is { Outcome: CallOutcome.Completed, Value: { DryRun: true, Commit: null }, Patch: null }
            && preview.Value.Statistics is { AddedLines: 1, RemovedLines: 1 }, "Preview shows one line without a commit.");
        var applied = await session.ApplyPatch(patch, false, token).Completion;
        Assert(applied.Outcome == CallOutcome.Completed && applied.Value?.Diff == preview.Value!.Diff
            && applied.Patch is { VerifiedState: PatchCommitState.Committed, RecordVerified: true, CleanupIncomplete: false },
            "Unchanged input produced the reviewed diff and a verified commit.");
        var test = await session.Bash(TestCommand, token: token).Completion;
        Assert(test.Value == new BashResult(0, first ? "first\n" : "second\n", "", false, false),
            "The test command sees only the selected worktree's edit.");
        var receipt = applied.Patch!;
        Assert(applied.Value!.Commit is { State: "Committed" } commit && commit.RunId == receipt.RunId
            && commit.ChangeId == receipt.ChangeId, "The commit and execution result identify the same record.");
        return receipt;
    }

    internal static async Task<string> ReadAssertionAsync(ExecutionSession session, CancellationToken token)
    {
        var registry = await session.ReadFile(Registry, 1, 1, token).Completion;
        Assert(registry is { Outcome: CallOutcome.Completed, Value.File.Content: Source + "\n" },
            "The registry selects the assertion file by relative path.");
        var assertion = await session.ReadFile(registry.Value!.File.Content.TrimEnd(), 2, 2, token).Completion;
        Assert(assertion is { Outcome: CallOutcome.Completed, Value.File.Path: Source, Value.File.StartLine: 2 }
            && assertion.Value.Project == session.Handle.Project && assertion.Value.Workspace == session.Handle.Workspace,
            "The assertion is read from the bound workspace.");
        return assertion.Value!.File.Content;
    }

    internal static async Task<Reply> RunAsync(ExecutionSession session, ToolCallId id, CancellationToken token)
    {
        var command = SelectCommand(await ReadAssertionAsync(session, token));
        var call = session.Bash(command, "checks", token: token);
        return new Reply(id, call.Key, await call.Completion);
    }

    internal static string SelectCommand(string assertion)
    {
        // Never interpolate the registry or the assertion text into a command.
        return assertion switch
        {
            FirstAssertion => """
                : > first.ready
                while [[ ! -f first.go ]]; do sleep 0.02; done
                printf 'first/%s/%s' "${PWD##*/}" "$(<../README.md)"
                """,
            SecondAssertion => """
                printf 'second/%s/%s' "${PWD##*/}" "$(<../README.md)"
                """,
            _ => throw new InvalidOperationException("No preset command for this assertion.")
        };
    }
}
