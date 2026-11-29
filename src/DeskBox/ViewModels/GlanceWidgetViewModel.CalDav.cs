using DeskBox.Models;
using DeskBox.Services.Calendar;

namespace DeskBox.ViewModels;

/// <summary>
/// CalDAV write path for the Glance calendar face: resolve a tapped agenda row back to its
/// server event, then create/update/delete through the sync service (which owns the etag
/// handling and the conflict reporting).
/// </summary>
public sealed partial class GlanceWidgetViewModel
{
    internal bool IsCalDavAvailable => CalDavCalendarRuntime.IsConfigured;

    internal static bool IsCalDavAgendaItem(GlanceAgendaItem item) =>
        string.Equals(item.SourceWidgetId, CalDavAgendaMapper.SourceId, StringComparison.Ordinal);

    /// <summary>Row id is <c>caldav:{uid}:{yyyyMMdd}</c>; UIDs may contain '@' but not ':'.</summary>
    internal static string? CalDavUidOf(GlanceAgendaItem item)
    {
        if (!IsCalDavAgendaItem(item))
        {
            return null;
        }

        const string prefix = "caldav:";
        string body = item.Id.StartsWith(prefix, StringComparison.Ordinal) ? item.Id[prefix.Length..] : item.Id;
        int split = body.LastIndexOf(':');
        return split > 0 ? body[..split] : null;
    }

    internal IcsCalendarEvent? FindCalDavEvent(string uid) =>
        CalDavCalendarRuntime.Current?.Events.FirstOrDefault(
            candidate => string.Equals(candidate.Uid, uid, StringComparison.Ordinal));

    /// <summary>
    /// Queue the edit, push it, then reload the month so the dots and the day sheet agree
    /// with the server. Returns false when the calendar is not configured.
    /// </summary>
    internal async Task<bool> SaveCalDavEventAsync(string? uid, CalendarEventEdit edit)
    {
        CalDavCalendarSyncService? sync = CalDavCalendarRuntime.Current;
        if (sync is null || !sync.QueueUpsert(edit, uid))
        {
            return false;
        }

        await CalDavCalendarRuntime.RefreshAsync();
        await UpdateCalendarAsync();
        return true;
    }

    internal async Task<bool> DeleteCalDavEventAsync(string uid)
    {
        CalDavCalendarSyncService? sync = CalDavCalendarRuntime.Current;
        if (sync is null || string.IsNullOrWhiteSpace(uid) || !sync.QueueDelete(uid))
        {
            return false;
        }

        await CalDavCalendarRuntime.RefreshAsync();
        await UpdateCalendarAsync();
        return true;
    }
}
