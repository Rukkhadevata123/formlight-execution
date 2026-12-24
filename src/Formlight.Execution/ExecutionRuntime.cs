using System.Collections.Immutable;
using Formlight.Execution.Recovery;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;

namespace Formlight.Execution;

/// <summary>Operations granted by the host when opening a session.</summary>
[Flags]
public enum SessionAccess
{
    /// <summary>Only file reads are permitted.</summary>
    ReadOnly = 0,
    /// <summary>Run commands with the privileges of the host account.</summary>
    Bash = 1,
    /// <summary>Preview or commit file changes.</summary>
    Patch = 2
}

/// <summary>Owns a catalog run, admission, work sessions and write access until drained.</summary>
public sealed class ExecutionRuntime : IAsyncDisposable
{
    private readonly WorkspaceCatalog _catalog;
    private readonly WorkspaceSessions _sessions;
    private sealed record Services(BashRunner Bash, PatchService Patches, LocalRecoverySession Recovery);
    private readonly Dictionary<ProjectWorkspace, Services> _services;
    private readonly List<WorkspaceWriter> _writers = [];
    private readonly bool _readOnly;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lazy<Task> _shutdown;

    /// <summary>Unique identifier for this run.</summary>
    public Guid RunId { get; }
    /// <summary>Command progress and the last completion.</summary>
    public BashActivity Activity { get; } = new();
    internal event Action<CallKey, CallOutcome>? Completed;

    /// <summary>Starts a run. Writable runs reserve every directory in the catalog until shutdown.</summary>
    public ExecutionRuntime(WorkspaceCatalog catalog, string bashPath, int capacity, TimeSpan idleTimeout,
        bool readOnly = false, Guid? runId = null)
        : this(catalog, bashPath, capacity, idleTimeout, null, null, readOnly, runId)
    {
    }

    internal ExecutionRuntime(WorkspaceCatalog catalog, string bashPath, int capacity, TimeSpan idleTimeout,
        Func<PatchCommitStage, int, Task>? patchCheckpoint,
        Func<RecoveryManifestReplacementStage, string, Task>? replacementCheckpoint = null, bool readOnly = false,
        Guid? runId = null)
    {
        RunId = runId ?? Guid.CreateVersion7();
        _catalog = catalog;
        _sessions = new WorkspaceSessions(catalog, capacity, idleTimeout);
        _shutdown = new Lazy<Task>(StopAsync);
        _services = [];
        _readOnly = readOnly;
        if (readOnly)
            return;

        try
        {
            foreach (var target in catalog.Targets)
            {
                var (workspace, location) = catalog.Resolve(target.Key);
                var writer = WorkspaceWriter.Acquire(workspace, target.Key);
                _writers.Add(writer);
                var store = new RecoveryStore(RunId, location, replacementCheckpoint: replacementCheckpoint);
                var patches = new PatchService(workspace, store, _stopping.Token, patchCheckpoint) { Writer = writer };
                var recovery = new LocalRecoverySession(workspace, patches, store, _stopping.Token);
                var bash = new BashRunner(workspace, bashPath, Activity, _stopping.Token, writer);
                _services.Add(workspace, new Services(bash, patches, recovery));
            }
        }
        catch
        {
            ReleaseWriters();
            throw;
        }
    }

    private void RequireWriter()
    {
        if (_readOnly)
            throw new WorkspaceException("This execution runtime is read-only.");
    }

    /// <summary>Refreshes checkout availability and Git references.</summary>
    public Task<ImmutableArray<WorkspaceTarget>> ListAsync(CancellationToken token)
    {
        return _catalog.ListAsync(token);
    }

    /// <summary>Reports sessions without exposing reusable handles.</summary>
    public ImmutableArray<SessionSnapshot> InspectSessions()
    {
        return _sessions.Inspect();
    }

    /// <summary>Checks caller ownership and drains a session by ID.</summary>
    public Task<SessionDisplay> CloseAsync(SessionId id, SessionCaller caller)
    {
        return _sessions.CloseAsync(id, caller);
    }

