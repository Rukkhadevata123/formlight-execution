using System.Text;
using Formlight.Execution.Recovery;

namespace Formlight.Execution;

public sealed partial class ProjectWorkspace
{
    internal string Relative(string path)
    {
        return Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    internal async Task<TextFile> SnapshotRegularAsync(string file, CancellationToken token)
    {
        var relative = Relative(file);
        ResolveFile(relative);
        if (!File.Exists(file))
            throw new WorkspaceException("File does not exist.");

        using var opened = RecoveryFileSystem.OpenSharedRead(file);
        var identity = RecoveryFileSystem.FileIdentity(opened);
        var length = opened.Length;
        if (length > MaxFileBytes)
            throw new WorkspaceException("File exceeds the 256 KiB limit.");
        var bytes = new byte[(int)length];
        await opened.ReadExactlyAsync(bytes, token);
        UnixFileMode? mode = OperatingSystem.IsLinux() ? File.GetUnixFileMode(opened.SafeFileHandle) : null;

        // Bind the bytes and mode to the same file that still occupies the reviewed path.
        ResolveFile(relative);
        using var current = RecoveryFileSystem.OpenSharedRead(file);
        if (RecoveryFileSystem.FileIdentity(current) != identity || current.Length != length ||
            (OperatingSystem.IsLinux() && File.GetUnixFileMode(current.SafeFileHandle) != mode))
        {
            throw new IOException("The project file changed during observation.");
        }
        var text = Decode(bytes, out var bom);
        return new([.. bytes], text, bom, mode, identity);
    }

    private static string Decode(byte[] bytes, out bool bom)
    {
        if (bytes.AsSpan().Contains((byte)0))
            throw new WorkspaceException("Only UTF-8 text files are supported.");
        bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        try
        {
            return Utf8.GetString(bytes.AsSpan(bom ? Encoding.UTF8.Preamble.Length : 0));
        }
        catch (DecoderFallbackException)
        {
            throw new WorkspaceException("The file is not valid UTF-8 text.");
        }
    }

    internal static byte[] Encode(string text, bool bom = false)
    {
        if (text.Contains('\0'))
            throw new WorkspaceException("Only UTF-8 text files are supported.");
        try
        {
            var bytes = Utf8.GetBytes(text);
            return bytes.Length + (bom ? Encoding.UTF8.Preamble.Length : 0) > MaxFileBytes
                ? throw new WorkspaceException("Content exceeds the 256 KiB UTF-8 byte limit.")
                : bom ? [.. Encoding.UTF8.Preamble, .. bytes] : bytes;
        }
        catch (EncoderFallbackException)
        {
            throw new WorkspaceException("Content is not valid UTF-8 text.");
        }
    }

    internal static List<TextLine> SplitLines(string text)
    {
        var lines = new List<TextLine>();
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0)
            {
                lines.Add(new(text[start..], ""));
                break;
            }
            var crlf = end > start && text[end - 1] == '\r';
            lines.Add(new(text[start..(crlf ? end - 1 : end)], crlf ? "\r\n" : "\n"));
            start = end + 1;
        }
        return lines;
    }
}
