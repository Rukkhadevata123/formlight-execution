using System.Text;

namespace Formlight.Execution.Processes;

// Drain the entire pipe without retaining unbounded command output.
internal static class ProcessOutput
{
    private const int OutputLimit = 16_000;

    internal static async Task<(string Text, bool Truncated)> CaptureAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            var keep = Math.Min(count, OutputLimit - text.Length);
            text.Append(buffer, 0, keep);
            truncated |= keep < count;
        }
        if (truncated && text.Length > 0 && char.IsHighSurrogate(text[^1]))
            text.Length--;
        return (text.ToString(), truncated);
    }
}
