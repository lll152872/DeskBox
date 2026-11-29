using System.Globalization;
using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services.Calendar;

/// <summary>
/// Feeds the Glance calendar face from the CalDAV cache. The month grid keeps
/// coming from <see cref="LocalCalendarPresentationSource"/> (it owns the
/// calendar-system and first-day-of-week rules); only the agenda is replaced by
/// real events, expanded from their RRULE inside the requested window.
/// </summary>
public sealed class CalDavCalendarPresentationSource : ICalendarPresentationSource
{
    private readonly CalDavCalendarSyncService _sync;
    private readonly LocalCalendarPresentationSource _monthSource = new();

    public CalDavCalendarPresentationSource(CalDavCalendarSyncService sync)
    {
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
    }

    public Task<GlanceCalendarMonth> GetMonthAsync(
        DateOnly month,
        CultureInfo culture,
        CancellationToken cancellationToken = default) =>
        _monthSource.GetMonthAsync(month, culture, cancellationToken);

    public Task<IReadOnlyList<GlanceCalendarEvent>> GetAgendaAsync(
        DateOnly startDate,
        int dayCount,
        CultureInfo culture,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dayCount);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset rangeStart = new(startDate.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now));
        DateTimeOffset rangeEnd = rangeStart.AddDays(dayCount);

        var result = new List<GlanceCalendarEvent>();
        foreach (IcsCalendarEvent master in _sync.Events)
        {
            foreach (IcsCalendarEvent occurrence in IcsCalendarReader.Expand(master, rangeStart, rangeEnd))
            {
                if (occurrence.EndsAt <= rangeStart || occurrence.StartsAt >= rangeEnd)
                {
                    continue;
                }

                result.Add(new GlanceCalendarEvent(
                    occurrence.Uid,
                    occurrence.Summary,
                    occurrence.StartsAt,
                    occurrence.EndsAt,
                    occurrence.IsAllDay));
            }
        }

        result.Sort((left, right) => left.StartsAt.CompareTo(right.StartsAt));
        return Task.FromResult<IReadOnlyList<GlanceCalendarEvent>>(result);
    }
}
