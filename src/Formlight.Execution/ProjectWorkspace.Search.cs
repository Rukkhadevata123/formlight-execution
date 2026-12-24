using System.Text.RegularExpressions;
using Formlight.Execution.Recovery;

namespace Formlight.Execution;

public sealed partial class ProjectWorkspace
{
    private static readonly HashSet<string> BuildDirectories =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "bin", "obj", "node_modules", "build", "target", "out", "dist", "vendor", "third_party"
    ];

    internal DirectoryListing ListDirectory(DirectoryQuery query, CancellationToken token)
    {
        query.Validate();
        var scan = new CandidateScan(this, token);
        var (directories, files, truncated) = scan.Immediate(query.Directory, query.Limit, MaxOutputCharacters);
        token.ThrowIfCancellationRequested();
        VerifyIdentity();
        return new([.. directories], [.. files], scan.Skipped, scan.Limited, truncated);
    }

    internal FileMatches FindFiles(FileQuery query, CancellationToken token)
    {
        query.Validate();
        var scan = new CandidateScan(this, token);
        var paths = new List<string>();
        var remaining = MaxOutputCharacters;
        var truncated = false;
        foreach (var (path, _, _) in scan.Files(query.Directory, query.Glob, query.Name, query.MaxDepth))
        {
            if (paths.Count == query.Limit || path.Length > remaining)
            {
                truncated = true;
                break;
            }
            paths.Add(path);
            remaining -= path.Length;
        }
        token.ThrowIfCancellationRequested();
        VerifyIdentity();
        return new([.. paths], scan.Skipped, scan.Limited, truncated);
    }

    internal async Task<TextMatches> SearchTextAsync(TextQuery query, CancellationToken token)
    {
        query.Validate();
        var pattern = query.Regex ? SearchPattern.Compile(query.Query, query.CaseSensitive) : null;
        var scan = new CandidateScan(this, token);
        var matches = new List<TextMatch>();
        var remaining = MaxOutputCharacters;
        var files = 4096;
        var bytes = 32 * 1024 * 1024;
        var truncated = false;
        foreach (var (path, stream, size) in scan.Files(query.Directory, query.Glob))
        {
            if (size == 0)
            {
                scan.Skipped++;
                continue;
            }
            if (files-- == 0 || size > bytes)
            {
                scan.Limited = true;
                break;
            }
            bytes -= size;
            string text;
            try
            {
                // A growing file must not read beyond the size charged to this scan.
                var content = new byte[size];
                await stream.ReadExactlyAsync(content, token);
                if (stream.Length != size)
                    throw new IOException("The file changed during the scan.");
                text = Decode(content, out _);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
            {
                scan.Skipped++;
                continue;
            }

            foreach (var hit in MatchingLines(path, text, query, pattern, token))
            {
                if (matches.Count == query.Limit || path.Length + hit.Content.Length > remaining)
                {
                    truncated = true;
                    break;
                }
                matches.Add(hit);
                remaining -= path.Length + hit.Content.Length;
            }
            if (truncated)
                break;
        }
        token.ThrowIfCancellationRequested();
        VerifyIdentity();
        return new([.. matches], scan.Skipped, scan.Limited, truncated);
    }

    private static IEnumerable<TextMatch> MatchingLines(string path, string text, TextQuery query, Regex? pattern,
        CancellationToken token)
    {
        var line = 1;
        for (var start = 0; start < text.Length; line++)
        {
            token.ThrowIfCancellationRequested();
            var end = LineEnd(text, start);
            var column = FirstMatch(text.AsSpan(start, end - start).TrimEnd('\r'), query, pattern);
            if (column >= 0)
            {
                var from = start;
                var to = end;
                for (var i = 0; i < query.ContextLines; i++)
                {
                    if (from > 0)
                        from = text.AsSpan(0, from - 1).LastIndexOf('\n') + 1;
                    if (to < text.Length - 1)
                        to = LineEnd(text, to + 1);
                }

                // Keep the hit visible even when it occurs far into a minified file.
                const int width = 2048;
                var clipped = to - from > width;
                if (clipped)
                {
                    from = Math.Clamp(start + column - width / 2, from, to - width);
                    to = from + width;
                    if (char.IsLowSurrogate(text[from]))
                        from++;
                    if (char.IsHighSurrogate(text[to - 1]))
                        to--;
                }
                var first = from < start ? line - text.AsSpan(from, start - from).Count('\n') : line;
                yield return new(path, line, first, text[from..to].TrimEnd('\r')) { Clipped = clipped };
            }
            start = end + 1;
        }
    }

    private static int LineEnd(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length : end;
    }

    private static int FirstMatch(ReadOnlySpan<char> line, TextQuery query, Regex? pattern)
    {
        if (pattern is null)
            return line.IndexOf(query.Query, query.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        var matches = pattern.EnumerateMatches(line);
        return matches.MoveNext() ? matches.Current.Index : -1;
    }

    private sealed class CandidateScan(ProjectWorkspace workspace, CancellationToken token)
    {
        private int _remaining = 25_000;
        internal int Skipped { get; set; }
        internal bool Limited { get; set; }

        internal (List<string> Directories, List<string> Files, bool Truncated) Immediate(string directory, int limit, int maxCharacters)
        {
            var root = Path.TrimEndingDirectorySeparator(workspace.ResolveDirectory(directory));
            EnsureSearchableAncestors(root);

            var entries = Entries(new(root));
            var dirPaths = new List<string>();
            var fileCandidates = new List<string>();
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                if (Excluded(item))
                    continue;
                var path = workspace.Relative(item.FullName);
                if (path.Length > 1024)
                {
                    Skipped++;
                    continue;
                }
                if (item is DirectoryInfo)
                {
                    try
                    {
                        RejectLinksInPath(item.FullName);
                        dirPaths.Add(path);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
                    {
                        Skipped++;
                    }
                }
                else
                {
                    fileCandidates.Add(path);
                }
            }

            var directories = new List<string>();
            var files = new List<string>();
            var remaining = maxCharacters;
            var count = 0;
            var truncated = false;
            foreach (var path in dirPaths)
            {
                if (count == limit || path.Length > remaining)
                {
                    truncated = true;
                    break;
                }
                directories.Add(path);
                count++;
                remaining -= path.Length;
            }

            if (!truncated)
            {
                foreach (var path in fileCandidates)
                {
                    token.ThrowIfCancellationRequested();
                    FileStream? stream = null;
                    long size;
                    try
                    {
                        stream = RecoveryFileSystem.OpenSharedRead(workspace.ResolveFile(path));
                        size = stream.Length;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
                    {
                        stream?.Dispose();
                        Skipped++;
                        continue;
                    }
                    using (stream)
                    {
                        if (size > MaxFileBytes)
                        {
                            Skipped++;
                            continue;
                        }
                    }
                    if (count == limit || path.Length > remaining)
                    {
                        truncated = true;
                        break;
                    }
                    files.Add(path);
                    count++;
                    remaining -= path.Length;
                }
            }
            return (directories, files, truncated);
        }

        internal IEnumerable<(string Path, FileStream Stream, int Size)> Files(string directory, string? glob, string? name = null,
            int? maxDepth = null)
        {
            var pattern = SearchPattern.Glob(glob);
            var root = Path.TrimEndingDirectorySeparator(workspace.ResolveDirectory(directory));
            EnsureSearchableAncestors(root);

            var pending = new Queue<(DirectoryInfo Folder, int Depth)>();
            pending.Enqueue((new(root), 0));
            while (pending.TryDequeue(out var next))
            {
                foreach (var item in Entries(next.Folder))
                {
                    token.ThrowIfCancellationRequested();
                    if (Excluded(item))
                        continue;
                    var path = workspace.Relative(item.FullName);
                    if (path.Length > 1024)
                    {
                        Skipped++;
                        continue;
                    }
                    if (item is DirectoryInfo folder)
                    {
                        if (next.Depth != maxDepth)
                            pending.Enqueue((folder, next.Depth + 1));
                        continue;
                    }
                    if (name is not null && !path.Contains(name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (pattern is not null && !pattern.IsMatch(glob!.Contains('/')
                        ? Path.GetRelativePath(root, item.FullName).Replace(Path.DirectorySeparatorChar, '/') : item.Name))
                    {
                        continue;
                    }
                    // Check regular-file and link metadata on the same handle that supplies any text.
                    FileStream? stream = null;
                    long size;
                    try
                    {
                        stream = RecoveryFileSystem.OpenSharedRead(workspace.ResolveFile(path));
                        size = stream.Length;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
                    {
                        stream?.Dispose();
                        Skipped++;
                        continue;
                    }
                    using (stream)
                    {
                        if (size <= MaxFileBytes)
                            yield return (path, stream, (int)size);
                        else
                            Skipped++;
                    }
                }
                if (Limited)
                    yield break;
            }
        }

        private void EnsureSearchableAncestors(string root)
        {
            for (var part = new DirectoryInfo(root); !SamePath(part.FullName, workspace.Root); part = part.Parent!)
            {
                if (Excluded(part))
                    throw new WorkspaceException("This directory is excluded from workspace search.");
            }
        }

        private bool Excluded(FileSystemInfo item)
        {
            return (item.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0
                || item.Name.StartsWith('.') || item.Name.AsSpan().ContainsAny('\\', ':') || item.Name.Any(char.IsControl)
                || PrivateNames.Contains(item.Name) || PrivateExtensions.Contains(item.Extension)
                || item is DirectoryInfo && BuildDirectories.Contains(item.Name)
                || workspace._protectedFiles.Any(file => SamePath(file, item.FullName));
        }

        private List<FileSystemInfo> Entries(DirectoryInfo directory)
        {
            token.ThrowIfCancellationRequested();
            var entries = new List<FileSystemInfo>();
            try
            {
                RejectLinksInPath(directory.FullName);
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (_remaining-- == 0)
                    {
                        Limited = true;
                        break;
                    }
                    entries.Add(entry);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
            {
                Skipped++;
            }
            entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return entries;
        }
    }
}
