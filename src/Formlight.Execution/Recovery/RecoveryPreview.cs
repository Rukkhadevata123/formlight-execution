using Formlight.Execution.Patching;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Execution.Recovery;

/// <summary>A path or record that changed before restoration.</summary>
public sealed record RecoveryConflict(string? Path, string Reason, string Message);

// Local read-only observation, not an approval, a stored-record proof or an executable restore plan.
// Restoration re-reads the record, rechecks the workspace and requires explicit local confirmation.
/// <summary>Complete inverse diff and conflicts observed for one record.</summary>
public sealed record RecoveryPreviewResult(Guid RunId, Guid ChangeId, Guid RecordRunId, string RecordState,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Diff,
    ImmutableArray<PatchFileDiff> Changes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] PatchStatistics? Statistics,
    ImmutableArray<RecoveryConflict> Conflicts, ImmutableArray<string> Blockers);
