using DeskBox.Services.Calendar;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Covers the CalDAV calendar seam: RFC 5545 time semantics (floating vs UTC vs
/// all-day), in-place patching that must not drop properties written by other
/// clients, and RRULE expansion.
///
/// The floating-time case is the one that matters most in production: the cloud
/// course-table generator writes <c>DTSTART:20261211T095500</c> with no trailing Z
/// and no TZID. Treating that as UTC shifts every class by the local UTC offset.
/// </summary>
public sealed class CalDavCalendarTests
{
    private const string FloatingClassEvent = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//zot//personal//CN
        BEGIN:VEVENT
        UID:20261211T095500-1@campus
        DTSTART:20261211T095500
        DTEND:20261211T123000
        SUMMARY:习近平新时代中国特色社会主义思想概论 阎嘉锃 (3-5节)
        LOCATION:一号楼1403
        DESCRIPTION:来源 campus-monitor 教务课表
        END:VEVENT
        END:VCALENDAR
        """;

    [Fact]
    public void FloatingTime_IsLocalWallClock_NotUtc()
    {
        IcsCalendarEvent parsed = Assert.Single(IcsCalendarReader.ReadAll(FloatingClassEvent));

        Assert.True(parsed.IsFloating);
        Assert.False(parsed.IsAllDay);
        Assert.Equal(9, parsed.StartsAt.LocalDateTime.Hour);
        Assert.Equal(55, parsed.StartsAt.LocalDateTime.Minute);
        Assert.Equal(12, parsed.EndsAt.LocalDateTime.Hour);
        Assert.Equal(30, parsed.EndsAt.LocalDateTime.Minute);
        Assert.Equal("一号楼1403", parsed.Location);
        Assert.Equal("20261211T095500-1@campus", parsed.Uid);
    }

    [Fact]
    public void UtcTime_AndAllDay_AreParsedDistinctly()
    {
        const string ics = """
            BEGIN:VEVENT
            UID:utc-1
            DTSTART:20261211T095500Z
            DTEND:20261211T103000Z
            SUMMARY:UTC 事件
            END:VEVENT
            BEGIN:VEVENT
            UID:allday-1
            DTSTART;VALUE=DATE:20261212
            DTEND;VALUE=DATE:20261213
            SUMMARY:全天事件
            END:VEVENT
            """;

        IReadOnlyList<IcsCalendarEvent> events = IcsCalendarReader.ReadAll(ics);
        Assert.Equal(2, events.Count);

        IcsCalendarEvent utc = events[0];
        Assert.False(utc.IsFloating);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 55, 0, TimeSpan.Zero), utc.StartsAt);

        IcsCalendarEvent allDay = events[1];
        Assert.True(allDay.IsAllDay);
        Assert.Equal(new DateOnly(2026, 12, 12), DateOnly.FromDateTime(allDay.StartsAt.DateTime));
    }

    [Fact]
    public void Patcher_KeepsValarmAndForeignProperties_BumpsSequence()
    {
        const string raw = """
            BEGIN:VEVENT
            UID:keep-1
            DTSTAMP:20261129T000000Z
            DTSTART:20261220T020000Z
            DTEND:20261220T030000Z
            SUMMARY:原始标题
            SEQUENCE:3
            CREATED:20261101T000000Z
            LAST-MODIFIED:20261120T000000Z
            X-APPLE-SORT-ORDER:77
            BEGIN:VALARM
            ACTION:DISPLAY
            TRIGGER:-PT15M
            DESCRIPTION:提醒
            END:VALARM
            END:VEVENT
            """;

        string patched = IcsEventPatcher.Apply(raw, new CalendarEventEdit(Summary: "改过的标题"));

        Assert.Contains("SUMMARY:改过的标题", patched, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VALARM", patched, StringComparison.Ordinal);
        Assert.Contains("TRIGGER:-PT15M", patched, StringComparison.Ordinal);
        Assert.Contains("X-APPLE-SORT-ORDER:77", patched, StringComparison.Ordinal);
        Assert.Contains("CREATED:20261101T000000Z", patched, StringComparison.Ordinal);
        Assert.Contains("LAST-MODIFIED:20261120T000000Z", patched, StringComparison.Ordinal);
        Assert.Contains("SEQUENCE:4", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("SEQUENCE:3", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("DTSTAMP:20261129T000000Z", patched, StringComparison.Ordinal);
    }

    [Fact]
    public void Patcher_PreservesFloatingStyle_WhenTimeChanges()
    {
        IcsCalendarEvent parsed = Assert.Single(IcsCalendarReader.ReadAll(FloatingClassEvent));
        DateTimeOffset moved = parsed.StartsAt.AddHours(2);

        string patched = IcsEventPatcher.Apply(
            parsed.RawBlock,
            new CalendarEventEdit(StartsAt: moved, EndsAt: moved.AddHours(3)));

        Assert.Contains("DTSTART:20261211T115500", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("DTSTART:20261211T115500Z", patched, StringComparison.Ordinal);
        Assert.DoesNotContain("TZID=", patched, StringComparison.Ordinal);
    }

    [Fact]
    public void Patcher_PreservesAllDayStyle()
    {
        const string raw = """
            BEGIN:VEVENT
            UID:allday-2
            DTSTART;VALUE=DATE:20261212
            DTEND;VALUE=DATE:20261213
            SUMMARY:全天
            END:VEVENT
            """;

        string patched = IcsEventPatcher.Apply(
            raw,
            new CalendarEventEdit(Summary: "全天改名", StartsAt: new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), IsAllDay: true));

        Assert.Contains("DTSTART;VALUE=DATE:20261220", patched, StringComparison.Ordinal);
        Assert.Contains("DTEND;VALUE=DATE:20261221", patched, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:全天改名", patched, StringComparison.Ordinal);
    }

    [Fact]
    public void Expand_WeeklyRule_ProducesOccurrencesInsideWindow()
    {
        const string ics = """
            BEGIN:VEVENT
            UID:weekly-1
            DTSTART:20261207T140000Z
            DTEND:20261207T150000Z
            SUMMARY:每周例会
            RRULE:FREQ=WEEKLY;COUNT=6
            END:VEVENT
            """;

        IcsCalendarEvent master = Assert.Single(IcsCalendarReader.ReadAll(ics));
        var rangeStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        // 窗口要覆盖 CONCAT=6 的全部 6 次（2026-12-07 起每周一，最后一次 2027-01-11），
        // 否则断言的是「窗口裁剪」而不是 COUNT 语义。
        var rangeEnd = new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);

        IReadOnlyList<IcsCalendarEvent> occurrences = IcsCalendarReader.Expand(master, rangeStart, rangeEnd);

        Assert.Equal(6, occurrences.Count());
        Assert.All(occurrences, item => Assert.Equal(DayOfWeek.Monday, item.StartsAt.UtcDateTime.DayOfWeek));
        Assert.All(occurrences, item => Assert.Equal(TimeSpan.FromHours(1), item.EndsAt - item.StartsAt));
    }

    [Fact]
    public void Expand_UnsupportedRule_ReturnsMasterOnly()
    {
        const string ics = """
            BEGIN:VEVENT
            UID:weird-1
            DTSTART:20261207T140000Z
            DTEND:20261207T150000Z
            SUMMARY:复杂规则
            RRULE:FREQ=MONTHLY;BYMONTHDAY=-1
            END:VEVENT
            """;

        IcsCalendarEvent master = Assert.Single(IcsCalendarReader.ReadAll(ics));
        IReadOnlyList<IcsCalendarEvent> occurrences = IcsCalendarReader.Expand(
            master,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.Single(occurrences);
    }

    [Fact]
    public void NewEventBlock_UsesFloatingLocalTime_AndRoundTrips()
    {
        string block = CalDavCalendarSyncService.BuildNewBlock(new CalDavPendingEdit
        {
            Uid = "deskbox-abc123",
            Summary = "计网考试, 三教",
            StartsAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(8)),
            EndsAt = new DateTimeOffset(2026, 12, 14, 11, 0, 0, TimeSpan.FromHours(8))
        });

        Assert.Contains("BEGIN:VEVENT", block, StringComparison.Ordinal);
        Assert.Contains("UID:deskbox-abc123", block, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:计网考试\\, 三教", block, StringComparison.Ordinal);
        Assert.Contains("SEQUENCE:0", block, StringComparison.Ordinal);

        IcsCalendarEvent parsed = Assert.Single(IcsCalendarReader.ReadAll(block));
        Assert.True(parsed.IsFloating);
        Assert.Equal("计网考试, 三教", parsed.Summary);
    }

    [Fact]
    public void SyncStateHash_IgnoresLineEndings()
    {
        string crlf = "BEGIN:VEVENT\r\nUID:x\r\nEND:VEVENT";
        string lf = "BEGIN:VEVENT\nUID:x\nEND:VEVENT";

        Assert.Equal(
            CalendarSyncStateStore.HashOf(crlf),
            CalendarSyncStateStore.HashOf(lf));
    }
}
