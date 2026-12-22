using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Execution.Patching;

// Byte counts describe complete +/- UTF-8 lines (including their endings) and BOM changes.
// Context, display escapes and path-only moves do not contribute to these counts.
/// <summary>Changed line counts and UTF-8 byte totals.</summary>
public sealed record PatchStatistics(int AddedLines, int RemovedLines, long AddedBytes, long RemovedBytes)
{
    /// <summary>Adds the statistics for two sets of changes.</summary>
    public static PatchStatistics operator +(PatchStatistics left, PatchStatistics right)
    {
        return new(
        left.AddedLines + right.AddedLines, left.RemovedLines + right.RemovedLines,
        left.AddedBytes + right.AddedBytes, left.RemovedBytes + right.RemovedBytes);
    }
}

/// <summary>Diff statistics for one affected file operation.</summary>
public sealed record PatchFileDiff(PatchChange Summary, PatchStatistics Statistics);

/// <summary>Identity and state of a committed batch.</summary>
public sealed record PatchCommitSummary(Guid RunId, Guid ChangeId, string State, bool CleanupIncomplete);
/// <summary>Reviewed changes and an optional commit summary.</summary>
public sealed record PatchApplyResult(bool DryRun, string Diff, ImmutableArray<PatchFileDiff> Changes,
    PatchStatistics Statistics, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] PatchCommitSummary? Commit)
{
    /// <summary>Precondition for applying this preview in the same live session.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Revision { get; init; }
}
