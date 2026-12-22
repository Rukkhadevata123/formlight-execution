internal static class Check
{
    internal static async Task WaitForMarkerAsync(string project, string name, CancellationToken token)
    {
        while (!File.Exists(Path.Combine(project, name + ".ready")))
            await Task.Delay(20, token);
    }

    internal static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
