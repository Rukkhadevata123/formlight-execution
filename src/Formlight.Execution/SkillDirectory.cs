using Formlight.Execution.Recovery;

namespace Formlight.Execution;

/// <summary>Skill metadata extracted from SKILL.md, without the body or local path.</summary>
public sealed record SkillInfo(string Name, string Description);

/// <summary>Discoverable skills, skipped entries and the directory count limit signal.</summary>
public sealed record SkillIndex(SkillInfo[] Skills, int Invalid, bool TooMany);

/// <summary>A document relative to the named skill in the active index.</summary>
public sealed record SkillFile(string Name, string Description, string File, string Content);

/// <summary>One indexed skill source. Bind it to one session or turn.</summary>
public interface ISkillDirectory
{
    /// <summary>Refreshes the index and resets document access.</summary>
    Task<SkillIndex> ListAsync(CancellationToken token);

    /// <summary>Reads an indexed SKILL.md or a document from a previously opened skill.</summary>
    Task<SkillFile> ReadAsync(string name, string file, CancellationToken token);
}

/// <summary>Provides bounded text reads for a trusted host's skill directory or a registered workspace.</summary>
public sealed class SkillDirectory(string root, IReadOnlyList<string> protectedPaths) : ISkillDirectory
{
    private const string MainFile = "SKILL.md";
    private const int HeaderBytes = 4096;
    /// <summary>Maximum number of immediate subdirectories inspected at one source.</summary>
    public const int MaxSkills = 128;
    /// <summary>Maximum decoded description length in UTF-16 code units.</summary>
    public const int MaxDescriptionChars = 1024;
    /// <summary>Maximum UTF-8 size of each document, including any BOM.</summary>
    public const int MaxDocumentBytes = 64 * 1024;
    private readonly Lock _gate = new();
    // Null means no completed listing. An empty listing is still an authoritative index.
    private Dictionary<string, Selection>? _index;
    private ProjectWorkspace? Workspace { get; init; }

    private sealed class Selection(string description)
    {
        internal string Description { get; } = description;
        internal bool Opened { get; set; }
    }

    /// <summary>Fixes the project source to .agents/skills under a validated checkout.</summary>
    public static SkillDirectory ForWorkspace(ProjectWorkspace workspace, IReadOnlyList<string> protectedPaths)
    {
        return new SkillDirectory(Path.Combine(workspace.Root, ".agents", "skills"), protectedPaths)
        {
            Workspace = workspace
        };
    }

    /// <summary>Reads a trusted host's AGENTS.md with a 32 KiB limit.</summary>
    public static Task<string> ReadInstructionsAsync(string path, IReadOnlyList<string> protectedPaths, CancellationToken token)
    {
        return ReadTextAsync(path, protectedPaths, 32 * 1024, token);
    }

    /// <inheritdoc/>
    public async Task<SkillIndex> ListAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
            _index = null;
        Workspace?.VerifyIdentity();
        ProjectWorkspace.RejectLinksInPath(root);
        var folders = Directory.Exists(root)
            ? new DirectoryInfo(root).EnumerateDirectories().Take(MaxSkills + 1).ToArray() : [];
        var tooMany = folders.Length > MaxSkills;
        if (tooMany)
            folders = [];

        var skills = new List<SkillInfo>();
        foreach (var folder in folders.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!ValidName(folder.Name))
                continue;
            try
            {
                var header = await ReadHeaderAsync(folder.Name, token);
                if (SkillHeader.Description(folder.Name, header) is { } description)
                    skills.Add(new(folder.Name, description));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or WorkspaceException or ArgumentException)
            {
                // Skip a malformed or unavailable entry without disclosing its path.
            }
        }
        Workspace?.VerifyIdentity();
        token.ThrowIfCancellationRequested();
        lock (_gate)
            _index = skills.ToDictionary(skill => skill.Name, skill => new Selection(skill.Description), StringComparer.Ordinal);
        return new([.. skills], folders.Length - skills.Count, tooMany);
    }

    /// <inheritdoc/>
    public async Task<SkillFile> ReadAsync(string name, string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ValidName(name) || !ValidDocument(file))
            throw new WorkspaceException("Use a listed skill name and a relative .md or .txt file.");

        Selection selected;
        lock (_gate)
        {
            if (_index is null)
                throw new WorkspaceException("List skills before reading a skill by name.");
            selected = _index.GetValueOrDefault(name) ?? throw new WorkspaceException("The skill name is not in the current index.");
            if (file != MainFile && !selected.Opened)
                throw new WorkspaceException("Read this skill's SKILL.md before accessing its documents.");
        }

        Workspace?.VerifyIdentity();
        var path = ProjectWorkspace.ResolvePath(root, $"{name}/{file}");
        var content = await ReadTextAsync(path, protectedPaths, MaxDocumentBytes, token);
        var header = file == MainFile ? content : await ReadHeaderAsync(name, token);
        Workspace?.VerifyIdentity();
        token.ThrowIfCancellationRequested();
        if (SkillHeader.Description(name, header) != selected.Description)
            throw new WorkspaceConflictException("Skill metadata changed. Refresh the index.");
        lock (_gate)
        {
            if (_index?.GetValueOrDefault(name) != selected)
                throw new WorkspaceConflictException("The skill index was refreshed. Read the skill again.");
            selected.Opened = true;
        }
        return new(name, selected.Description, file, content);
    }

    private Task<string> ReadHeaderAsync(string name, CancellationToken token)
    {
        var path = ProjectWorkspace.ResolvePath(root, $"{name}/{MainFile}");
        return ReadTextAsync(path, protectedPaths, HeaderBytes, token, header: true);
    }

    /// <summary>Checks the canonical lowercase directory name used in the skill header.</summary>
    public static bool ValidName(string? name)
    {
        return name is { Length: > 0 and <= 64 } && name[0] != '-' && name[^1] != '-' &&
            !name.Contains("--", StringComparison.Ordinal) &&
            name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
    }

    /// <summary>Checks relative text document syntax before any file access.</summary>
    public static bool ValidDocument(string? file)
    {
        return file is { Length: > 0 and <= 512 } && Path.GetExtension(file) is ".md" or ".txt" &&
            file.Split('/').All(p => p.Length is > 0 and <= 128 && p[0] != '.' && p[^1] is not ('.' or ' ') &&
                p.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' or '.'));
    }

    private static async Task<string> ReadTextAsync(string path, IReadOnlyList<string> protectedPaths, int limit,
        CancellationToken token, bool header = false)
    {
        token.ThrowIfCancellationRequested();
        if (protectedPaths.Any(item => ProjectWorkspace.ContainsPath(item, path)))
            throw new WorkspaceException("The requested document is private.");
        ProjectWorkspace.RejectLinksInPath(path);
        await using var stream = ReadOnlyFile.OpenRead(path);
        var identity = RecoveryFileSystem.FileIdentity(stream);
        var buffer = new byte[limit + 1];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        ProjectWorkspace.RejectLinksInPath(path);
        using var current = RecoveryFileSystem.OpenSharedRead(path);
        if (RecoveryFileSystem.FileIdentity(current) != identity)
            throw new IOException("The document changed during the read.");
        if (header)
            count = SkillHeader.Length(buffer.AsSpan(0, count));
        return count > limit || buffer.AsSpan(0, count).Contains((byte)0)
            ? throw new IOException("Invalid or oversized document.")
            : ProjectWorkspace.Utf8.GetString(buffer, 0, count).TrimStart('\uFEFF');
    }
}
