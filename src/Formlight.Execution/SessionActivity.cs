using System.Collections.Immutable;
using System.Diagnostics;
using Formlight.Execution.Patching;

namespace Formlight.Execution;

/// <summary>Local display identity. The number is unique within a run and cannot authorize a call.</summary>
public sealed record SessionDisplay(WorkspaceKey Workspace, long Number);

/// <summary>One execution within the lifetime of a single run.</summary>
public readonly record struct CallKey(Guid RunId, Guid CallId);

/// <summary>Current step in a workspace operation.</summary>
public enum CallPhase
{
    /// <summary>Validating the request or rechecking the target.</summary>
    Checking,
    /// <summary>Waiting for the workspace mutation lock.</summary>
    Queued,
    /// <summary>Starting a child process.</summary>
    Starting,
    /// <summary>Performing the operation.</summary>
    Running,
    /// <summary>Draining a process or finalizing a recovery record.</summary>
    CleaningUp,
    /// <summary>The outcome is known.</summary>
    Finished
}

/// <summary>Result of an execution, independent of whether cancellation was requested.</summary>
public enum CallOutcome
{
    /// <summary>Finished normally. A command can still have a nonzero exit code.</summary>
    Completed,
    /// <summary>Invalid request or insufficient access.</summary>
    Rejected,
    /// <summary>The target changed.</summary>
    Conflict,
    /// <summary>Cancelled by a caller or the host.</summary>
    Cancelled,
    /// <summary>The command exceeded its deadline.</summary>
    TimedOut,
    /// <summary>The command could not start.</summary>
    StartFailed,
    /// <summary>The operation failed.</summary>
    Failed,
    /// <summary>Part of the patch may remain installed.</summary>
    PartialFailure,
    /// <summary>Check the workspace and recovery record before retrying.</summary>
    Uncertain
}

/// <summary>Payload-free facts for a live operation or the last result in a session.</summary>
public sealed record CallSnapshot(CallKey Key, string Tool, CallPhase Phase, TimeSpan Elapsed,
    bool CancellationRequested, CallOutcome? Outcome, int? ExitCode, Guid? ChangeId, bool CleanupIncomplete);

/// <summary>Local view of a session. Excludes caller identities and the session handle.</summary>
public sealed record SessionSnapshot(SessionDisplay Display, string? BoundHead, bool Closing,
    ImmutableArray<CallSnapshot> Calls, CallSnapshot? LastCompleted);

internal sealed class CallProgress(CallKey key, string tool)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    internal CallKey Key { get; } = key;
    internal SessionDisplay? Session { get; set; }
    internal volatile CallPhase Phase = CallPhase.Checking;
    internal ProcessCleanup Cleanup { get; set; }
    internal PatchReceipt? Patch { get; set; }

    internal CallSnapshot Snapshot(bool cancelling = false, CallOutcome? outcome = null, int? exitCode = null)
    {
        // Only the completing operation may read finalization facts, after all writes have stopped.
        return new(Key, tool, Phase, Stopwatch.GetElapsedTime(_started), cancelling, outcome, exitCode,
            outcome is null ? null : Patch?.ChangeId, outcome is not null && Patch?.CleanupIncomplete == true);
    }
}
