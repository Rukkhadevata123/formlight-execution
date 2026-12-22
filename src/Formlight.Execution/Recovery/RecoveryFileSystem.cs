using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Formlight.Execution.Recovery;

/// <summary>Physical identity of a file or directory on its volume.</summary>
public readonly record struct RecoveryFileIdentity(ulong Device, ulong File);

// Native directory creation is exclusive. Handle metadata rejects links/special files before file I/O.
// Linux statx uses its fixed UAPI layout, not architecture-dependent libc struct stat offsets:
// https://github.com/torvalds/linux/blob/master/include/uapi/linux/stat.h
internal static partial class RecoveryFileSystem
{
    public static bool CreateDirectory(string path, uint unixMode = 0x1c0)
    {
        CheckPlatform();
        var created = OperatingSystem.IsWindows() ? CreateDirectoryWindows(WindowsPath(path), IntPtr.Zero) :
            MakeDirectory(path, unixMode) == 0;
        if (created)
            return true;
        var error = Marshal.GetLastPInvokeError();
        return error == (OperatingSystem.IsWindows() ? 183 : 17) ? false : throw Failure("Create recovery directory", error);
    }

    public static FileStream OpenFile(string path, FileMode mode)
    {
        return OpenFile(path, mode, FileAccess.ReadWrite);
    }

    public static FileStream OpenRead(string path)
    {
        return OpenFile(path, FileMode.Open, FileAccess.Read);
    }

    public static FileStream OpenSharedRead(string path)
    {
        return OpenFile(path, FileMode.Open, FileAccess.Read, windowsShare: 1); // FILE_SHARE_READ only
    }

    private static FileStream OpenFile(string path, FileMode mode, FileAccess access, uint windowsShare = 0)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
        {
            var disposition = mode switch
            {
                FileMode.CreateNew => 1u,
                FileMode.Open => 3u,
                FileMode.OpenOrCreate => 4u,
                _ => throw new ArgumentException("Unsupported recovery file mode.")
            };
            var desiredAccess = access == FileAccess.Read ? 0x80000000u : 0xc0000000u;
            handle = CreateFileWindows(WindowsPath(path), desiredAccess, windowsShare, IntPtr.Zero, disposition,
                0x00200000, IntPtr.Zero); // FILE_FLAG_OPEN_REPARSE_POINT
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw Failure("Open recovery file", error);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var flags = mode switch
            {
                FileMode.CreateNew => 0x40 | 0x80,
                FileMode.Open => 0,
                FileMode.OpenOrCreate => 0x40,
                _ => throw new ArgumentException("Unsupported recovery file mode.")
            };
            handle = LinuxFile.Open(path, flags | (access == FileAccess.Read ? 0 : 2), 0x180); // RDONLY/RDWR, NONBLOCK, NOFOLLOW, CLOEXEC; 0600
        }
        else
        {
            throw new PlatformNotSupportedException();
        }

        try
        {
            _ = Identity(handle, directory: false);
            return new FileStream(handle, access, 4096, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public static RecoveryFileIdentity FileIdentity(FileStream stream)
    {
        return Identity(stream.SafeFileHandle, directory: false);
    }

    public static RecoveryFileIdentity DirectoryIdentity(string path)
    {
        using var handle = OpenDirectory(path);
        return Identity(handle, directory: true);
    }

    internal static SafeFileHandle LockWorkspaceDirectory(string path, RecoveryFileIdentity expected, WorkspaceKey? key)
    {
        var handle = LinuxFile.Open(path, directory: true);
        try
        {
            if (Identity(handle, directory: true) != expected)
                throw new WorkspaceConflictException("The workspace directory changed during acquisition.");
            if (Flock(handle, 2 | 4) != 0) // LOCK_EX | LOCK_NB
            {
                const int wouldBlock = 11; // EWOULDBLOCK on Linux x64 and arm64
                var error = Marshal.GetLastPInvokeError();
                throw error == wouldBlock ? new WorkspaceBusyException(key) : Failure("Lock workspace directory", error);
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public static void Lock(FileStream stream)
    {
        // Windows OpenFile already denies sharing; Linux locks coordinate cooperating writers.
        if (OperatingSystem.IsLinux() && Flock(stream.SafeFileHandle, 2 | 4) != 0)
            throw Failure("Lock recovery storage", Marshal.GetLastPInvokeError());
    }

    public static void FlushDirectory(string path)
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var handle = OpenDirectory(path);
        if (Fsync(handle) != 0)
            throw Failure("Flush recovery directory", Marshal.GetLastPInvokeError());
    }

    // Callers verify two regular files in the same directory/device before this rename.
    // No cross-volume copy/delete fallback. Errors after the call begins are treated as uncertain.
    public static void ReplaceFile(string source, string destination)
    {
        CheckPlatform();
        var replaced = OperatingSystem.IsWindows()
            ? MoveFileWindows(WindowsPath(source), WindowsPath(destination), 1 | 8) // REPLACE_EXISTING | WRITE_THROUGH
            : Rename(source, destination) == 0;
        if (!replaced)
            throw Failure("Replace recovery manifest", Marshal.GetLastPInvokeError());
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = CreateFileWindows(WindowsPath(path), 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
            if (!handle.IsInvalid)
                return handle;
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Failure("Open recovery directory", error);
        }
        return OperatingSystem.IsLinux() ? LinuxFile.Open(path, directory: true) : throw new PlatformNotSupportedException();
    }

    private static RecoveryFileIdentity Identity(SafeFileHandle handle, bool directory)
    {
        if (OperatingSystem.IsWindows())
        {
            if (GetFileType(handle) != 1 || !GetFileInformation(handle, out var info))
                throw new IOException("Recovery storage requires identifiable disk entries.");
            var attributes = (FileAttributes)info.Attributes;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                isDirectory != directory || (!directory && info.Links != 1))
            {
                throw new IOException("Recovery storage rejects links, hard-linked files and non-regular entries.");
            }

            var index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            return index == 0 ? throw new IOException("Recovery storage requires stable nonzero file identities.") : new(info.Volume, index);
        }
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();
        const uint requested = 0x105; // STATX_TYPE | STATX_NLINK | STATX_INO
        var status = LinuxFile.Inspect(handle, requested);
        return status.Inode == 0 || (status.Mode & 0xf000) != (directory ? 0x4000 : 0x8000) || (!directory && status.Links != 1)
            ? throw new IOException("Recovery storage requires identifiable regular files/directories without hard links.")
            : new(((ulong)status.DeviceMajor << 32) | status.DeviceMinor, status.Inode);
    }

    private static string WindowsPath(string path)
    {
        return path.StartsWith("\\\\?\\", StringComparison.Ordinal) ? path :
        path.StartsWith("\\\\", StringComparison.Ordinal) ? "\\\\?\\UNC\\" + path[2..] : "\\\\?\\" + path;
    }

    private static void CheckPlatform()
    {
        if (OperatingSystem.IsWindows())
            return;
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException("Recovery persistence supports Windows and Linux x64/arm64 native interfaces.");
    }
    private static IOException Failure(string operation, int code)
    {
        return new($"{operation} failed (native error {code}).", new Win32Exception(code));
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryWindows(string path, IntPtr attributes);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileWindows(string path, uint access, uint share, IntPtr attributes, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileWindows(string source, string destination, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformation(SafeFileHandle handle, out WindowsInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [LibraryImport("libc", EntryPoint = "mkdir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MakeDirectory(string path, uint mode);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(SafeFileHandle descriptor, int operation);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(SafeFileHandle descriptor);

    [LibraryImport("libc", EntryPoint = "rename", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rename(string source, string destination);

}
