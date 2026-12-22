using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Formlight.Execution.Processes;

namespace Formlight.Execution;

/// <summary>Git operations with a clean repository environment and no optional locks.</summary>
public static class GitWorktree
{
    /// <summary>Returns the shared Git directory.</summary>
    public static async Task<string> CommonDirectoryAsync(string root, CancellationToken token)
    {
        return (await DirectoriesAsync(root, token)).Common;
    }

    /// <summary>Resolves the common and per-checkout Git directories.</summary>
    public static async Task<(string Common, string Admin)> DirectoriesAsync(string root, CancellationToken token)
    {
        var result = await QueryAsync(root, token, "rev-parse", "--path-format=absolute", "--show-toplevel",
            "--git-common-dir", "--absolute-git-dir");
        var lines = result.StandardOutput.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        if (result.ExitStatus.ExitCode != 0 || lines.Length != 3 || !lines.All(Path.IsPathFullyQualified)
            || !ProjectWorkspace.SamePath(Path.GetFullPath(lines[0]), root))
        {
            throw new WorkspaceException("Expected a Git worktree root.");
        }

        var common = Path.GetFullPath(lines[1]);
        var admin = Path.GetFullPath(lines[2]);
        if (!ProjectWorkspace.SamePath(common, admin))
        {
            // A copied .git file can make --show-toplevel report a directory that shares another worktree's index.
            var bytes = await ReadOnlyFile.ReadAsync(Path.Combine(admin, "gitdir"), 64 * 1024, token);
            var backlink = ProjectWorkspace.Utf8.GetString(bytes).TrimEnd('\r', '\n');
            if (!ProjectWorkspace.SamePath(Path.GetFullPath(backlink, admin), Path.Combine(root, ".git")))
                throw new WorkspaceException("The linked worktree belongs to another directory. Check git worktree list.");
        }
        return (common, admin);
    }

    /// <summary>Returns the reference, detached commit or null outside a repository.</summary>
    public static async Task<string?> HeadAsync(string root, CancellationToken token)
    {
        if (!Path.Exists(Path.Combine(root, ".git")))
            return null;

        // An unborn branch still has a symbolic HEAD. Only a detached HEAD is pinned to a commit.
        var result = await QueryAsync(root, token, "symbolic-ref", "--quiet", "HEAD");
        if (result.ExitStatus.ExitCode == 1)
            result = await QueryAsync(root, token, "rev-parse", "--verify", "HEAD");
        var head = result.StandardOutput.TrimEnd('\r', '\n');
        return result.ExitStatus.ExitCode == 0 && head.Length > 0
            ? head : throw new WorkspaceException("Could not verify the Git worktree HEAD.");
    }

    private static ProcessStartInfo Command(string root, string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-C", root }
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        // A host launched by Git may inherit a repository unrelated to the selected directory.
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return start;
    }

    /// <summary>Runs a short host-selected Git command and captures its result.</summary>
    public static async Task<ProcessTextOutput> QueryAsync(string root, CancellationToken token, params string[] arguments)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var result = await Process.RunAndCaptureTextAsync(Command(root, arguments), token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Win32Exception)
        {
            throw new WorkspaceException("Git is required to verify the worktree.");
        }
    }

    /// <summary>Reads a bounded Git report with a truncation notice.</summary>
    public static async Task<string> ReportAsync(string root, CancellationToken token, params string[] arguments)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = Command(root, arguments) };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new WorkspaceException("无法启动 Git。");
        }
        try
        {
            var output = ProcessOutput.CaptureAsync(process.StandardOutput, token);
            await Task.WhenAll(output, process.StandardError.BaseStream.CopyToAsync(Stream.Null, token),
                process.WaitForExitAsync(token));
            if (process.ExitCode != 0)
                throw new WorkspaceException("无法读取 Git 工作区状态或差异。");
            var (text, truncated) = await output;
            return truncated ? text + "\n…显示已截断，请在本机核对完整内容。" : text.TrimEnd('\r', '\n');
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }
}
