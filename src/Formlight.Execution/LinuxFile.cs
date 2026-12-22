using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Formlight.Execution;

internal static partial class LinuxFile
{
    internal static SafeFileHandle Open(string path, int flags = 0, uint mode = 0, bool directory = false)
    {
        const int nonBlocking = 0x800; // A FIFO must not block open.
        const int closeOnExec = 0x80000;
        // ARM's fcntl ABI assigns O_DIRECTORY and O_NOFOLLOW different bits from x86.
        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var noFollow = arm ? 1 << 15 : 1 << 17;
        if (directory)
            flags |= arm ? 1 << 14 : 1 << 16;
        var fd = OpenFile(path, flags | nonBlocking | noFollow | closeOnExec, mode);
        if (fd >= 0)
            return new SafeFileHandle(fd, ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        throw error switch
        {
            2 or 20 => new FileNotFoundException("File does not exist.", path),
            13 => new UnauthorizedAccessException("Access denied by the operating system."),
            _ => new IOException($"Cannot open filesystem entry (errno {error}).")
        };
    }

    internal static Status Inspect(SafeFileHandle handle, uint mask)
    {
        const int emptyPath = 0x1000; // AT_EMPTY_PATH inspects the opened handle.
        try
        {
            return Statx(handle, "", emptyPath, mask, out var status) != 0
                ? throw new IOException($"Cannot inspect filesystem entry (errno {Marshal.GetLastPInvokeError()}).")
                : (status.Mask & mask) == mask ? status : throw new IOException("Incomplete filesystem metadata.");
        }
        catch (EntryPointNotFoundException error)
        {
            throw new IOException("Reading filesystem metadata on Linux requires statx support.", error);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenFile(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(SafeFileHandle descriptor, string path, int flags, uint mask, out Status status);

    // Fixed Linux UAPI layout across architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Status
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }
}
