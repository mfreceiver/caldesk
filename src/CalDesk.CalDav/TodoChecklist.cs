using System.Text.RegularExpressions;

namespace CalDesk.CalDav;

/// <summary>Interprets the shared calwidget checklist format without rewriting notes.</summary>
public static class TodoChecklist
{
    private static readonly Regex ItemPattern = new(@"^([ \t]*- \[)([ xX])(\] )(.*)$", RegexOptions.CultureInvariant);

    public sealed record Item(string Text, bool Completed);

    public static IReadOnlyList<Item>? Parse(string description)
    {
        var items = new List<Item>();
        foreach (var line in description.ReplaceLineEndings("\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var match = ItemPattern.Match(line);
            if (!match.Success)
                return null;
            items.Add(new Item(match.Groups[4].Value, match.Groups[2].Value != " "));
        }
        return items.Count == 0 ? null : items;
    }

    private static List<Match> Ranges(string text) => Regex.Matches(text, @"[^\r\n]+").Cast<Match>()
        .Where(m => ItemPattern.IsMatch(m.Value)).ToList();

    public static string Convert(string text) => Parse(text) != null ? text : string.Join("\n",
        text.ReplaceLineEndings("\n").Split('\n').Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => ItemPattern.IsMatch(x) ? x : "- [ ] " + x));

    public static string Edit(string text, int index, string edited)
    {
        if (Parse(text) == null) return text;
        var ranges = Ranges(text);
        if (index < 0 || index >= ranges.Count) return text;
        var range = ranges[index];
        var match = ItemPattern.Match(range.Value);
        var parts = edited.ReplaceLineEndings("\n").Split('\n');
        var separator = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var first = parts.Length > 1 && match.Groups[4].Value.Length == 0 && ItemPattern.IsMatch(parts[0])
            ? parts[0] : range.Value[..match.Groups[4].Index] + parts[0];
        var replacement = string.Join(separator, new[] { first }.Concat(parts.Skip(1).Select(x => ItemPattern.IsMatch(x) ? x : "- [ ] " + x)));
        return text[..range.Index] + replacement + text[(range.Index + range.Length)..];
    }

    public static string Remove(string text, int index)
    {
        if (Parse(text) == null) return text;
        var ranges = Ranges(text);
        if (index < 0 || index >= ranges.Count) return text;
        var range = ranges[index];
        var end = range.Index + range.Length;
        if (text.AsSpan(end).StartsWith("\r\n")) end += 2;
        else if (text.AsSpan(end).StartsWith("\n")) end++;
        return text.Remove(range.Index, end - range.Index);
    }

    public static string? LineAt(string text, int index)
    {
        var ranges = Ranges(text);
        return index >= 0 && index < ranges.Count ? ranges[index].Value : null;
    }

    public static string Insert(string text, int index, string line)
    {
        var ranges = Ranges(text);
        var separator = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (index < ranges.Count && index >= 0) return text.Insert(ranges[index].Index, line + separator);
        return text + (text.Length > 0 && !text.EndsWith('\n') ? separator : "") + line;
    }

    public static string Move(string text, int from, int to)
    {
        if (Parse(text) == null) return text;
        var ranges = Ranges(text);
        if (from < 0 || to < 0 || from >= ranges.Count || to >= ranges.Count) return text;
        var lines = ranges.Select(x => x.Value).ToList();
        var line = lines[from]; lines.RemoveAt(from); lines.Insert(to, line);
        for (var i = ranges.Count - 1; i >= 0; i--)
            text = text.Remove(ranges[i].Index, ranges[i].Length).Insert(ranges[i].Index, lines[i]);
        return text;
    }

    public static string Toggle(string description, int index)
    {
        if (index < 0 || Parse(description) is null)
            return description;
        var offset = 0;
        foreach (var line in description.Split('\n'))
        {
            var content = line.TrimEnd('\r');
            var match = ItemPattern.Match(content);
            if (match.Success && index-- == 0)
            {
                var position = offset + match.Groups[2].Index;
                return string.Concat(description.AsSpan(0, position),
                    description[position] == ' ' ? "x" : " ", description.AsSpan(position + 1));
            }
            offset += line.Length + 1;
        }
        return description;
    }
}
