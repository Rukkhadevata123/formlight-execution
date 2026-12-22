using System.Collections.Immutable;
using Formlight.Execution.Recovery;

namespace Formlight.Execution;

/// <summary>A catalog-scoped project identifier.</summary>
public readonly record struct ProjectId(string Value);
/// <summary>A workspace identifier within one project.</summary>
public readonly record struct WorkspaceId(string Value);
/// <summary>Named checkouts belonging to a single project.</summary>
public sealed record ProjectDefinition(ProjectId Id, ImmutableArray<WorkspaceDefinition> Workspaces);
/// <summary>An explicit workspace ID and absolute directory.</summary>
public sealed record WorkspaceDefinition(WorkspaceId Id, string Root);

internal sealed record WorkspaceLocation(string ProjectRoot, string RecoveryDirectory);

internal sealed record WorkspaceExecution(WorkspaceRevision Target, CallProgress Progress);

// Captured when the host grants write access. Recheck under the mutation lock after any wait.
internal sealed record WorkspaceRevision(RecoveryFileIdentity Identity, string? Head)
{
    internal async Task VerifyAsync(ProjectWorkspace workspace, CancellationToken token)
    {
        if (workspace.Identity != Identity)
            throw new WorkspaceConflictException("This record belongs to another workspace directory.");
        var current = await workspace.CaptureRevisionAsync(token);
        if (current.Head != Head)
            throw new WorkspaceConflictException("The Git worktree HEAD changed. Open a new session.");
    }
}

/// <summary>A project and workspace pair within a validated catalog.</summary>
public readonly record struct WorkspaceKey(string ProjectId, string WorkspaceId)
{
    /// <inheritdoc/>
    public override string ToString()
    {
        return $"{ProjectId}/{WorkspaceId}";
    }
}

/// <summary>Local details for one registered workspace at the last inspection.</summary>
public sealed record WorkspaceTarget(WorkspaceKey Key, string Root, string? Head, bool Available = true);

/// <summary>One validated snapshot shared by the host and local management operations.</summary>
public sealed class WorkspaceCatalog
{
    private readonly Dictionary<(ProjectId, WorkspaceId), ProjectWorkspace> _workspaces = [];

    private readonly ImmutableArray<string> _protectedFiles;

    /// <summary>Absolute local paths and Git references, in configuration order.</summary>
    public ImmutableArray<WorkspaceTarget> Targets { get; private set; }

    /// <summary>Absolute root of the recovery store.</summary>
    public string RecoveryDirectory { get; }

    private WorkspaceCatalog(string recoveryDirectory, ImmutableArray<string> protectedFiles)
    {
        RecoveryDirectory = recoveryDirectory;
        _protectedFiles = protectedFiles;
    }

    /// <summary>Rechecks the physical directory before returning a registered checkout to its host.</summary>
    public ProjectWorkspace GetWorkspace(WorkspaceKey key)
    {
        return Resolve(new(key.ProjectId), new(key.WorkspaceId));
    }

    /// <summary>Reserves an offline checkout for local maintenance. Dispose after the operation, including on failure.</summary>
    public IDisposable ReserveForMaintenance(WorkspaceKey key)
    {
        return WorkspaceWriter.Acquire(GetWorkspace(key), key);
    }

    internal (ProjectWorkspace Workspace, WorkspaceLocation Location) Resolve(WorkspaceKey key)
    {
        var workspace = GetWorkspace(key);
        return (workspace, new WorkspaceLocation(workspace.Root, RecoveryDirectory));
    }

    internal async Task<ImmutableArray<WorkspaceTarget>> ListAsync(CancellationToken token)
    {
        var entries = ImmutableArray.CreateBuilder<WorkspaceTarget>(Targets.Length);
        foreach (var target in Targets)
        {
            var workspace = _workspaces[(new(target.Key.ProjectId), new(target.Key.WorkspaceId))];
            try
            {
                var revision = await workspace.CaptureRevisionAsync(token);
                entries.Add(target with { Head = revision.Head });
            }
            catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
            {
                // One missing worktree must not hide other projects or expose the local path.
                entries.Add(target with { Head = null, Available = false });
            }
        }
        return entries.MoveToImmutable();
    }

    internal ProjectWorkspace Resolve(ProjectId project, WorkspaceId workspace)
    {
        if (!_workspaces.TryGetValue((project, workspace), out var target))
            throw new WorkspaceException("Unknown project or workspace.");

        // A worktree can be moved and its old path reused during the same run.
        target.VerifyIdentity();
        return target;
    }

