using Formlight.Execution.Recovery;

namespace Formlight.Execution.Processes;

/// <summary>Consumes a borrowed chunk synchronously. The two pipes can call concurrently.</summary>
public delegate void BashOutput(ReadOnlySpan<char> text, bool standardError);

/// <summary>Optional per-call observation by a trusted host. Capture failures never prevent pipe drainage.</summary>
/// <remarks>On exit zero the host can copy one regular project file before the mutation lease is released.
/// The stream is borrowed for the callback only. The host owns retention and size limits.</remarks>
public sealed class BashCapture(BashOutput output, string? artifactPath = null, Action<Stream>? saveArtifact = null)
{
    /// <summary>At least one output callback failed.</summary>
    public bool OutputIncomplete { get; private set; }

    /// <summary>The requested file was found and the host accepted it.</summary>
    public bool ArtifactSaved { get; private set; }

    internal void Append(ReadOnlySpan<char> text, bool standardError)
    {
        try { output(text, standardError); }
        catch (Exception) { OutputIncomplete = true; }
    }

    internal void Collect(ProjectWorkspace workspace)
    {
        if (artifactPath is null || saveArtifact is null)
            return;
        try
        {
            workspace.VerifyIdentity();
            using var file = RecoveryFileSystem.OpenSharedRead(workspace.ResolveFile(artifactPath));
            saveArtifact(file);
            ArtifactSaved = true;
        }
        catch (Exception)
        {
            // A missing or inaccessible output must not change the verified process exit status.
        }
    }
}
