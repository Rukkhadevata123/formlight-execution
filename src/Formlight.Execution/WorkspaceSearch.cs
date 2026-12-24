using System.Text.RegularExpressions;

namespace Formlight.Execution;

/// <summary>Find paths below Directory. Name matches a path substring, Glob matches a file name or a path
/// relative to Directory. Depth zero includes only direct children.</summary>
public sealed record FileQuery(string Directory = ".", string? Name = null, string? Glob = null,
    int? MaxDepth = null, int Limit = 100)
{
    /// <summary>Checks query syntax and numeric bounds without accessing the workspace.</summary>
    public void Validate()
    {
        SearchPattern.Validate(Directory, Glob, Limit);
        if (Name is not null && (Name.Length is 0 or > 1024 || Name.Any(char.IsControl)))
            throw new WorkspaceException("Use a name substring of 1..1024 characters.");
        if (MaxDepth is < 0 or > 64)
            throw new WorkspaceException("Use max_depth between 0 and 64 or omit it.");
    }
}

/// <summary>Search UTF-8 files one line at a time, optionally using a non-backtracking regular expression.</summary>
public sealed record TextQuery(string Query, string Directory = ".", string? Glob = null, bool Regex = false,
    bool CaseSensitive = true, int ContextLines = 0, int Limit = 50)
{
    /// <summary>Checks query bounds without compiling expressions or accessing the workspace.</summary>
    public void Validate()
    {
        SearchPattern.Validate(Directory, Glob, Limit);
        if (Query is null or { Length: 0 or > 512 } || Query.AsSpan().ContainsAny('\0', '\r', '\n'))
            throw new WorkspaceException("Use a single-line query of 1..512 characters.");
        if (ContextLines is < 0 or > 5)
            throw new WorkspaceException("Use context_lines between 0 and 5.");
    }
}

/// <summary>List immediate non-excluded subdirectories and files under Directory.</summary>
public sealed record DirectoryQuery(string Directory = ".", int Limit = 200)
{
    /// <summary>Checks query syntax and numeric bounds without accessing the workspace.</summary>
    public void Validate()
    {
        SearchPattern.Validate(Directory, null, Limit);
    }
}

/// <summary>Immediate workspace-relative directories and files. Directories are prioritized before files
/// within the output budget. Skipped counts unavailable entries, ScanLimited reports an unfinished scan
/// and Truncated indicates an output limit.</summary>
public sealed record DirectoryListing(string[] Directories, string[] Files, int Skipped, bool ScanLimited, bool Truncated);

/// <summary>Workspace-relative candidates. Skipped counts unavailable entries, ScanLimited reports an unfinished
/// scan and Truncated indicates an output limit.</summary>
public sealed record FileMatches(string[] Paths, int Skipped, bool ScanLimited, bool Truncated);

/// <summary>One hit per matching line. Line and the first line of Content are one-based.</summary>
public sealed record TextMatch(string Path, int Line, int StartLine, string Content)
{
    /// <summary>True when a long line or its context could only be returned in part.</summary>
    public bool Clipped { get; init; }
}

/// <summary>Workspace hits. Skipped counts unavailable entries, ScanLimited reports an unfinished scan
/// and Truncated indicates an output limit.</summary>
public sealed record TextMatches(TextMatch[] Matches, int Skipped, bool ScanLimited, bool Truncated);

internal static class SearchPattern
{
    internal static void Validate(string directory, string? glob, int limit)
    {
        if (string.IsNullOrWhiteSpace(directory) || directory.Length > 1024 || directory.StartsWith('/')
            || directory.AsSpan().ContainsAny('\\', ':') || directory.Any(char.IsControl) || directory.Split('/').Contains(".."))
        {
            throw new WorkspaceException("Use a workspace-relative directory up to 1024 characters with / separators.");
        }
        if (glob is not null && (glob.Length is 0 or > 512 || glob.StartsWith('/') || glob.AsSpan().ContainsAny('\\', ':')
            || glob.Any(char.IsControl) || glob.Split('/').Any(part => part is "" or "." or "..")))
        {
            throw new WorkspaceException("Use a relative glob of 1..512 characters with / separators.");
        }
        if (limit is < 1 or > 200)
            throw new WorkspaceException("Use a result limit between 1 and 200.");
    }

    internal static Regex? Glob(string? glob)
    {
        if (glob is null)
            return null;
        var expression = Regex.Escape(glob).Replace(@"\*\*/", "(?:[^/]+/)*").Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return Compile(@"\A" + expression + @"\z", false);
    }

    internal static Regex Compile(string pattern, bool caseSensitive)
    {
        var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
        try
        {
            return new Regex(pattern, caseSensitive ? options : options | RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(100));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new WorkspaceException("Invalid or too complex pattern. Use a glob or a non-backtracking .NET regex.");
        }
    }
}