    /// <summary>Validates absolute workspace paths and keeps host secrets and recovery storage outside every checkout.</summary>
    public static async Task<WorkspaceCatalog> CreateAsync(IEnumerable<ProjectDefinition> projects,
        string recoveryDirectory, CancellationToken token = default, IEnumerable<string>? protectedFiles = null)
    {
        token.ThrowIfCancellationRequested();
        recoveryDirectory = AbsolutePath(recoveryDirectory);
        ProjectWorkspace.RejectLinksInPath(recoveryDirectory);
        if (File.Exists(recoveryDirectory))
            throw new WorkspaceException("recoveryDirectory must name a directory.");

        var catalog = new WorkspaceCatalog(recoveryDirectory, protectedFiles is null ? [] : [.. protectedFiles.Select(AbsolutePath)]);
        var ids = new HashSet<ProjectId>();
        var targets = ImmutableArray.CreateBuilder<WorkspaceTarget>();
        var index = 0;
        foreach (var project in projects)
        {
            var field = $"projects[{index++}]";
            if (!ValidId(project.Id.Value) || !ids.Add(project.Id))
                throw new WorkspaceException($"{field}.id requires a unique lowercase project ID.");
            if (project.Workspaces.IsDefaultOrEmpty)
                throw new WorkspaceException($"{field}.workspaces requires at least one directory.");

            string? repository = null;
            for (var i = 0; i < project.Workspaces.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var definition = project.Workspaces[i];
                var key = (project.Id, definition.Id);
                var item = $"{field}.workspaces[{i}]";
                if (!ValidId(definition.Id.Value) || catalog._workspaces.ContainsKey(key))
                    throw new WorkspaceException($"{item}.id requires a unique lowercase ID within this project.");

                try
                {
                    var root = ProjectWorkspace.ValidateRoot(AbsolutePath(definition.Root));
                    catalog.CheckLocation(root);
                    var workspace = new ProjectWorkspace(root, catalog._protectedFiles);
                    if (catalog._workspaces.Values.Any(other => workspace.Identity == other.Identity))
                        throw new WorkspaceException("Workspace roots must be distinct and must not contain one another.");

                    if (Path.Exists(Path.Combine(root, ".git")))
                    {
                        ProjectWorkspace.RejectLinksInPath(Path.Combine(root, ".git"));
                        var common = await GitWorktree.CommonDirectoryAsync(root, token);
                        if (repository is not null && !ProjectWorkspace.SamePath(common, repository))
                            throw new WorkspaceException("Worktrees of a project must belong to the same repository.");
                        repository = common;
                    }
                    var revision = await workspace.CaptureRevisionAsync(token);
                    catalog._workspaces.Add(key, workspace);
                    targets.Add(new(new(project.Id.Value, definition.Id.Value), root, revision.Head));
                }
                catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    var reason = error is WorkspaceException ? error.Message : "Cannot inspect this workspace directory.";
                    throw new WorkspaceException($"{item}.root: {reason}");
                }
            }
        }
        if (ids.Count == 0)
            throw new WorkspaceException("projects requires at least one project.");
        catalog.Targets = targets.ToImmutable();
        return catalog;
    }

    /// <summary>Rejects new directories overlapping registered workspaces or the host's private files.</summary>
    public void CheckLocation(string root)
    {
        root = AbsolutePath(root);
        if (_protectedFiles.Any(path => ProjectWorkspace.ContainsPath(root, path)) || Overlaps(root, RecoveryDirectory))
        {
            throw new WorkspaceException("Keep settings, credentials and recovery storage outside all workspaces.");
        }
        if (_workspaces.Values.Any(other => Overlaps(root, other.Root)))
            throw new WorkspaceException("Workspace roots must be distinct and must not contain one another.");
    }

    /// <summary>Checks the syntax shared by project and workspace IDs.</summary>
    public static bool ValidId(string? id)
    {
        return id is { Length: > 0 and <= 64 } && id[0] is not ('-' or '_')
            && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');
    }

    private static string AbsolutePath(string path)
    {
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
            : throw new WorkspaceException("The workspace catalog requires fully qualified paths.");
    }

    private static bool Overlaps(string left, string right)
    {
        return ProjectWorkspace.ContainsPath(left, right) || ProjectWorkspace.ContainsPath(right, left);
    }
}
