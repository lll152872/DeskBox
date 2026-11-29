using System.Globalization;
using System.Text;

namespace DeskBox.Services.Calendar;

/// <summary>User-editable fields of an event. <c>null</c> means "leave untouched".</summary>
public sealed record CalendarEventEdit(
    string? Summary = null,
    string? Description = null,
    string? Location = null,
    DateTimeOffset? StartsAt = null,
    DateTimeOffset? EndsAt = null,
    bool? IsAllDay = null);

/// <summary>
/// Patches an existing VEVENT block in place instead of rebuilding it.
///
/// Why not rebuild: a rebuild drops every property DeskBox does not model —
/// <c>VALARM</c> alarms, <c>X-</c> markers, <c>CREATED</c>, <c>LAST-MODIFIED</c>,
/// attendee lists. The cloud agent uses <c>[zot:alarm]</c> inside <c>DESCRIPTION</c>
/// to trigger a full-screen alarm, so even the description must survive verbatim.
///
/// Date style is also preserved: an event written as floating time
/// (<c>DTSTART:20261211T095500</c>) stays floating, a UTC event stays UTC, an
/// all-day event stays <c>VALUE=DATE</c>. Converting styles silently shifts
/// events across time zones for every other client.
/// </summary>
public static class IcsEventPatcher
{
    public static string Apply(string rawBlock, CalendarEventEdit edit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawBlock);
        ArgumentNullException.ThrowIfNull(edit);

        string normalized = IcsCalendarReader.Unfold(rawBlock).Replace("\r\n", "\n");
        var lines = normalized.Split('\n').ToList();
        var style = DateStyle.From(lines);

