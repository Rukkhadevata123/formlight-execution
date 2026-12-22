using Formlight.Execution.Recovery;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Execution.Patching;

/// <summary>File operation, relative paths, and exact before/after byte counts.</summary>
public sealed record PatchChange(string Action, string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MoveTo, int BeforeBytes, int AfterBytes);

// Independent implementation of the Codex patch syntax; see README for references and differences.
internal sealed partial class PatchService(ProjectWorkspace workspace, RecoveryStore recovery, CancellationToken stopping,
    Func<PatchCommitStage, int, Task>? checkpoint = null)
{
    internal string ProjectRoot => workspace.Root;
    internal WorkspaceWriter? Writer { get; init; }
    internal bool OwnsWorkspace(ProjectWorkspace candidate)
    {
        return ReferenceEquals(workspace, candidate);
    }

    internal async Task<PatchApplyResult> ApplyAsync(string patch, bool dryRun, CancellationToken token,
        WorkspaceExecution? execution = null, string? expectedRevision = null)
    {
        if (dryRun && expectedRevision is not null)
            throw new WorkspaceException("A preview cannot also commit a reviewed revision.");
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        var progress = execution?.Progress;
        var target = execution?.Target ?? await workspace.CaptureRevisionAsync(call.Token);
        using var lease = await workspace.EnterMutationAsync(target, Writer, call.Token, progress);
        progress?.Phase = CallPhase.Running;
        const string stale = "The patch or its target files changed. Read the files and preview again.";
        PatchPlan plan;
        try
        {
            plan = await PrepareAsync(patch, target, call.Token);
        }
        catch (WorkspaceException) when (expectedRevision is not null)
        {
            throw new WorkspaceConflictException(stale);
        }
        // Check the very plan that will be validated again during staging and installation.
        // No recovery record or staged file exists at this point.
        var revision = dryRun || expectedRevision is not null ? plan.Revision(progress) : null;
        if (expectedRevision is not null && expectedRevision != revision)
            throw new WorkspaceConflictException(stale);
        var preview = PatchDiffBuilder.Create(plan, call.Token);
        PatchCommitSummary? summary = null;
        if (!dryRun)
        {
            var committed = await CommitRecordedUnderLockAsync(plan, null, call.Token, progress);
            if (committed.Outcome.VerifiedState != PatchCommitState.Committed)
                throw new RecordedPatchExecutionException(committed);
            var manifest = committed.Record.Manifest;
            summary = new(manifest.RunId, manifest.ChangeId, manifest.State.ToString(), !committed.Outcome.Installation.CleanupErrors.IsEmpty);
        }
        return new(dryRun, preview.Diff, preview.Files, preview.Statistics, summary)
        { Revision = dryRun ? revision : null };
    }

    private async Task<PatchPlan> PrepareAsync(string patch, WorkspaceRevision target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        workspace.ResolveDirectory(".");
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var changes = ImmutableArray.CreateBuilder<PlannedPatchChange>();
        foreach (var operation in Parse(patch))
        {
            token.ThrowIfCancellationRequested();
            changes.Add(await PrepareChangeAsync(operation, paths, token));
        }
        ValidatePathHierarchy(paths);
        return new PatchPlan(this, changes.ToImmutable(), target);
    }

    private async Task<PlannedPatchChange> PrepareChangeAsync(Operation operation, HashSet<string> paths, CancellationToken cancellationToken)
    {
        var source = workspace.ResolveFile(operation.Path);
        var destination = operation.MoveTo is null ? source : workspace.ResolveFile(operation.MoveTo);
        if (!paths.Add(source) || (destination != source && !paths.Add(destination)))
            throw new WorkspaceException("A patch may touch each path only once; split move chains into separate calls.");
        if (Directory.Exists(source) || Directory.Exists(destination))
            throw new WorkspaceException("Patch operations require file paths, not directories.");
        if ((operation.Action == "add" || operation.MoveTo is not null) && File.Exists(destination))
            throw new WorkspaceConflictException("An add/move destination already exists.");

        var before = operation.Action == "add"
            ? null : await workspace.SnapshotRegularAsync(source, cancellationToken).ConfigureAwait(false);
        ImmutableArray<byte>? after = operation.Action switch
        {
            "add" => ProjectWorkspace.Encode(operation.Content!).ToImmutableArray(),
            "update" => ProjectWorkspace.Encode(Update(before!.Text, operation.Chunks), before.HasBom).ToImmutableArray(),
            _ => null
        };
        var summary = new PatchChange(operation.MoveTo is null ? operation.Action : "move", workspace.Relative(source),
            operation.MoveTo is null ? null : workspace.Relative(destination), before?.Bytes.Length ?? 0, after?.Length ?? 0);
        return new PlannedPatchChange(source, destination, before, after, summary);
    }

    private void ValidatePathHierarchy(HashSet<string> paths)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in paths)
        {
            if (paths.Any(other => other.StartsWith(path + Path.DirectorySeparatorChar, comparison)))
                throw new WorkspaceException("Patch file paths cannot be ancestors of other patch paths.");
            for (var parent = Path.GetDirectoryName(path); parent != workspace.Root && parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (File.Exists(parent))
                    throw new WorkspaceException("A parent path is a file.");
            }
        }
    }

    // Caller retains the workspace mutation lock, including any surrounding recovery transaction.
    private async Task<PatchCommitOutcome> ExecuteAndVerifyCoreAsync(PatchPlan plan, PatchExecutionContext context, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? validateSourceRecord = null)
    {
        // Reject stale plans before creating any directories, staging files or rollback backups.
        context.Start(plan);
        try
        {
            await ValidatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            if (validateSourceRecord is not null)
                await validateSourceRecord(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // An Applying attempt that was refused before staging still needs truthful final
            // evidence. Verify the original state; external changes downgrade it to Incomplete.
            var declined = new PatchInstallation(PatchCommitState.RolledBack, failure, [], []);
            return await VerifyOutcomeCoreAsync(plan, context, declined).ConfigureAwait(false);
        }
        var outcome = await CommitCoreAsync(plan, cancellationToken, validateSourceRecord).ConfigureAwait(false);
        return await VerifyOutcomeCoreAsync(plan, context, outcome).ConfigureAwait(false);
    }

    private async Task ValidatePlanAsync(PatchPlan plan, CancellationToken cancellationToken)
    {
        workspace.ResolveDirectory(".");
        foreach (var change in plan.Changes)
            await ValidateChangeAsync(change, cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidateChangeAsync(PlannedPatchChange change, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        workspace.ResolveFile(workspace.Relative(change.Source));
        workspace.ResolveFile(workspace.Relative(change.Destination));
        if (!Directory.Exists(workspace.Root))
            throw new WorkspaceException("The project root no longer exists.");
        if (Directory.Exists(change.Source) || Directory.Exists(change.Destination))
            throw new WorkspaceException("A patch path became a directory; prepare a new plan.");
        foreach (var path in new[] { change.Source, change.Destination })
        {
            for (var parent = Path.GetDirectoryName(path); parent != workspace.Root && parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (File.Exists(parent))
                    throw new WorkspaceException("A patch parent path became a file; prepare a new plan.");
            }
        }
        if (change.Before is not null)
        {
            var current = await workspace.SnapshotRegularAsync(change.Source, cancellationToken).ConfigureAwait(false);
            if (current.Identity != change.Before.Identity || current.Mode != change.Before.Mode ||
                !current.Bytes.AsSpan().SequenceEqual(change.Before.Bytes.AsSpan()))
            {
                throw new WorkspaceConflictException("A file changed since the patch was prepared; prepare a new plan.");
            }
        }
        if ((change.Before is null || change.Source != change.Destination) && File.Exists(change.Destination))
            throw new WorkspaceConflictException("A patch destination appeared since the patch was prepared.");
    }
}
