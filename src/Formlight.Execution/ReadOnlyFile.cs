namespace Formlight.Execution;

/// <summary>Read access for regular files, including host configuration.</summary>
public static class ReadOnlyFile
{
    /// <summary>Reads up to the byte limit and rejects a larger file.</summary>
    public static async Task<byte[]> ReadAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenRead(path);
        if (stream.Length > maxBytes)
            throw new FileSizeLimitException(maxBytes);

        // Read one extra byte to detect growth after the length check.
        var buffer = new byte[maxBytes + 1];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken);
            if (read == 0)
                break;
            count += read;
        }

        return count <= maxBytes ? buffer[..count] : throw new FileSizeLimitException(maxBytes);
    }

    /// <summary>Opens a regular file for reading.</summary>
    public static FileStream OpenRead(string path)
    {
        return OperatingSystem.IsLinux() ? OpenLinux(path)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
    }

    private static FileStream OpenLinux(string path)
    {
        var handle = LinuxFile.Open(path);
        try
        {
            var status = LinuxFile.Inspect(handle, 1); // STATX_TYPE
            return (status.Mode & 0xf000) == 0x8000 ? new FileStream(handle, FileAccess.Read)
                : throw new IOException("Only regular files are supported.");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

}

internal sealed class FileSizeLimitException(int maxBytes) : IOException($"File exceeds the {maxBytes} byte limit.");
