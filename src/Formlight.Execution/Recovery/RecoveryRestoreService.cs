using Formlight.Execution.Patching;
using System.Collections.Immutable;

namespace Formlight.Execution.Recovery;

// The local owner confirms the exact inverse diff held by this single-use preparation.
internal sealed class RecoveryRestorePlan
{
    private readonly RecoveryRestoreService _owner;
    private int _started;
    internal RecoveryRestorePlan(RecoveryRestoreService owner, RecoveryInspection inspection, PatchPlan plan)
    {
        _owner = owner;
        Preview = inspection.Preview;
        Source = inspection.Record;
        Plan = plan;
    }
    internal RecoveryPreviewResult Preview { get; }
    internal RecoveryRecordSnapshot Source { get; }
    internal PatchPlan Plan { get; }
    internal void Validate(RecoveryRestoreService owner)
    {
        if (!ReferenceEquals(owner, _owner))
            throw new InvalidOperationException("The restore plan belongs to another session or restore coordinator.");
        if (Volatile.Read(ref _started) != 0)
            throw new InvalidOperationException("This one-time restore plan has already been used; obtain a new preview.");
    }
    internal void Start(RecoveryRestoreService owner)
    {
        Validate(owner);
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            throw new InvalidOperationException("This one-time restore plan has already been used.");
    }
}

internal sealed record RecoveryRestoreCommit(Guid SourceChangeId, RecordedPatchCommit Commit);

// LocalRecoverySession coordinates these primitives after the local management host review and confirmation.
// The opaque preparation is tied to its exact engine; it is never a tool argument or stored token.
internal sealed class RecoveryRestoreService
{
    private readonly ProjectWorkspace _workspace;
    private readonly PatchService _patches;
    private readonly RecoveryPreviewService _previews;
    public RecoveryRestoreService(ProjectWorkspace workspace, PatchService patches, RecoveryStore store, RecoveryPreviewService previews)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(patches);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(previews);
        if (!patches.OwnsWorkspace(workspace) || !previews.IsFor(workspace, store))
            throw new ArgumentException("Restore execution must share the exact workspace, patch service and recovery store used for preview.");
        _workspace = workspace;
        _patches = patches;
        _previews = previews;
    }

    public async Task<RecoveryReview> ReviewAsync(Guid changeId, CancellationToken cancellationToken = default)
    {
        if (changeId == Guid.Empty)
            throw new ArgumentException("A nonempty recovery record ID is required.", nameof(changeId));

        using var lease = await _workspace.Mutations.EnterAsync(cancellationToken);
        var inspection = await _previews.InspectUnderLockAsync(changeId, cancellationToken).ConfigureAwait(false);
        if (!inspection.Preview.Blockers.IsEmpty || inspection.Preview.Diff is null)
            return new(inspection.Preview, null);

        var plan = CreatePatchPlan(inspection.Changes, inspection.Record.Manifest.Workspace);
        var executable = await Task.Run(() => PatchDiffBuilder.Create(plan, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (executable.Diff != inspection.Preview.Diff || executable.Statistics != inspection.Preview.Statistics)
            throw new InvalidOperationException("The restore plan does not reproduce the complete reviewed diff.");

        cancellationToken.ThrowIfCancellationRequested();
        return new(inspection.Preview, new LocalRecoveryPreparation(new(this, inspection, plan)));
    }

    public async Task<RecoveryRestoreCommit> CommitAsync(RecoveryRestorePlan preparation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        preparation.Validate(this);

        using var lease = await _workspace.EnterMutationAsync(preparation.Plan.Target, _patches.Writer, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        preparation.Start(this);

        var commit = await _patches.CommitRecordedUnderLockAsync(preparation.Plan,
            token => _previews.ValidateRecordAsync(preparation.Source, token), cancellationToken).ConfigureAwait(false);
        return new(preparation.Source.Manifest.ChangeId, commit);
    }

    private PatchPlan CreatePatchPlan(ImmutableArray<PatchDiffChange> changes, WorkspaceRevision target)
    {
        var planned = changes.Select(change => new PlannedPatchChange(
            _workspace.ResolveFile(change.Summary.Path), _workspace.ResolveFile(change.Summary.MoveTo ?? change.Summary.Path),
            change.Before, change.After, change.Summary, change.AfterMode)).ToImmutableArray();
        return new PatchPlan(_patches, planned, target);
    }

}
