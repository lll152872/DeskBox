using System.Globalization;
using System.Text;

namespace DeskBox.Services.Calendar;

/// <summary>
/// Minimal RFC 5545 reader for one VEVENT block. Deliberately keeps the original
/// raw block so callers can patch it instead of rebuilding it: rebuilding loses
/// <c>VALARM</c>, <c>X-</c> properties and unknown properties written by other
/// clients (that exact mistake silently deleted data in the TaskDav audit).
///
/// Time handling follows RFC 5545 §3.3.5:
/// <list type="bullet">
/// <item><c>DTSTART:20261211T095500</c> (no Z, no TZID) = <b>floating</b>, interpreted in the
/// local time zone of the viewer. The cloud course-table generator writes exactly this shape,
/// so treating it as UTC would shift every class by 8 hours.</item>
/// <item><c>...Z</c> = UTC.</item>
/// <item><c>TZID=...</c> = wall clock in that zone.</item>
/// <item><c>VALUE=DATE</c> = all-day.</item>
/// </list>
/// </summary>
public sealed record IcsCalendarEvent(
    string Uid,
    string Summary,
    string Description,
    string Location,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    bool IsAllDay,
    bool IsFloating,
    string Rrule,
    int Sequence,
    string RawBlock,
    string Href,
    string ETag)
{
    public bool IsRecurring => !string.IsNullOrWhiteSpace(Rrule);
}

public static class IcsCalendarReader
{
    private static readonly string[] ManagedNames =
    [
        "UID", "DTSTAMP", "DTSTART", "DTEND", "DURATION", "SUMMARY",
        "DESCRIPTION", "LOCATION", "RRULE", "STATUS", "SEQUENCE"
    ];

    public static IReadOnlyList<IcsCalendarEvent> ReadAll(string? ics)
    {
        var result = new List<IcsCalendarEvent>();
        foreach (string block in SplitEventBlocks(ics))
        {
            IcsCalendarEvent? parsed = TryParseBlock(block);
            if (parsed is not null)
            {
                result.Add(parsed);
            }
        }

        return result;
    }

    public static IEnumerable<string> SplitEventBlocks(string? ics)
    {
        if (string.IsNullOrWhiteSpace(ics))
        {
            yield break;
        }

        string normalized = ics.Replace("\r\n", "\n");
        int cursor = 0;
        while (true)
        {
            int begin = normalized.IndexOf("BEGIN:VEVENT", cursor, StringComparison.Ordinal);
            if (begin < 0)
            {
                yield break;
            }

            int end = normalized.IndexOf("END:VEVENT", begin, StringComparison.Ordinal);
            if (end < 0)
            {
                yield break;
            }

            end += "END:VEVENT".Length;
            yield return Unfold(normalized.Substring(begin, end - begin));
            cursor = end;
        }
    }

    internal static string Unfold(string text)
    {
        // CRLF + single space/tab is a continuation line (RFC 5545 §3.1).
        return System.Text.RegularExpressions.Regex.Replace(
            text.Replace("\r\n", "\n"),
            "\n[ \t]",
            string.Empty);
    }

    internal static IcsCalendarEvent? TryParseBlock(string rawBlock)
    {
        string uid = GetValue(rawBlock, "UID");
        string dtStartLine = GetLine(rawBlock, "DTSTART");
        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(dtStartLine))
        {
            return null;
        }

        (string startValue, IDictionary<string, string> startParams) = SplitProperty(dtStartLine);
        DateTimeOffset? start = ParseDate(startValue, startParams);
        if (start is null)
        {
            return null;
        }

        bool allDay = IsDateOnly(startParams) || startValue.Trim().Length == 8;
        bool floating = !allDay
            && !startValue.Trim().EndsWith('Z')
            && !startParams.ContainsKey("TZID");

        DateTimeOffset? end = null;
        string dtEndLine = GetLine(rawBlock, "DTEND");
        if (!string.IsNullOrEmpty(dtEndLine))
        {
            (string endValue, IDictionary<string, string> endParams) = SplitProperty(dtEndLine);
            end = ParseDate(endValue, endParams);
        }
        else
        {
            string duration = GetValue(rawBlock, "DURATION");
            if (!string.IsNullOrEmpty(duration))
            {
                end = start.Value.Add(ParseDuration(duration, allDay));
            }
        }

