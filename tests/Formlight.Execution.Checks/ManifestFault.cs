using Formlight.Execution.Recovery;

internal static class ManifestFault
{
    // The first replacement marks Applying. Interrupt the same checkpoint on finalization only.
    internal static Func<RecoveryManifestReplacementStage, string, Task> OnFinalRecord(
        RecoveryManifestReplacementStage target, string message)
    {
        var visits = 0;
        return (stage, _) => stage == target && ++visits == 2 ? throw new IOException(message) : Task.CompletedTask;
    }
}
