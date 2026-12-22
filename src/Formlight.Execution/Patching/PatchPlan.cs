using System.Collections.Immutable;
using System.Security.Cryptography;

namespace Formlight.Execution.Patching;

// A content snapshot, not an approval. Commit must validate it again under the workspace mutation lock.
internal sealed class PatchPlan(PatchService owner, ImmutableArray<PlannedPatchChange> changes, WorkspaceRevision target)
{
    internal PatchService Owner { get; } = owner;
    internal WorkspaceRevision Target { get; } = target;
    // The creation policy is captured with the plan; Unix creation still applies the process umask.
    public UnixFileMode? NewFileCreateMode { get; } = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public ImmutableArray<PlannedPatchChange> Changes { get; } = changes;

    // Fingerprint the plan, not its display diff. Unchanged lines outside the hunks, file
    // replacements, absent destinations and permission changes all matter to a reviewed write.
    internal string Revision(CallProgress? progress)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        // BinaryWriter prefixes strings with their length. All other fields have fixed sizes.
        writer.Write((progress?.Key.RunId ?? Guid.Empty).ToByteArray());
        writer.Write(progress?.Session?.Number ?? 0);
        writer.Write(Target.Identity.Device);
        writer.Write(Target.Identity.File);
        writer.Write(Target.Head ?? "");
        foreach (var change in Changes)
        {
            writer.Write(change.Summary.Action);
            writer.Write(change.Summary.Path);
            writer.Write(change.Summary.MoveTo ?? "");
            writer.Write(change.Before is not null);
            if (change.Before is { } before)
            {
                writer.Write(before.Identity.Device);
                writer.Write(before.Identity.File);
                writer.Write((int?)before.Mode ?? -1);
                writer.Write(SHA256.HashData(before.Bytes.AsSpan()));
            }
            writer.Write(change.After.HasValue);
            if (change.After is { } after)
                writer.Write(SHA256.HashData(after.AsSpan()));
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }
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
