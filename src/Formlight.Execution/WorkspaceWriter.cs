using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Formlight.Execution.Recovery;

namespace Formlight.Execution;

/// <summary>Another process already owns the selected directory.</summary>
public sealed class WorkspaceBusyException(WorkspaceKey? key)
    : WorkspaceException($"Another writer owns workspace {key?.ToString() ?? "directory"}. Check the running host and any remaining child processes.")
{
    /// <summary>The registered workspace when acquiring a whole catalog.</summary>
    public WorkspaceKey? Key { get; } = key;
}

// One non-thread-affine OS handle per directory, held across awaits for the lifetime of a writer.
internal sealed class WorkspaceWriter : IDisposable
{
    private readonly ProjectWorkspace _workspace;
    private readonly IDisposable _handle;
    private bool _disposed;

    private WorkspaceWriter(ProjectWorkspace workspace, IDisposable handle)
    {
        _workspace = workspace;
        _handle = handle;
    }

    internal static WorkspaceWriter Acquire(ProjectWorkspace workspace, WorkspaceKey? key = null)
    {
        workspace.VerifyIdentity();
        var identity = workspace.Identity;
        IDisposable handle;
        if (OperatingSystem.IsWindows())
        {
            // This name coordinates both hosts with existing MiniMcp v2.0.1 processes.
            var name = $"MiniMcp.Workspace.{identity.Device:X16}.{identity.File:X16}";
            var options = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false };
            var marker = new EventWaitHandle(false, EventResetMode.ManualReset, name, options, out var created);
            if (!created)
            {
                marker.Dispose();
                throw new WorkspaceBusyException(key);
            }
            handle = marker;
        }
        else
        {
            handle = OperatingSystem.IsLinux() ? RecoveryFileSystem.LockWorkspaceDirectory(workspace.Root, identity, key)
                : throw new PlatformNotSupportedException();
        }

        try
        {
            workspace.VerifyIdentity();
            return new WorkspaceWriter(workspace, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal void Validate(ProjectWorkspace workspace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(_workspace, workspace))
            throw new InvalidOperationException("The write lease belongs to another workspace.");
    }

    internal void ConfigureShell(ProcessStartInfo start)
    {
        // Windows uses the runner's kill-on-close job. On Linux a surviving descendant retaining
        // this descriptor keeps the directory locked until its last copy closes.
        start.InheritedHandles = _handle is SafeFileHandle directory ? [directory] : [];
        if (OperatingSystem.IsLinux())
            start.KillOnParentExit = true;
    }

    public void Dispose()
    {
        _disposed = true;
        _handle.Dispose();
    }
}
