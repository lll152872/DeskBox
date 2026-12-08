using DeskBox.Models;

namespace DeskBox.Services.Calendar;

/// <summary>
/// Projects the Glance day-card agenda onto what is still relevant to show.
///
/// Calendar events that have already started are dropped from the day card —
/// an 8:00 class must not keep being announced at 11:00. To-do items keep the
/// existing overdue behaviour because an unfinished task is still actionable.
/// The month grid and the day-detail sheet deliberately keep every event; this
/// filter only feeds the single-line / day-card surface.
/// </summary>
public static class GlanceAgendaPresentationFilter
{
    /// <summary>
    /// Pick the agenda rows for the day card at <paramref name="now"/>.
    /// </summary>
    /// <param name="agenda">All agenda items already loaded for the visible grid.</param>
    /// <param name="today">The current date.</param>
    /// <param name="now">Current local time, including seconds.</param>
    /// <param name="isCalendarItem">Identifies calendar rows (vs. To-do rows).</param>
    /// <param name="maxLookaheadDays">Farthest future day to fall back to.</param>
    public static GlanceAgendaSelection Select(
        IReadOnlyList<GlanceAgendaItem> agenda,
        DateOnly today,
        DateTime now,
        Func<GlanceAgendaItem, bool> isCalendarItem,
        int maxLookaheadDays = 14)
    {
        ArgumentNullException.ThrowIfNull(agenda);
        ArgumentNullException.ThrowIfNull(isCalendarItem);

        TimeOnly nowTime = TimeOnly.FromDateTime(now);

        // 今天：保留还没开始的日历事件（含正在进行的判断：开始时间已到即不再预告）；
        // 待办不做时间裁剪（逾期待办仍要顶上来）。
        GlanceAgendaItem[] todays = agenda
            .Where(item => item.Date == today
                || (item.Date < today && !isCalendarItem(item)))
            .Where(item => !HasCalendarEventStarted(item, today, nowTime, isCalendarItem))
            .ToArray();
        if (todays.Length > 0)
        {
            return new GlanceAgendaSelection(today, todays, NextCalendarStart(todays, today, nowTime, isCalendarItem));
        }

        DateOnly? next = agenda
            .Where(item => item.Date > today)
            .Select(item => (DateOnly?)item.Date)
            .Min();
        if (next is { } nextDay && nextDay.DayNumber - today.DayNumber <= maxLookaheadDays)
        {
            return new GlanceAgendaSelection(
                nextDay,
                agenda.Where(item => item.Date == nextDay).ToArray(),
                null);
        }

        return new GlanceAgendaSelection(null, [], null);
    }

    /// <summary>
    /// Whether a timed calendar event on today has reached its start time. All-day
    /// events (no time) and To-do rows are never treated as started.
    /// </summary>
    private static bool HasCalendarEventStarted(
        GlanceAgendaItem item,
        DateOnly today,
        TimeOnly now,
        Func<GlanceAgendaItem, bool> isCalendarItem) =>
        item.Date == today
        && isCalendarItem(item)
        && item.Time is { } start
        && start <= now;

    /// <summary>
    /// Earliest remaining calendar start today; the clock re-projects the agenda
    /// when it crosses this instant so the next class replaces the previous one.
    /// </summary>
    private static TimeOnly? NextCalendarStart(
        IReadOnlyList<GlanceAgendaItem> items,
        DateOnly today,
        TimeOnly now,
        Func<GlanceAgendaItem, bool> isCalendarItem)
    {
        TimeOnly? next = null;
        foreach (GlanceAgendaItem item in items)
        {
            if (item.Date != today || !isCalendarItem(item) || item.Time is not { } start || start <= now)
            {
                continue;
            }

            if (next is null || start < next)
            {
                next = start;
            }
        }

        return next;
    }
}

/// <summary>Result of projecting the agenda onto the day card.</summary>
public sealed record GlanceAgendaSelection(
    DateOnly? FocusDate,
    IReadOnlyList<GlanceAgendaItem> Items,
    TimeOnly? NextCalendarStart);
