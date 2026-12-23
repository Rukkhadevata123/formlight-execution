using System.Text;

namespace Formlight.Execution;

// Read a small subset of Markdown front matter. No YAML tags, object binding or body fallback.
internal static class SkillHeader
{
    // Only decode bytes through the closing delimiter. The body might be incomplete or invalid UTF-8.
    internal static int Length(ReadOnlySpan<byte> prefix)
    {
        var offset = 0;
        while (offset < prefix.Length)
        {
            var end = prefix[offset..].IndexOf((byte)'\n');
            end = end < 0 ? prefix.Length : offset + end;
            if (offset > 0 && prefix[offset..end].TrimEnd((byte)'\r').SequenceEqual("---"u8))
                return end;
            offset = end + 1;
        }
        throw new IOException("Missing skill front matter.");
    }

    internal static string? Description(string directory, string header)
    {
        using var reader = new StringReader(header);
        if (reader.ReadLine() != "---")
            return null;
        var name = false;
        var block = false;
        StringBuilder? description = null;
        while (reader.ReadLine() is { } line)
        {
            if (line == "---")
            {
                return name && description is { Length: > 0 and <= SkillDirectory.MaxDescriptionChars }
                    ? description.ToString() : null;
            }
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (block && char.IsWhiteSpace(line[0]))
            {
                if (description!.Length > 0)
                    description.Append(' ');
                description.Append(line.Trim());
                continue;
            }
            block = false;
            if (line.StartsWith("name:", StringComparison.Ordinal))
            {
                if (name || Unquote(line[5..]) != directory)
                    return null;
                name = true;
            }
            if (line.StartsWith("description:", StringComparison.Ordinal))
            {
                if (description is not null)
                    return null;
                var value = line[12..].Trim();
                block = value is ">" or ">-" or "|" or "|-";
                description = new(block ? "" : Unquote(value));
            }
        }
        return null;
    }

    private static string Unquote(string value)
    {
        var text = value.Trim();
        return text.Length >= 2 && text[0] is '"' or '\'' && text[^1] == text[0] ? text[1..^1].Trim() : text;
    }
}
