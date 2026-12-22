using System.Diagnostics;
using Formlight.Execution;
using static Check;

internal sealed class WorkspaceFixture(DirectoryInfo fixture) : IDisposable
{
    internal static readonly ProjectId Repo = new("repo");
    internal static readonly ProjectId Plain = new("plain");
    internal static readonly WorkspaceId First = new("first");
    internal static readonly WorkspaceId Second = new("second");
    internal string MainRoot { get; } = fixture.CreateSubdirectory("main").FullName;
    internal string FirstRoot { get; } = Path.Combine(fixture.FullName, "工作区 A");
    internal string SecondRoot { get; } = Path.Combine(fixture.FullName, "worktree B");
    internal string PlainRoot { get; } = fixture.CreateSubdirectory("plain").FullName;
    internal string Settings { get; } = Path.Combine(fixture.FullName, "settings.json");
    internal string Recovery { get; } = Path.Combine(fixture.FullName, "recovery");

    // Reuse a workspace short name across projects to exercise both parts of the key.
    internal ProjectDefinition[] Projects =>
        [new(Repo, [new(First, FirstRoot), new(Second, SecondRoot)]), new(Plain, [new(First, PlainRoot)])];

    internal async Task<WorkspaceCatalog> CreateCatalogAsync(CancellationToken token)
    {
        await GitAsync(MainRoot, token, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(MainRoot, "target.txt"), "header\nbase\n", token);
        await GitAsync(MainRoot, token, "add", "target.txt");
        await GitAsync(MainRoot, token, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid",
            "commit", "-q", "-m", "fixture");
        await GitAsync(MainRoot, token, "worktree", "add", "-q", "-b", "task-a", FirstRoot);
        await GitAsync(MainRoot, token, "worktree", "add", "-q", "-b", "task-b", SecondRoot);
        await File.WriteAllTextAsync(Path.Combine(FirstRoot, "README.md"), "title\n甲\r\nend", token);
        await File.WriteAllTextAsync(Path.Combine(SecondRoot, "README.md"), "title\n乙\r\nend", token);
        await File.WriteAllTextAsync(Path.Combine(PlainRoot, "README.md"), "title\n丙\r\nend", token);

        return await WorkspaceCatalog.CreateAsync(Projects, Recovery, token, [Settings]);
    }

    internal async Task SeedScriptAsync(CancellationToken token)
    {
        await SeedAsync(FirstRoot, ExecutionScript.FirstAssertion);
        await SeedAsync(SecondRoot, ExecutionScript.SecondAssertion);

        async Task SeedAsync(string root, string assertion)
        {
            Directory.CreateDirectory(Path.Combine(root, "checks"));
            await File.WriteAllTextAsync(Path.Combine(root, ExecutionScript.Registry), ExecutionScript.Source + "\nignored", token);
            await File.WriteAllTextAsync(Path.Combine(root, ExecutionScript.Source), "test\n" + assertion, token);
        }
    }

    public void Dispose()
    {
        // Git's loose objects are read-only on Windows. Allow the fixture owner to delete them.
        var objects = new DirectoryInfo(Path.Combine(MainRoot, ".git", "objects"));
        if (OperatingSystem.IsWindows() && objects.Exists)
        {
            foreach (var file in objects.EnumerateFiles("*", SearchOption.AllDirectories))
                file.IsReadOnly = false;
        }
    }

    internal static async Task<string> GitAsync(string root, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(name);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "absent.gitconfig");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        var result = await Process.RunAndCaptureTextAsync(start, token);
        token.ThrowIfCancellationRequested();
        Assert(result.ExitStatus.ExitCode == 0, $"Git fixture failed: {result.StandardError}");
        return result.StandardOutput.TrimEnd();
    }
}
