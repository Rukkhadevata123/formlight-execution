using System.Collections.Immutable;

namespace Formlight.Execution.Patching;

/// <summary>State verified on disk after patch installation.</summary>
public enum PatchCommitState
{
    /// <summary>The requested changes were verified.</summary>
    Committed,
    /// <summary>The original contents were restored.</summary>
    RolledBack,
    /// <summary>Some changes or rollback steps could not be verified.</summary>
    Incomplete
}
internal enum PatchCommitStage { Staged, BeforeInstall, Installed, BeforeVerification }

// One applying record gets one context. This is an in-process binding, not approval or a saved token.
internal sealed class PatchExecutionContext(PatchPlan plan)
{
    private int _started;
    private int _invalidated;
    internal void Start(PatchPlan candidate)
    {
        if (!ReferenceEquals(plan, candidate) || Volatile.Read(ref _invalidated) != 0)
            throw new InvalidOperationException("The patch execution context is invalid or belongs to another plan.");
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            throw new InvalidOperationException("The patch execution context has already been used.");
    }
    internal void Invalidate()
    {
        Interlocked.Exchange(ref _invalidated, 1);
    }
}

internal sealed record VerifiedPatchPath(string Path, TextFile? File);

// Installation and observation are separate: a verification failure never changes what the engine attempted.
internal sealed record PatchInstallation(PatchCommitState State, Exception? Failure,
    ImmutableArray<Exception> RollbackErrors, ImmutableArray<Exception> CleanupErrors);

internal sealed record PatchCommitOutcome(PatchExecutionContext Context, PatchInstallation Installation,
    ImmutableArray<VerifiedPatchPath> Paths, Exception? VerificationFailure)
{
    internal PatchCommitState VerifiedState => VerificationFailure is null ? Installation.State : PatchCommitState.Incomplete;
}