    // Only the local host receives a recovery coordinator. Sessions cannot approve an inverse patch.
    /// <summary>Returns the trusted local host's recovery coordinator for a checkout.</summary>
    public LocalRecoverySession Recovery(ProjectId project, WorkspaceId workspace)
    {
        ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
        RequireWriter();
        return _services[_catalog.Resolve(project, workspace)].Recovery;
    }

    /// <summary>Binds a new session to the caller, checkout and current revision.</summary>
    public async Task<ExecutionSession> OpenAsync(ProjectId project, WorkspaceId workspace, SessionCaller caller,
        SessionAccess access, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        caller.Validate();
        if (access != SessionAccess.ReadOnly)
            RequireWriter();
        var grant = access == SessionAccess.ReadOnly ? null
            : new SessionGrant(access, await _catalog.Resolve(project, workspace).CaptureRevisionAsync(token));
        token.ThrowIfCancellationRequested();
        var (handle, display) = _sessions.Open(project, workspace, caller, grant);
        return new ExecutionSession(this, handle, caller) { Display = display };
    }

    /// <summary>Attaches a caller to a supplied handle. Each operation validates the full binding at admission.</summary>
    public ExecutionSession Bind(SessionHandle handle, SessionCaller caller)
    {
        return new ExecutionSession(this, handle, caller);
    }

    /// <summary>A session restricted to a caller and one checkout. The host controls the run.</summary>
    public sealed class ExecutionSession
    {
        private readonly ExecutionRuntime _runtime;
        private readonly SessionCaller _caller;

        internal ExecutionSession(ExecutionRuntime runtime, SessionHandle handle, SessionCaller caller)
        {
            _runtime = runtime;
            _caller = caller;
            Handle = handle;
        }

        /// <summary>Host-only binding. Do not log the session identifier.</summary>
        public SessionHandle Handle { get; }
        /// <summary>Safe display identity for a newly opened session.</summary>
        public SessionDisplay? Display { get; internal init; }

        /// <summary>Reads bounded UTF-8 text using inclusive, one-based line numbers.</summary>
        public ExecutionCall<SessionReadResult> ReadFile(string path, int startLine = 1, int? endLine = null,
            CancellationToken token = default)
        {
            return _runtime.Start(Handle.Id, "read_file", progress =>
                _runtime._sessions.ReadFileAsync(Handle, _caller, path, startLine, endLine, token, progress));
        }

        /// <summary>Lists immediate non-excluded subdirectories and files in a workspace directory.</summary>
        public ExecutionCall<DirectoryListing> ListDirectory(DirectoryQuery query, CancellationToken token = default)
        {
            return Search("list_directory", (workspace, cancellation) =>
                Task.Run(() => workspace.ListDirectory(query, cancellation), cancellation), token);
        }

        /// <summary>Finds bounded file candidates in the current workspace without opening their contents.</summary>
        public ExecutionCall<FileMatches> FindFiles(FileQuery query, CancellationToken token = default)
        {
            return Search("find_files", (workspace, cancellation) =>
                Task.Run(() => workspace.FindFiles(query, cancellation), cancellation), token);
        }

        /// <summary>Searches bounded UTF-8 files in the current workspace.</summary>
        public ExecutionCall<TextMatches> SearchText(TextQuery query, CancellationToken token = default)
        {
            return Search("search_text", (workspace, cancellation) =>
                Task.Run(() => workspace.SearchTextAsync(query, cancellation), cancellation), token);
        }

        private ExecutionCall<T> Search<T>(string tool, Func<ProjectWorkspace, CancellationToken, Task<T>> search,
            CancellationToken token)
        {
            return _runtime.Start(Handle.Id, tool, progress => _runtime._sessions.RunAsync(Handle, _caller,
                (workspace, cancellation) =>
                {
                    progress.Phase = CallPhase.Running;
                    return search(workspace, cancellation);
                }, token, progress));
        }

        /// <summary>Refreshes the project skill index for this session.</summary>
        public ExecutionCall<SkillIndex> ListSkills(CancellationToken token = default)
        {
            return _runtime.Start(Handle.Id, "list_skills", progress =>
                _runtime._sessions.ReadSkillsAsync(Handle, _caller, progress,
                    (skills, cancellation) => skills.ListAsync(cancellation), token));
        }

