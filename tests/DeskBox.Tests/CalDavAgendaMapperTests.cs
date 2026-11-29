using DeskBox.Models;
using DeskBox.Services.Calendar;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Glance agenda mapping for CalDAV events: which day a row lands on, how all-day
/// exclusive DTEND is handled, multi-day spread, recurrence expansion and ordering.
///
/// This is the seam the calendar widget uses for both the per-day dot count
/// (<c>GlanceCalendarDay.AgendaCount</c>) and the day list, so getting the day
/// attribution wrong shows as "event on the wrong date" — the most visible failure mode.
/// </summary>
public sealed class CalDavAgendaMapperTests
{
    private static IcsCalendarEvent ParseOne(string ics) =>
        Assert.Single(IcsCalendarReader.ReadAll(ics));

    [Fact]
    public void TimedEvent_LandsOnItsLocalDayWithTime()
    {
        IcsCalendarEvent item = ParseOne("""
            BEGIN:VEVENT
            UID:timed-1
            DTSTART:20261214T010000Z
            DTEND:20261214T020000Z
            SUMMARY:计网考试
            END:VEVENT
            """);

        var start = new DateOnly(2026, 12, 1);
        var end = new DateOnly(2026, 12, 31);
        IReadOnlyList<GlanceAgendaItem> items = CalDavAgendaMapper.Map([item], start, end);

        GlanceAgendaItem row = Assert.Single(items);
        Assert.Equal("计网考试", row.Title);
        Assert.Equal(DateOnly.FromDateTime(item.StartsAt.ToLocalTime().DateTime), row.Date);
        Assert.NotNull(row.Time);
        Assert.Equal(CalDavAgendaMapper.SourceId, row.SourceWidgetId);
    }

    [Fact]
    public void AllDayEvent_UsesExclusiveDtEnd_SoSingleDayOccupiesOneDay()
    {
        IcsCalendarEvent item = ParseOne("""
            BEGIN:VEVENT
            UID:allday-1
            DTSTART;VALUE=DATE:20261215
            DTEND;VALUE=DATE:20261216
            SUMMARY:全天事项
            END:VEVENT
            """);

        IReadOnlyList<GlanceAgendaItem> items = CalDavAgendaMapper.Map(
            [item],
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 31));

        GlanceAgendaItem row = Assert.Single(items);
        Assert.Equal(new DateOnly(2026, 12, 15), row.Date);
        Assert.Null(row.Time);
    }

    [Fact]
    public void MultiDayEvent_AppearsOnEveryCoveredDay()
    {
        IcsCalendarEvent item = ParseOne("""
            BEGIN:VEVENT
            UID:span-1
            DTSTART;VALUE=DATE:20261220
            DTEND;VALUE=DATE:20261223
            SUMMARY:三日活动
            END:VEVENT
            """);

        IReadOnlyList<GlanceAgendaItem> items = CalDavAgendaMapper.Map(
            [item],
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 31));

        Assert.Equal(3, items.Count);
        Assert.Equal(new DateOnly(2026, 12, 20), items[0].Date);
        Assert.Equal(new DateOnly(2026, 12, 21), items[1].Date);
        Assert.Equal(new DateOnly(2026, 12, 22), items[2].Date);
    }

    [Fact]
    public void RecurringEvent_OnlyEmitsDaysInsideWindow()
    {
        IcsCalendarEvent item = ParseOne("""
            BEGIN:VEVENT
            UID:weekly-1
            DTSTART:20261207T060000Z
            DTEND:20261207T070000Z
            SUMMARY:例会
            RRULE:FREQ=WEEKLY;COUNT=8
            END:VEVENT
            """);

        IReadOnlyList<GlanceAgendaItem> items = CalDavAgendaMapper.Map(
            [item],
            new DateOnly(2026, 12, 14),
            new DateOnly(2026, 12, 31));

        Assert.All(items, row => Assert.InRange(row.Date, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 31)));
        Assert.True(items.Count >= 2, $"expected at least 2 occurrences in window, got {items.Count}");
    }

    [Fact]
    public void Rows_AreOrderedByDateThenTime()
    {
        IcsCalendarEvent morning = ParseOne("""
            BEGIN:VEVENT
            UID:order-a
            DTSTART:20261216T003000Z
            DTEND:20261216T013000Z
            SUMMARY:早八
            END:VEVENT
            """);
        IcsCalendarEvent later = ParseOne("""
            BEGIN:VEVENT
            UID:order-b
            DTSTART:20261216T090000Z
            DTEND:20261216T100000Z
            SUMMARY:晚课
            END:VEVENT
            """);

        IReadOnlyList<GlanceAgendaItem> items = CalDavAgendaMapper.Map(
            [later, morning],
            new DateOnly(2026, 12, 16),
            new DateOnly(2026, 12, 16));

        Assert.Equal(2, items.Count);
        Assert.True(items[0].Time <= items[1].Time);
    }

    [Fact]
    public void Window_IsClamped_AndEmptyRangeReturnsNothing()
    {
        IcsCalendarEvent item = ParseOne("""
            BEGIN:VEVENT
            UID:window-1
            DTSTART:20261220T010000Z
            DTEND:20261220T020000Z
            SUMMARY:窗口外
            END:VEVENT
            """);

        Assert.Empty(CalDavAgendaMapper.Map([item], new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22)));
        Assert.Empty(CalDavAgendaMapper.Map([item], new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 21)));
    }
}
