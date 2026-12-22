using System.Collections.Immutable;
using System.Text;
using Formlight.Execution.Patching;

namespace Formlight.Execution.Recovery;

/// <summary>A local history entry for the selected project.</summary>
public sealed record RecoveryRecordSummary(Guid ChangeId, string Name, Guid? RecordRunId,
    DateTimeOffset? CreatedAtUtc, string State, int PathCount, string? Error);

/// <summary>The persisted manifest together with an inspection of the current project files.</summary>
public sealed record RecoveryRecordDetails(string ManifestJson, RecoveryPreviewResult Preview)
{
    internal static RecoveryRecordDetails Create(RecoveryManifest manifest, RecoveryPreviewResult preview)
    {
        return new(Encoding.UTF8.GetString(RecoveryManifestJson.Serialize(manifest)), preview);
    }
}

/// <summary>The new recovery record produced by a confirmed inverse patch.</summary>
public sealed record RecoveryRestoreResult(Guid SourceChangeId, Guid ChangeId, string State, bool CleanupIncomplete);

/// <summary>One inspection, with a confirmation available only for a complete conflict-free diff.</summary>
public sealed record RecoveryReview(RecoveryPreviewResult Preview, LocalRecoveryPreparation? Preparation);

/// <summary>A restore reached the write phase. Inspect its new record and verified file outcome.</summary>
public sealed class RecoveryRestoreException : Exception
{
    internal RecoveryRestoreException(Guid changeId, PatchCommitOutcome outcome, bool recordVerified, Exception cause)
        : base(cause.Message, cause)
    {
        ChangeId = changeId;
        VerifiedState = outcome.VerifiedState.ToString();
        CleanupIncomplete = !outcome.Installation.CleanupErrors.IsEmpty;
        RecordVerified = recordVerified;
    }

    /// <summary>The new record to inspect after a write or finalization failure.</summary>
    public Guid ChangeId { get; }
    /// <summary>The verified state of the project files.</summary>
    public string VerifiedState { get; }
    /// <summary>Whether temporary files still need cleanup.</summary>
    public bool CleanupIncomplete { get; }
    /// <summary>Whether the final record was saved and read back.</summary>
    public bool RecordVerified { get; }
}

/// <summary>The exact one-use preview that the local owner must confirm.</summary>
public sealed class LocalRecoveryPreparation
{
    internal LocalRecoveryPreparation(RecoveryRestorePlan plan)
    {
        Plan = plan;
    }

    internal RecoveryRestorePlan Plan { get; }

    /// <summary>The complete inverse diff for this preparation.</summary>
    public RecoveryPreviewResult Preview => Plan.Preview;
}

/// <summary>Local management access to the project's recorded patches.</summary>
public sealed class LocalRecoverySession
{
    private readonly RecoveryStore _store;
    private readonly ProjectWorkspace _workspace;
    private readonly RecoveryPreviewService _previews;
    private readonly RecoveryRestoreService _restores;
    private readonly CancellationToken _stopping;

    /// <summary>The project whose changes are visible in this session.</summary>
    public string ProjectRoot => _store.ProjectRoot;

    internal LocalRecoverySession(ProjectWorkspace workspace, PatchService patches, RecoveryStore store, CancellationToken stopping)
    {
        _workspace = workspace;
        _store = store;
        _previews = new(workspace, store);
        _restores = new(workspace, patches, store, _previews);
        _stopping = stopping;
    }

    /// <summary>Opens local maintenance while the writable runtime is stopped.</summary>
    public static LocalRecoverySession Open(WorkspaceCatalog catalog, WorkspaceKey key)
    {
        var (workspace, location) = catalog.Resolve(key);
        var store = new RecoveryStore(Guid.CreateVersion7(), location);
        var patches = new PatchService(workspace, store, CancellationToken.None);
        return new(workspace, patches, store, CancellationToken.None);
    }

    /// <summary>Returns the current branch reference or detached commit, or null outside Git.</summary>
    public async Task<string?> CurrentHeadAsync(CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return (await _workspace.CaptureRevisionAsync(call.Token)).Head;
    }

    /// <summary>Lists records for this project, newest first.</summary>
    public async Task<ImmutableArray<RecoveryRecordSummary>> ListAsync(CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return await _store.ListAsync(call.Token);
    }

    /// <summary>Reads a record and reports any conflicts with the current workspace.</summary>
    public async Task<RecoveryRecordDetails> ReadAsync(Guid changeId, CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return await _previews.ReadAsync(changeId, call.Token);
    }

    /// <summary>Prepares the complete inverse diff for local confirmation.</summary>
    public async Task<LocalRecoveryPreparation> PrepareAsync(Guid changeId, CancellationToken token = default)
    {
        var review = await ReviewAsync(changeId, token);
        return review.Preparation ?? throw new WorkspaceException("Restoration requires a complete conflict-free committed-record preview. Blocking reasons: " + string.Join(", ", review.Preview.Blockers));
    }

    /// <summary>Inspects the record once and binds any executable preparation to the displayed diff.</summary>
    public async Task<RecoveryReview> ReviewAsync(Guid changeId, CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return await _restores.ReviewAsync(changeId, call.Token);
    }

    /// <summary>Revalidates the confirmed preview and records its restoration as a new change.</summary>
    public async Task<RecoveryRestoreResult> RestoreAsync(LocalRecoveryPreparation preparation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        RecoveryRestoreCommit restored;
        try
        {
            restored = await _restores.CommitAsync(preparation.Plan, call.Token);
        }
        catch (RecoveryFinalizationException error)
        {
            throw new RecoveryRestoreException(error.Record.Manifest.ChangeId, error.Outcome, false, error);
        }
        if (restored.Commit.Outcome.VerifiedState != PatchCommitState.Committed)
        {
            throw new RecoveryRestoreException(restored.Commit.Record.Manifest.ChangeId, restored.Commit.Outcome, true,
                new RecordedPatchExecutionException(restored.Commit));
        }
        var manifest = restored.Commit.Record.Manifest;
        return new(restored.SourceChangeId, manifest.ChangeId, manifest.State.ToString(), !restored.Commit.Outcome.Installation.CleanupErrors.IsEmpty);
    }
}
