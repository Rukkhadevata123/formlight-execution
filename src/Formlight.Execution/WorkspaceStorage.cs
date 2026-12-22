using Formlight.Execution.Recovery;

namespace Formlight.Execution;

/// <summary>Filesystem primitives shared by the engine and local worktree management.</summary>
public static class WorkspaceStorage
{
    /// <summary>Identifies a directory by its volume and file ID.</summary>
    public static RecoveryFileIdentity DirectoryIdentity(string path)
    {
        return RecoveryFileSystem.DirectoryIdentity(path);
    }

    /// <summary>Attempts to reserve a new directory exclusively.</summary>
    public static bool CreateDirectory(string path)
    {
        return RecoveryFileSystem.CreateDirectory(path);
    }

    /// <summary>Creates a new private marker or receipt without overwriting an existing file.</summary>
    public static FileStream CreateFile(string path)
    {
        return RecoveryFileSystem.OpenFile(path, FileMode.CreateNew);
    }
}
