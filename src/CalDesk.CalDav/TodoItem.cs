using System.Text;
using System.Globalization;
using System.Net.Http.Headers;
using CalDesk.Core.Models;

namespace CalDesk.CalDav;

public sealed class TodoItem
{
    internal RemoteEventEntry Resource { get; }
    public string Href => Resource.Href;
    public string Title { get; }
    public string Description { get; }
    public string? Due { get; }
    public Ical.Net.DataTypes.CalDateTime? DueValue { get; }
    public bool Completed { get; }
    public bool CanToggle { get; }
    public string? ReadOnlyReason { get; }

    private TodoItem(RemoteEventEntry resource, Ical.Net.Calendar calendar, bool localNew = false)
    {
        Resource = resource;
        var todo = calendar.Todos.First();
        Description = todo.Description ?? "";
        Title = string.IsNullOrWhiteSpace(todo.Summary) ? "（无标题）" : todo.Summary;
        DueValue = todo.Due;
        Due = todo.Due is { } d ? d.Value.ToString(d.HasTime ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd",
            CultureInfo.InvariantCulture) + (d.HasTime ? " " + d.TzId : "") : null;
        Completed = string.Equals(todo.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase);
        ReadOnlyReason = todo.Uid?.StartsWith("vtodo-arch-", StringComparison.Ordinal) == true ? "重复任务归档"
            : calendar.Todos.Count != 1 || todo.Properties.Any(p => p.Name?.ToUpperInvariant() is "RRULE" or "RDATE")
            || todo.RecurrenceIdentifier != null ? "重复任务，请在手机处理"
            : string.Equals(todo.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase) ? "已取消"
            : !localNew && (!EntityTagHeaderValue.TryParse(resource.ETag, out var tag) || tag.IsWeak || tag.Tag == "*") ? "无有效版本标识"
            : null;
        CanToggle = ReadOnlyReason == null;
    }

    internal static TodoItem Parse(RemoteEventEntry resource) =>
        new(resource, Ical.Net.Calendar.Load(new StringReader(resource.ICalendarData)) ?? throw new FormatException());

    public static TodoItem ParseLocal(RemoteEventEntry resource, bool localNew) =>
        new(resource, Ical.Net.Calendar.Load(new StringReader(resource.ICalendarData)) ?? throw new FormatException(), localNew && resource.ETag == null);

    /// <summary>Builds a new version without changing unrelated VTODO properties or nested components.</summary>
    public string Update(string title, string description, DateOnly? due, bool changeDue)
    {
        if (!CanToggle) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var lines = Resource.ICalendarData.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var output = new List<string>();
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var depth = 0;
        var count = 0;
        var sequence = 0;
        var hasSummary = false;
        var hasDescription = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var start = i;
            var line = lines[i];
            while (i + 1 < lines.Length && lines[i + 1] is [' ' or '\t', ..]) line += lines[++i][1..];
            var upper = line.ToUpperInvariant();
            if (upper == "BEGIN:VTODO") { depth = 1; count++; }
            else if (depth > 0 && upper.StartsWith("BEGIN:", StringComparison.Ordinal)) depth++;
            if (depth == 1 && upper == "END:VTODO")
            {
                if (!hasSummary) output.AddRange(Fold("SUMMARY:" + Escape(title.Trim())));
                if (!hasDescription && description.Length > 0) output.AddRange(Fold("DESCRIPTION:" + Escape(description)));
                if (changeDue && due.HasValue) output.Add("DUE;VALUE=DATE:" + due.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                output.AddRange([$"DTSTAMP:{stamp}", $"LAST-MODIFIED:{stamp}", $"SEQUENCE:{checked(sequence + 1)}"]);
                depth = 0;
            }
            else if (depth == 1)
            {
                var key = line.Split(':', ';')[0].ToUpperInvariant();
                if (key == "DURATION" && changeDue) throw new InvalidOperationException("Cannot change due date on a task with duration.");
                if (key == "SEQUENCE") sequence = int.Parse(line[(line.IndexOf(':') + 1)..], CultureInfo.InvariantCulture);
                if (key is "SUMMARY" or "DESCRIPTION")
                {
                    var isSummary = key == "SUMMARY";
                    if (isSummary) hasSummary = true; else hasDescription = true;
                    var value = isSummary ? title.Trim() : description;
                    var previous = isSummary ? Title : Description;
                    if (value == previous) output.AddRange(lines[start..(i + 1)]);
                    else if (isSummary || value.Length > 0)
                        output.AddRange(Fold(line[..(ValueSeparator(line) + 1)] + Escape(value)));
                    continue;
                }
                if (key is "DTSTAMP" or "LAST-MODIFIED" or "SEQUENCE" || (changeDue && key == "DUE")) continue;
            }
            if (depth > 1 && upper.StartsWith("END:", StringComparison.Ordinal)) depth--;
            output.AddRange(lines[start..(i + 1)]);
        }
        if (depth != 0 || count != 1) throw new FormatException();
        return string.Join("\r\n", output) + "\r\n";
    }

    private static int ValueSeparator(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) return i;
        }
        throw new FormatException("Invalid iCalendar property.");
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").ReplaceLineEndings("\\n");

    private static IEnumerable<string> Fold(string line)
    {
        var current = new System.Text.StringBuilder();
        var bytes = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 75)
            {
                yield return current.ToString();
                current.Clear().Append(' ');
                bytes = 1;
            }
            current.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        yield return current.ToString();
    }

    // Keep the original property order, folding and nested alarms. Only replace direct VTODO fields.
    public string Toggle()
    {
        if (!CanToggle)
            throw new InvalidOperationException();
        var lines = Resource.ICalendarData.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var output = new List<string>();
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        int sequence = 0, count = 0;
        bool inside = false, alarm = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var start = i;
            var line = lines[i];
            while (i + 1 < lines.Length && lines[i + 1] is [' ' or '\t', ..])
                line += lines[++i][1..];
            var key = line.Split(':', ';')[0].ToUpperInvariant();
            switch (line.ToUpperInvariant())
            {
                case "BEGIN:VTODO": inside = true; count++; break;
                case "BEGIN:VALARM": alarm = true; break;
                case "END:VALARM": alarm = false; break;
                case "END:VTODO":
                    inside = false;
                    output.AddRange([$"DTSTAMP:{stamp}", $"LAST-MODIFIED:{stamp}", $"SEQUENCE:{checked(sequence + 1)}"]);
                    if (Completed)
                        output.Add("STATUS:NEEDS-ACTION");
                    else
                        output.AddRange(["STATUS:COMPLETED", "PERCENT-COMPLETE:100", $"COMPLETED:{stamp}"]);
                    break;
            }
            if (inside && !alarm)
            {
                if (key == "SEQUENCE")
                    sequence = int.Parse(line[(line.IndexOf(':') + 1)..], CultureInfo.InvariantCulture);
                if (key is "SEQUENCE" or "STATUS" or "COMPLETED" or "PERCENT-COMPLETE" or "DTSTAMP" or "LAST-MODIFIED")
                    continue;
            }
            output.AddRange(lines[start..(i + 1)]);
        }
        if (inside || count != 1)
            throw new FormatException();
        return string.Join("\r\n", output) + "\r\n";
    }
}
