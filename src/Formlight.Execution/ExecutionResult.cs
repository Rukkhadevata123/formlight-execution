using System.ComponentModel;
using System.Text.Json;
using Formlight.Execution.Recovery;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;

namespace Formlight.Execution;

/// <summary>Evidence available for child process cleanup.</summary>
public enum ProcessCleanup
{
    /// <summary>No child started.</summary>
    NotStarted,
    /// <summary>Termination or output drain could not be verified.</summary>
    Unconfirmed,
    /// <summary>The child terminated and its output streams drained.</summary>
    Complete
}
/// <summary>The verified outcome and any output, diagnostic or patch receipt available at completion.</summary>
public sealed record ExecutionResult<T>(CallOutcome Outcome, T? Value, ProcessCleanup Cleanup, string? Error = null,
    PatchReceipt? Patch = null);

/// <summary>A live call with a stable identity and one authoritative completion.</summary>
public sealed class ExecutionCall<T>
{
    private readonly CallProgress _progress;

    internal ExecutionCall(CallProgress progress, Task<ExecutionResult<T>> completion)
    {
        _progress = progress;
        Completion = completion;
    }

    /// <summary>Identifies this operation for correlation and cancellation.</summary>
    public CallKey Key => _progress.Key;
    /// <summary>Display identity, if the binding was accepted.</summary>
    public SessionDisplay? Session => _progress.Session;
    /// <summary>Most recently observed phase.</summary>
    public CallPhase Phase => _progress.Phase;
    /// <summary>Final result after execution and cleanup.</summary>
    public Task<ExecutionResult<T>> Completion { get; }
}

// Normalize only expected operation failures. Preserve the verified patch receipt after late cancellation.
internal static class ExecutionResults
{
    internal static async Task<ExecutionResult<T>> RunAsync<T>(CallProgress progress, Func<CallProgress, Task<T>> execute)
    {
        try
        {
            var value = await execute(progress);
            var outcome = value is BashResult { TimedOut: true } ? CallOutcome.TimedOut : CallOutcome.Completed;
            return new(outcome, value, progress.Cleanup, Patch: progress.Patch);
        }
        catch (RecordedPatchExecutionException error)
        {
            var facts = error.Commit.Outcome;
            var outcome = facts.VerifiedState == PatchCommitState.Incomplete ? CallOutcome.PartialFailure
                : facts.Installation.Failure switch
                {
                    OperationCanceledException => CallOutcome.Cancelled,
                    WorkspaceConflictException => CallOutcome.Conflict,
                    _ => CallOutcome.Failed
                };
            return new(outcome, default, progress.Cleanup, error.Message, progress.Patch);
        }
        catch (RecoveryFinalizationException error)
        {
            return new(CallOutcome.Uncertain, default, progress.Cleanup, error.Message, progress.Patch);
        }
        catch (OperationCanceledException)
        {
            return new(CallOutcome.Cancelled, default, progress.Cleanup, Patch: progress.Patch);
        }
        catch (WorkspaceException error)
        {
            var outcome = error is WorkspaceConflictException ? CallOutcome.Conflict : CallOutcome.Rejected;
            return new(outcome, default, progress.Cleanup, error.Message, progress.Patch);
        }
        catch (Exception error) when (typeof(T) == typeof(SessionReadResult)
            && error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var message = error switch
            {
                FileNotFoundException or DirectoryNotFoundException => "File does not exist.",
                UnauthorizedAccessException => "Access denied by the operating system.",
                ArgumentException => "Invalid project path.",
                _ => "Cannot read a regular file at that project path."
            };
            return new(CallOutcome.Failed, default, progress.Cleanup, message);
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
            or TimeoutException or ArgumentException or JsonException or InvalidDataException)
        {
            var outcome = progress.Phase switch
            {
                CallPhase.Starting => CallOutcome.StartFailed,
                _ when progress.Cleanup != ProcessCleanup.NotStarted => CallOutcome.Uncertain,
                _ => CallOutcome.Failed
            };
            return new(outcome, default, progress.Cleanup, "Could not complete the workspace operation.", progress.Patch);
        }
    }
}