        end ??= start.Value.Add(allDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));

        return new IcsCalendarEvent(
            uid,
            Unescape(GetValue(rawBlock, "SUMMARY")),
            Unescape(GetValue(rawBlock, "DESCRIPTION")),
            Unescape(GetValue(rawBlock, "LOCATION")),
            start.Value,
            end.Value,
            allDay,
            floating,
            GetValue(rawBlock, "RRULE"),
            ParseInt(GetValue(rawBlock, "SEQUENCE")),
            rawBlock,
            string.Empty,
            string.Empty);
    }

    internal static string GetLine(string block, string name)
    {
        foreach (string line in block.Split('\n'))
        {
            if (line.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                && line.Length > name.Length
                && (line[name.Length] == ':' || line[name.Length] == ';'))
            {
                return line;
            }
        }

        return string.Empty;
    }

    internal static string GetValue(string block, string name)
    {
        string line = GetLine(block, name);
        if (line.Length == 0)
        {
            return string.Empty;
        }

        int colon = line.IndexOf(':');
        return colon < 0 ? string.Empty : line[(colon + 1)..];
    }

    internal static (string Value, IDictionary<string, string> Params) SplitProperty(string line)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int colon = line.IndexOf(':');
        if (colon < 0)
        {
            return (string.Empty, parameters);
        }

        string head = line[..colon];
        string value = line[(colon + 1)..];
        string[] parts = head.Split(';');
        for (int i = 1; i < parts.Length; i++)
        {
            int eq = parts[i].IndexOf('=');
            if (eq > 0)
            {
                parameters[parts[i][..eq].Trim()] = parts[i][(eq + 1)..].Trim('"');
            }
        }

        return (value, parameters);
    }

    internal static bool IsDateOnly(IDictionary<string, string> parameters) =>
        parameters.TryGetValue("VALUE", out string? value)
        && string.Equals(value, "DATE", StringComparison.OrdinalIgnoreCase);

    internal static DateTimeOffset? ParseDate(string value, IDictionary<string, string> parameters)
    {
        string text = value.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text.Length == 8 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return TryBuild(text[..4], text.Substring(4, 2), text.Substring(6, 2), "0", "0", "0", TimeSpan.Zero, out DateTimeOffset allDay)
                ? allDay
                : null;
        }

        if (text.Length < 15)
        {
            return null;
        }

        string year = text[..4];
        string month = text.Substring(4, 2);
        string day = text.Substring(6, 2);
        string hour = text.Substring(9, 2);
        string minute = text.Substring(11, 2);
        string second = text.Length >= 15 ? text.Substring(13, 2) : "00";
        bool utc = text.EndsWith('Z');

        TimeSpan offset;
        if (utc)
        {
            offset = TimeSpan.Zero;
        }
        else if (parameters.TryGetValue("TZID", out string? tzid) && TryResolveZone(tzid) is { } zone)
        {
            if (!TryBuild(year, month, day, hour, minute, second, TimeSpan.Zero, out DateTimeOffset wall))
            {
                return null;
            }

            return new DateTimeOffset(DateTime.SpecifyKind(wall.DateTime, DateTimeKind.Unspecified), zone.GetUtcOffset(wall.DateTime));
        }
        else
        {
            // Floating time: wall clock in the viewer's zone (not UTC).
            offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
        }

        return TryBuild(year, month, day, hour, minute, second, offset, out DateTimeOffset parsed) ? parsed : null;
    }

    private static bool TryBuild(
        string y, string mo, string d, string h, string mi, string s, TimeSpan offset, out DateTimeOffset value)
    {
        value = default;
        if (!int.TryParse(y, out int year) || !int.TryParse(mo, out int month) || !int.TryParse(d, out int day)
            || !int.TryParse(h, out int hour) || !int.TryParse(mi, out int minute) || !int.TryParse(s, out int second))
        {
            return false;
        }

        if (month is < 1 or > 12 || day is < 1 or > 31 || hour > 23 || minute > 59 || second > 60)
        {
            return false;
        }

        try
        {
            value = new DateTimeOffset(year, month, day, hour, minute, Math.Min(second, 59), offset);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static TimeZoneInfo? TryResolveZone(string tzid)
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

    internal static TimeSpan ParseDuration(string duration, bool allDay)
    {
        TimeSpan fallback = allDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1);
        string text = duration.Trim();
        if (text.Length == 0 || text[0] != 'P')
        {
            return fallback;
        }

        int days = 0, hours = 0, minutes = 0;
        int tIndex = text.IndexOf('T');
        string datePart = tIndex >= 0 ? text[1..tIndex] : text[1..];
        string timePart = tIndex >= 0 ? text[(tIndex + 1)..] : string.Empty;

        int dIndex = datePart.IndexOf('D');
        if (dIndex > 0 && int.TryParse(datePart[..dIndex], out int parsedDays))
        {
            days = parsedDays;
        }

        int hIndex = timePart.IndexOf('H');
        if (hIndex > 0 && int.TryParse(timePart[..hIndex], out int parsedHours))
        {
            hours = parsedHours;
        }

        int mIndex = timePart.IndexOf('M');
        if (mIndex > 0 && int.TryParse(timePart[..mIndex], out int parsedMinutes))
        {
            minutes = parsedMinutes;
        }

        return days == 0 && hours == 0 && minutes == 0
            ? fallback
            : new TimeSpan(days, hours, minutes, 0);
    }

    internal static string Unescape(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 >= value.Length)
            {
                builder.Append(value[i]);
                continue;
            }

            i++;
            builder.Append(value[i] switch
            {
                'n' or 'N' => '\n',
                ',' => ',',
                ';' => ';',
                '\\' => '\\',
                _ => value[i]
            });
        }

        return builder.ToString();
    }

    internal static string Escape(string value) =>
        value
            .Replace("\\", "\\\\")
            .Replace("\r\n", "\\n")
            .Replace("\n", "\\n")
            .Replace(",", "\\,")
            .Replace(";", "\\;");

    private static int ParseInt(string value) =>
        int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;

    internal static bool IsManagedProperty(string line)
    {
        int colon = line.IndexOf(':');
        string head = colon < 0 ? line : line[..colon];
        int semi = head.IndexOf(';');
        string name = (semi < 0 ? head : head[..semi]).Trim().ToUpperInvariant();
        return Array.IndexOf(ManagedNames, name) >= 0;
    }

    /// <summary>
    /// Expands DAILY/WEEKLY/MONTHLY/YEARLY recurrences inside
    /// [<paramref name="rangeStart"/>, <paramref name="rangeEnd"/>]. Unsupported
    /// rules return only the master event — never pretend it was expanded.
    /// </summary>
    public static IReadOnlyList<IcsCalendarEvent> Expand(
        IcsCalendarEvent master,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd,
        int maxOccurrences = 400)
    {
        if (!master.IsRecurring)
        {
            return [master];
        }

        Dictionary<string, string> rule = master.Rrule
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0].Trim().ToUpperInvariant(), pair => pair[1].Trim(), StringComparer.OrdinalIgnoreCase);

        string freq = rule.TryGetValue("FREQ", out string? f) ? f.ToUpperInvariant() : string.Empty;
        if (freq is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
        {
            return [master];
        }

        int interval = rule.TryGetValue("INTERVAL", out string? rawInterval) && int.TryParse(rawInterval, out int parsedInterval)
            ? Math.Max(1, parsedInterval)
            : 1;
        int count = rule.TryGetValue("COUNT", out string? rawCount) && int.TryParse(rawCount, out int parsedCount)
            ? Math.Max(1, parsedCount)
            : maxOccurrences;
        count = Math.Min(count, maxOccurrences);
        DateTimeOffset? until = null;
        if (rule.TryGetValue("UNTIL", out string? rawUntil))
        {
            until = ParseDate(rawUntil, new Dictionary<string, string>());
        }

        TimeSpan duration = master.EndsAt - master.StartsAt;
        var occurrences = new List<IcsCalendarEvent>();
        DateTimeOffset cursor = master.StartsAt;
        int emitted = 0;
        int guard = 0;

        while (emitted < count && guard++ < maxOccurrences * 4)
        {
            if (until is not null && cursor > until.Value)
            {
                break;
            }

            if (cursor > rangeEnd)
            {
                break;
            }

            if (cursor >= rangeStart)
            {
                occurrences.Add(master with { StartsAt = cursor, EndsAt = cursor + duration });
                emitted++;
            }

            cursor = freq switch
            {
                "DAILY" => cursor.AddDays(interval),
                "WEEKLY" => cursor.AddDays(7 * interval),
                "MONTHLY" => cursor.AddMonths(interval),
                _ => cursor.AddYears(interval)
            };
        }

        return occurrences;
    }
}
