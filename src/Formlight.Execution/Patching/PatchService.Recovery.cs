using Formlight.Execution.Recovery;

namespace Formlight.Execution.Patching;

// Internal transaction facts, not a public tool result or an approval capability.
internal sealed record RecordedPatchCommit(RecoveryStore.PreparedRecord Record, PatchCommitOutcome Outcome);
/// <summary>Evidence from a patch transaction, including a failed or interrupted commit.</summary>
public sealed record PatchReceipt(Guid RunId, Guid ChangeId, PatchCommitState? VerifiedState,
    bool RecordVerified, bool CleanupIncomplete);

internal sealed partial class PatchService
{
    // Trusted internal coordinator entry. Caller retains this service's actual workspace mutex;
    // restoration uses this core so source validation and recorded mutation share one lock scope.
    internal async Task<RecordedPatchCommit> CommitRecordedUnderLockAsync(PatchPlan plan,
        Func<CancellationToken, Task>? validateSourceRecord, CancellationToken cancellationToken, CallProgress? progress = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!ReferenceEquals(plan.Owner, this))
            throw new WorkspaceException("The patch plan belongs to a different patch service.");
        await ValidatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
        if (validateSourceRecord is not null)
            await validateSourceRecord(cancellationToken).ConfigureAwait(false);
        await plan.Target.VerifyAsync(workspace, cancellationToken);
        var record = await recovery.PrepareAsync(plan, cancellationToken).ConfigureAwait(false);
        progress?.Patch = new PatchReceipt(record.Manifest.RunId, record.Manifest.ChangeId, null, false, false);
        await ValidatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
        if (validateSourceRecord is not null)
            await validateSourceRecord(cancellationToken).ConfigureAwait(false);
        await recovery.BeginApplyingAsync(record, plan, cancellationToken).ConfigureAwait(false);
        var outcome = await ExecuteAndVerifyCoreAsync(plan, record.ExecutionContext, cancellationToken, validateSourceRecord).ConfigureAwait(false);
        // Never drop real finalization or relabel installed files because of a late caller cancellation.
        progress?.Phase = CallPhase.CleaningUp;
        var receipt = new PatchReceipt(record.Manifest.RunId, record.Manifest.ChangeId, outcome.VerifiedState,
            false, !outcome.Installation.CleanupErrors.IsEmpty);
        progress?.Patch = receipt;
        await recovery.CompleteAsync(record, plan, outcome).ConfigureAwait(false);
        progress?.Patch = receipt with { RecordVerified = true };
        return new(record, outcome);
    }
}
