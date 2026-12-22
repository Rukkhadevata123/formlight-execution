using System.Collections.Immutable;

namespace Formlight.Execution.Patching;

// A content snapshot, not an approval. Commit must validate it again under the workspace mutation lock.
internal sealed class PatchPlan(PatchService owner, ImmutableArray<PlannedPatchChange> changes, WorkspaceRevision target)
{
    internal PatchService Owner { get; } = owner;
    internal WorkspaceRevision Target { get; } = target;
    // The creation policy is captured with the plan; Unix creation still applies the process umask.
    public UnixFileMode? NewFileCreateMode { get; } = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public ImmutableArray<PlannedPatchChange> Changes { get; } = changes;
}

internal sealed record PlannedPatchChange(string Source, string Destination, TextFile? Before,
    ImmutableArray<byte>? After, PatchChange Summary, UnixFileMode? ExactAfterMode = null)
{
    // Ordinary adds request the plan's restrictive creation mode. Restoration may require an exact
    // recorded mode; installation and verification must both honor it, including restored additions.
    internal UnixFileMode? TargetMode(PatchPlan plan)
    {
        return After is null ? null : ExactAfterMode ?? Before?.Mode ?? plan.NewFileCreateMode;
    }

    /// <summary>A new file without an exact recorded mode: the OS umask may narrow the requested mode.</summary>
    internal bool RequestsCreationMode => Before is null && ExactAfterMode is null;
}
