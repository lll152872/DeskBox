using DeskBox.Models;

namespace DeskBox.Services.Calendar;

/// <summary>
/// Maps CalDAV events onto the Glance agenda row model. Pure function so it can be
/// unit-tested without a server; the widget only needs "what lands on which day".
///
/// Multi-day events are emitted once per covered day (an all-day event spanning three
/// days must show on all three), and recurrence is expanded inside the window first.
/// </summary>
public static class CalDavAgendaMapper
{
    /// <summary>Row source id used by the UI to distinguish calendar rows from to-do rows.</summary>
    public const string SourceId = "caldav";

    private const int MaxDaysPerEvent = 31;

    public static IReadOnlyList<GlanceAgendaItem> Map(
        IEnumerable<IcsCalendarEvent> events,
        DateOnly start,
        DateOnly endInclusive)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (endInclusive < start)
        {
            return [];
        }

        TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Today);
        var rangeStart = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), offset);
        var rangeEnd = new DateTimeOffset(endInclusive.AddDays(1).ToDateTime(TimeOnly.MinValue), offset);

        var items = new List<GlanceAgendaItem>();
        foreach (IcsCalendarEvent master in events)
        {
            foreach (IcsCalendarEvent occurrence in IcsCalendarReader.Expand(master, rangeStart, rangeEnd))
            {
                if (occurrence.EndsAt <= rangeStart || occurrence.StartsAt >= rangeEnd)
                {
                    continue;
                }

                DateTime localStart = occurrence.StartsAt.ToLocalTime().DateTime;
                DateTime localEnd = occurrence.EndsAt.ToLocalTime().DateTime;
                DateOnly firstDay = DateOnly.FromDateTime(localStart);
                // DTEND is exclusive: an event ending at 00:00 does not occupy that day.
                DateOnly lastDay = DateOnly.FromDateTime(
                    localEnd.TimeOfDay == TimeSpan.Zero ? localEnd.AddDays(-1) : localEnd);
                if (lastDay < firstDay)
                {
                    lastDay = firstDay;
                }

                if (lastDay > firstDay && lastDay.DayNumber - firstDay.DayNumber > MaxDaysPerEvent)
                {
                    lastDay = firstDay.AddDays(MaxDaysPerEvent);
                }

                for (DateOnly day = firstDay; day <= lastDay; day = day.AddDays(1))
                {
                    if (day < start || day > endInclusive)
                    {
                        continue;
                    }

                    items.Add(new GlanceAgendaItem(
                        Id: "caldav:" + occurrence.Uid + ":" + day.ToString("yyyyMMdd"),
                        Title: occurrence.Summary,
                        Date: day,
                        Time: occurrence.IsAllDay ? null : TimeOnly.FromDateTime(localStart),
                        IsImportant: false,
                        ColorHex: null,
                        SourceWidgetId: SourceId));
                }
            }
        }

        items.Sort(static (left, right) =>
        {
            int byDate = left.Date.CompareTo(right.Date);
            if (byDate != 0)
            {
                return byDate;
            }

            int byTime = Nullable.Compare(left.Time, right.Time);
            return byTime != 0 ? byTime : string.CompareOrdinal(left.Title, right.Title);
        });

        return items;
    }
}

/// <summary>Bridges <see cref="CalDavCalendarSyncService"/>'s cache into the Glance agenda.</summary>
public sealed class GlanceCalDavAgendaSource
{
    private readonly CalDavCalendarSyncService _sync;

    public GlanceCalDavAgendaSource(CalDavCalendarSyncService sync)
    {
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
    }

    public IReadOnlyList<GlanceAgendaItem> GetItems(DateOnly start, DateOnly endInclusive) =>
        CalDavAgendaMapper.Map(_sync.Events, start, endInclusive);
}