        /// <summary>Reads a listed skill or one of its text documents after opening SKILL.md.</summary>
        public ExecutionCall<SkillFile> ReadSkill(string name, string file = "SKILL.md", CancellationToken token = default)
        {
            return _runtime.Start(Handle.Id, "read_skill", progress =>
                _runtime._sessions.ReadSkillsAsync(Handle, _caller, progress,
                    (skills, cancellation) => skills.ReadAsync(name, file, cancellation), token));
        }

        /// <summary>Queues a command. Its timeout starts after admission to the checkout.</summary>
        public ExecutionCall<BashResult> Bash(string command, string workdir = ".", int timeoutSeconds = 30,
            CancellationToken token = default, BashCapture? capture = null)
        {
            return _runtime.Start(Handle.Id, "bash", progress =>
                _runtime._sessions.RunMutationAsync(Handle, _caller, SessionAccess.Bash, progress,
                    (workspace, execution, cancellation) => _runtime._services[workspace].Bash.RunAsync(command, workdir,
                        timeoutSeconds, cancellation, execution, capture), token));
        }

        /// <summary>Preview or apply a batch. Pass the preview revision to reject a changed plan before writing.</summary>
        public ExecutionCall<PatchApplyResult> ApplyPatch(string patch, bool dryRun, CancellationToken token = default,
            string? expectedRevision = null)
        {
            return _runtime.Start(Handle.Id, dryRun ? "apply_patch (dry run)" : "apply_patch", progress =>
                _runtime._sessions.RunMutationAsync(Handle, _caller, SessionAccess.Patch, progress,
                    (workspace, execution, cancellation) => _runtime._services[workspace].Patches.ApplyAsync(patch,
                        dryRun, cancellation, execution, expectedRevision), token));
        }

        /// <summary>Closes only this session after draining its operations.</summary>
        public Task CloseAsync()
        {
            return _runtime.CloseAsync(Handle.Id, _caller);
        }
    }

    /// <summary>Requests cancellation of an active call from this run.</summary>
    public Task<bool> CancelAsync(CallKey key)
    {
        return _sessions.CancelAsync(key);
    }

    /// <summary>Stops admission, drains operations and local recovery, then releases the writer reservations.</summary>
    public ValueTask DisposeAsync()
    {
        return new ValueTask(_shutdown.Value);
    }

    private async Task StopAsync()
    {
        try
        {
            await Task.WhenAll(_sessions.DisposeAsync().AsTask(), _stopping.CancelAsync());
        }
        finally
        {
            // A local restore can be finishing installation after all work sessions have drained.
            foreach (var workspace in _services.Keys)
            {
                using var lease = await workspace.Mutations.EnterAsync();
            }
            ReleaseWriters();
        }
    }

    private void ReleaseWriters()
    {
        foreach (var writer in _writers)
            writer.Dispose();
        _stopping.Dispose();
    }

    private ExecutionCall<T> Start<T>(SessionId id, string tool, Func<CallProgress, Task<T>> execute)
    {
        var progress = new CallProgress(new CallKey(RunId, Guid.NewGuid()), tool);
        return new ExecutionCall<T>(progress, ExecuteAsync(id, progress, execute));
    }

    private async Task<ExecutionResult<T>> ExecuteAsync<T>(SessionId id, CallProgress progress, Func<CallProgress, Task<T>> execute)
    {
        ExecutionResult<T> result;
        try
        {
            result = await ExecutionResults.RunAsync(progress, execute);
        }
        finally
        {
            progress.Phase = CallPhase.Finished;
        }
        try
        {
            _sessions.Complete(id, progress, result.Outcome, (result.Value as BashResult)?.ExitCode);
            Completed?.Invoke(progress.Key, result.Outcome);
        }
        catch (Exception)
        {
            // A diagnostic subscriber must never turn a committed patch into an apparent failure.
        }
        return result;
    }
}