        int sequence = ParseSequence(lines);
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DTSTAMP"] = "DTSTAMP:" + FormatUtc(DateTimeOffset.UtcNow),
            ["SEQUENCE"] = "SEQUENCE:" + (sequence + 1).ToString(CultureInfo.InvariantCulture)
        };

        if (edit.Summary is not null)
        {
            replacements["SUMMARY"] = "SUMMARY:" + IcsCalendarReader.Escape(edit.Summary);
        }

        if (edit.Description is not null)
        {
            replacements["DESCRIPTION"] = edit.Description.Length == 0
                ? string.Empty
                : "DESCRIPTION:" + IcsCalendarReader.Escape(edit.Description);
        }

        if (edit.Location is not null)
        {
            replacements["LOCATION"] = edit.Location.Length == 0
                ? string.Empty
                : "LOCATION:" + IcsCalendarReader.Escape(edit.Location);
        }

        bool allDay = edit.IsAllDay ?? style.IsAllDay;
        if (edit.StartsAt is not null || edit.IsAllDay is not null)
        {
            DateTimeOffset start = edit.StartsAt ?? style.StartFallback;
            DateTimeOffset end = edit.EndsAt ?? (edit.StartsAt is not null
                ? start.Add(style.EndFallback - style.StartFallback)
                : style.EndFallback);
            if (allDay)
            {
                end = end.Date <= start.Date ? start.Date.AddDays(1) : end;
            }

            replacements["DTSTART"] = style.RenderStart(start, allDay);
            replacements["DTEND"] = style.RenderEnd(end, allDay);
        }
        else if (edit.EndsAt is not null)
        {
            replacements["DTEND"] = style.RenderEnd(edit.EndsAt.Value, allDay);
        }

        var output = new List<string>(lines.Count + 4);
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string line in lines)
        {
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                output.Add(line);
                continue;
            }

            string name = PropertyName(line);
            if (!replacements.TryGetValue(name, out string? replacement))
            {
                // Unknown / unmanaged property (VALARM body, X-*, CREATED, ...): keep as-is.
                output.Add(line);
                continue;
            }

            applied.Add(name);
            if (replacement.Length > 0)
            {
                output.Add(replacement);
            }
        }

        // Properties that did not exist in the original block get appended before END:VEVENT.
        int endIndex = output.FindLastIndex(l => l.StartsWith("END:VEVENT", StringComparison.OrdinalIgnoreCase));
        if (endIndex < 0)
        {
            endIndex = output.Count;
        }

        var appended = replacements
            .Where(pair => pair.Value.Length > 0 && !applied.Contains(pair.Key))
            .Select(pair => pair.Value)
            .ToList();
        if (appended.Count > 0)
        {
            output.InsertRange(endIndex, appended);
        }

        var builder = new StringBuilder();
        foreach (string line in output)
        {
            builder.Append(Fold(line)).Append("\r\n");
        }

        return builder.ToString().TrimEnd('\r', '\n');
    }

    private static int ParseSequence(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            if (!line.StartsWith("SEQUENCE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = IcsCalendarReader.GetValue(line, "SEQUENCE");
            return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 0;
        }

        return 0;
    }

    private static string PropertyName(string line)
    {
        int colon = line.IndexOf(':');
        string head = colon < 0 ? line : line[..colon];
        int semi = head.IndexOf(';');
        return (semi < 0 ? head : head[..semi]).Trim().ToUpperInvariant();
    }

    internal static string Fold(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= 75)
        {
            return line;
        }

        var parts = new List<string>();
        int start = 0;
        int limit = 73;
        while (start < line.Length)
        {
            int take = 1;
            int bytes = 0;
            while (start + take <= line.Length)
            {
                int size = Encoding.UTF8.GetByteCount(line.AsSpan(start + take - 1, 1));
                if (bytes + size > limit)
                {
                    break;
                }

                bytes += size;
                take++;
            }

            take = Math.Max(1, take - 1);
            parts.Add(line.Substring(start, take));
            start += take;
            limit = 74;
        }

        return string.Join("\r\n ", parts);
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private sealed record DateStyle(bool IsAllDay, string Tzid, bool IsUtc, DateTimeOffset StartFallback, DateTimeOffset EndFallback)
    {
        public static DateStyle From(IReadOnlyList<string> lines)
        {
            DateTimeOffset start = DateTimeOffset.Now;
            DateTimeOffset end = start.AddHours(1);
            bool allDay = false;
            bool utc = false;
            string tzid = string.Empty;

            foreach (string line in lines)
            {
                if (line.StartsWith("DTSTART", StringComparison.OrdinalIgnoreCase))
                {
                    (string value, IDictionary<string, string> parameters) = IcsCalendarReader.SplitProperty(line);
                    allDay = IcsCalendarReader.IsDateOnly(parameters);
                    utc = value.Trim().EndsWith('Z');
                    if (parameters.TryGetValue("TZID", out string? zone))
                    {
                        tzid = zone;
                    }

                    start = IcsCalendarReader.ParseDate(value, parameters) ?? start;
                }
                else if (line.StartsWith("DTEND", StringComparison.OrdinalIgnoreCase))
                {
                    (string value, IDictionary<string, string> parameters) = IcsCalendarReader.SplitProperty(line);
                    end = IcsCalendarReader.ParseDate(value, parameters) ?? end;
                }
            }

            return new DateStyle(allDay, tzid, utc, start, end);
        }

        public string RenderStart(DateTimeOffset value, bool allDay) =>
            allDay
                ? "DTSTART;VALUE=DATE:" + value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : Render("DTSTART", value);

        public string RenderEnd(DateTimeOffset value, bool allDay) =>
            allDay
                ? "DTEND;VALUE=DATE:" + value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : Render("DTEND", value);

        private string Render(string name, DateTimeOffset value)
        {
            if (IsUtc)
            {
                return name + ":" + FormatUtcLike(value);
            }

            if (!string.IsNullOrEmpty(Tzid) && TryZone(Tzid) is { } zone)
            {
                DateTimeOffset wall = TimeZoneInfo.ConvertTime(value, zone);
                return name + ";TZID=" + Tzid + ":" + wall.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            }

            // Floating: local wall clock, no Z (matches the course-table generator).
            return name + ":" + value.ToLocalTime().ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        }

        private static string FormatUtcLike(DateTimeOffset value) =>
            value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        private static TimeZoneInfo? TryZone(string tzid)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(tzid);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return null;
            }
        }
    }
}
