using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskBox.Services.Calendar;

public sealed record CalDavSyncEntry
{
    public string Href { get; init; } = string.Empty;

    public string ETag { get; init; } = string.Empty;

    public string Hash { get; init; } = string.Empty;

    public string Raw { get; init; } = string.Empty;
}

public sealed record CalDavPendingEdit
{
    public string Uid { get; init; } = string.Empty;

    /// <summary><c>upsert</c> or <c>delete</c>.</summary>
    public string Operation { get; init; } = "upsert";

    public string Summary { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string Location { get; init; } = string.Empty;

    public DateTimeOffset? StartsAt { get; init; }

    public DateTimeOffset? EndsAt { get; init; }

    public bool? IsAllDay { get; init; }

    public string BaseRaw { get; init; } = string.Empty;
}

public sealed class CalendarSyncDocument
{
    public Dictionary<string, CalDavSyncEntry> Events { get; set; } = new(StringComparer.Ordinal);

    public List<CalDavPendingEdit> Pending { get; set; } = [];

    public DateTimeOffset? LastSyncUtc { get; set; }

    public string LastError { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(CalendarSyncDocument))]
[JsonSerializable(typeof(CalDavSyncEntry))]
[JsonSerializable(typeof(CalDavPendingEdit))]
internal sealed partial class CalendarSyncJsonContext : JsonSerializerContext;

public sealed class CalendarSyncStateStore
{
    private readonly string _directory;

    public CalendarSyncStateStore(string? dataDirectory = null)
    {
        _directory = Path.Combine(
            string.IsNullOrWhiteSpace(dataDirectory) ? DeskBoxDataPathService.Current.DataDirectory : dataDirectory,
            "calendar");
    }

    private string FilePath => Path.Combine(_directory, "sync-state.json");

    public CalendarSyncDocument Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new CalendarSyncDocument();
            }

            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, CalendarSyncJsonContext.Default.CalendarSyncDocument)
                ?? new CalendarSyncDocument();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new CalendarSyncDocument();
        }
    }

    public void Save(CalendarSyncDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Directory.CreateDirectory(_directory);
        string json = JsonSerializer.Serialize(document, CalendarSyncJsonContext.Default.CalendarSyncDocument);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }

    internal static string HashOf(string raw)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            (raw ?? string.Empty).Replace("\r\n", "\n").Trim()));
        return Convert.ToHexString(hash, 0, 16);
    }
}

public sealed record CalendarSyncOutcome(
    bool Succeeded,
    int Pushed,
    int Pulled,
    int Conflicts,
    int Deleted,
    string Error)
{
    public static CalendarSyncOutcome Failure(string error) => new(false, 0, 0, 0, 0, error);
}

/// <summary>
/// Three-state sync between the CalDAV server and DeskBox.
///
/// <para>Per UID: if the server ETag equals the ETag we last wrote, the server has not
/// moved — push local edits, otherwise leave it alone. If the ETag differs we compare
/// content hashes: only the server changed → adopt it; both changed → report a conflict
/// and stop touching the event (the AI merges it, per the agreed protocol).</para>
///
/// <para>Conflicts are reported as a VTODO in the conflicts collection, never resolved
/// locally and never overwritten. A 412 is a conflict signal, not a retry trigger.</para>
/// </summary>
public sealed class CalDavCalendarSyncService
{
    private readonly CalDavAccountStore _accountStore;
    private readonly CalendarSyncStateStore _stateStore;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private CalendarSyncDocument _document;
    private IReadOnlyList<IcsCalendarEvent> _events = [];

    public CalDavCalendarSyncService(
        CalDavAccountStore? accountStore = null,
        CalendarSyncStateStore? stateStore = null,
        Action<string>? log = null)
    {
        _accountStore = accountStore ?? new CalDavAccountStore();
        _stateStore = stateStore ?? new CalendarSyncStateStore();
        _log = log;
        _document = _stateStore.Load();
        RebuildSnapshot();
    }

    public event Action? Changed;

    public IReadOnlyList<IcsCalendarEvent> Events => _events;

    public DateTimeOffset? LastSyncUtc => _document.LastSyncUtc;

    public string LastError => _document.LastError;

    public IReadOnlyList<CalDavPendingEdit> PendingEdits
    {
        get
        {
            lock (_gate)
            {
                return _document.Pending.ToList();
            }
        }
    }

    public bool QueueUpsert(CalendarEventEdit edit, string? uid = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        CalDavAccountSettings account = _accountStore.Load();
        if (!account.IsConfigured)
        {
            return false;
        }

        lock (_gate)
        {
            string targetUid = string.IsNullOrWhiteSpace(uid) ? NewUid() : uid;
            CalDavSyncEntry? existing = _document.Events.TryGetValue(targetUid, out CalDavSyncEntry? entry)
                ? entry
                : null;
            var pending = new CalDavPendingEdit
            {
                Uid = targetUid,
                Operation = "upsert",
                Summary = edit.Summary ?? string.Empty,
                Description = edit.Description ?? string.Empty,
                Location = edit.Location ?? string.Empty,
                StartsAt = edit.StartsAt,
                EndsAt = edit.EndsAt,
                IsAllDay = edit.IsAllDay,
                BaseRaw = existing?.Raw ?? string.Empty
            };
            _document.Pending.RemoveAll(item => string.Equals(item.Uid, targetUid, StringComparison.Ordinal));
            _document.Pending.Add(pending);
            _stateStore.Save(_document);
        }

        return true;
    }

    public bool QueueDelete(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        lock (_gate)
        {
            _document.Pending.RemoveAll(item => string.Equals(item.Uid, uid, StringComparison.Ordinal));
            _document.Pending.Add(new CalDavPendingEdit
            {
                Uid = uid,
                Operation = "delete",
                BaseRaw = _document.Events.TryGetValue(uid, out CalDavSyncEntry? entry) ? entry.Raw : string.Empty
            });
            _stateStore.Save(_document);
        }

        return true;
    }

    public async Task<CalendarSyncOutcome> SyncAsync(CancellationToken cancellationToken = default)
    {
        CalDavAccountSettings account = _accountStore.Load();
        if (!account.IsConfigured)
        {
            return CalendarSyncOutcome.Failure("日历账户未配置");
        }

        string password = _accountStore.ReadPassword();
        using var client = new CalDavClient(account, password);

        (CalDavWriteStatus listStatus, IReadOnlyDictionary<string, string> etags, string listError) =
            await client.ListETagsAsync(account.NormalizedCalendarPath, cancellationToken).ConfigureAwait(false);
        if (listStatus != CalDavWriteStatus.Ok)
        {
            return Fail(listError);
        }

        int pulled = 0;
        int pushed = 0;
        int conflicts = 0;
        int deleted = 0;

        var etagByUid = new Dictionary<string, (string Href, string ETag)>(StringComparer.Ordinal);
        foreach ((string href, string etag) in etags)
        {
            string uid = UidFromHref(href);
            if (uid.Length > 0)
            {
                etagByUid[uid] = (href, etag);
            }
        }

        // 1) push pending local edits first so we do not overwrite our own work with a pull.
        List<CalDavPendingEdit> pending;
        lock (_gate)
        {
            pending = _document.Pending.ToList();
        }

        foreach (CalDavPendingEdit edit in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (int pushResult, int conflictResult) = await PushOneAsync(client, account, edit, etagByUid, cancellationToken)
                .ConfigureAwait(false);
            pushed += pushResult;
            conflicts += conflictResult;
            if (pushResult > 0 || conflictResult > 0 || edit.Operation == "delete")
            {
                lock (_gate)
                {
                    _document.Pending.RemoveAll(item => string.Equals(item.Uid, edit.Uid, StringComparison.Ordinal));
                }
            }
        }

        // 2) pull whatever changed on the server.
        foreach ((string uid, (string href, string etag)) in etagByUid)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CalDavSyncEntry? known = _document.Events.TryGetValue(uid, out CalDavSyncEntry? entry) ? entry : null;
            if (known is not null && string.Equals(known.ETag, etag, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                (string body, string freshETag) = await client.GetAsync(href, cancellationToken).ConfigureAwait(false);
                foreach (IcsCalendarEvent parsed in IcsCalendarReader.ReadAll(body))
                {
                    lock (_gate)
                    {
                        _document.Events[parsed.Uid] = new CalDavSyncEntry
                        {
                            Href = href,
                            ETag = string.IsNullOrEmpty(freshETag) ? etag : freshETag,
                            Hash = CalendarSyncStateStore.HashOf(parsed.RawBlock),
                            Raw = parsed.RawBlock
                        };
                    }

                    pulled++;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                _log?.Invoke($"[CalDAV] 读取 {href} 失败: {ex.Message}");
            }
        }

        // 3) drop cache entries that vanished on the server.
        var liveUids = etagByUid.Keys.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (string cachedUid in _document.Events.Keys.Where(u => !liveUids.Contains(u)).ToList())
            {
                _document.Events.Remove(cachedUid);
                deleted++;
            }

            _document.LastSyncUtc = DateTimeOffset.UtcNow;
            _document.LastError = string.Empty;
            _stateStore.Save(_document);
        }

        RebuildSnapshot();
        Changed?.Invoke();
        return new CalendarSyncOutcome(true, pushed, pulled, conflicts, deleted, string.Empty);
    }

    private async Task<(int Pushed, int Conflicts)> PushOneAsync(
        CalDavClient client,
        CalDavAccountSettings account,
        CalDavPendingEdit edit,
        IReadOnlyDictionary<string, (string Href, string ETag)> etagByUid,
        CancellationToken cancellationToken)
    {
        CalDavSyncEntry? known = _document.Events.TryGetValue(edit.Uid, out CalDavSyncEntry? entry) ? entry : null;
        string href = known?.Href is { Length: > 0 } cachedHref
            ? cachedHref
            : account.NormalizedCalendarPath + Uri.EscapeDataString(edit.Uid) + ".ics";

        if (string.Equals(edit.Operation, "delete", StringComparison.OrdinalIgnoreCase))
        {
            CalDavWriteResult deleteResult = await client.DeleteAsync(href, known?.ETag, cancellationToken).ConfigureAwait(false);
            if (deleteResult.IsOk || deleteResult.Status == CalDavWriteStatus.NotFound)
            {
                lock (_gate)
                {
                    _document.Events.Remove(edit.Uid);
                }

                return (0, 0);
            }

            if (deleteResult.Status == CalDavWriteStatus.PreconditionFailed)
            {
                await ReportConflictAsync(client, account, edit.Uid, edit.BaseRaw, edit.BaseRaw, cancellationToken)
                    .ConfigureAwait(false);
                return (0, 1);
            }

            _log?.Invoke($"[CalDAV] 删除 {edit.Uid} 失败: {deleteResult.Error}");
            return (0, 0);
        }

        bool serverMoved = etagByUid.TryGetValue(edit.Uid, out (string Href, string ETag) remote)
            && known is not null
            && !string.Equals(known.ETag, remote.ETag, StringComparison.Ordinal);

        string baseRaw = !string.IsNullOrEmpty(edit.BaseRaw)
            ? edit.BaseRaw
            : known?.Raw ?? string.Empty;

        string block = baseRaw.Length > 0
            ? IcsEventPatcher.Apply(baseRaw, new CalendarEventEdit(
                string.IsNullOrEmpty(edit.Summary) ? null : edit.Summary,
                edit.Description,
                edit.Location,
                edit.StartsAt,
                edit.EndsAt,
                edit.IsAllDay))
            : BuildNewBlock(edit);

        if (serverMoved && known is not null && !string.Equals(known.Hash, CalendarSyncStateStore.HashOf(baseRaw), StringComparison.Ordinal))
        {
            // Both sides moved: report, do not write.
            string remoteRaw = known.Raw;
            try
            {
                (string body, _) = await client.GetAsync(remote.Href, cancellationToken).ConfigureAwait(false);
                foreach (IcsCalendarEvent parsed in IcsCalendarReader.ReadAll(body))
                {
                    remoteRaw = parsed.RawBlock;
                    break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                _log?.Invoke($"[CalDAV] 冲突取远端失败 {edit.Uid}: {ex.Message}");
            }

            int conflicts = await ReportConflictAsync(client, account, edit.Uid, baseRaw, block, cancellationToken, remoteRaw)
                .ConfigureAwait(false);
            return (0, conflicts);
        }

        bool create = known is null;
        CalDavWriteResult result = await client.PutAsync(
            href,
            WrapCalendar(block),
            create ? null : known!.ETag,
            create,
            cancellationToken).ConfigureAwait(false);

        if (result.IsOk)
        {
            lock (_gate)
            {
                _document.Events[edit.Uid] = new CalDavSyncEntry
                {
                    Href = href,
                    ETag = result.ETag,
                    Hash = CalendarSyncStateStore.HashOf(baseRaw),
                    Raw = block
                };
            }

            return (1, 0);
        }

        if (result.Status == CalDavWriteStatus.PreconditionFailed)
        {
            int conflicts = await ReportConflictAsync(client, account, edit.Uid, baseRaw, block, cancellationToken)
                .ConfigureAwait(false);
            return (0, conflicts);
        }

        _log?.Invoke($"[CalDAV] 写入 {edit.Uid} 失败: {result.Error}");
        return (0, 0);
    }

    private async Task<int> ReportConflictAsync(
        CalDavClient client,
        CalDavAccountSettings account,
        string uid,
        string baseRaw,
        string localRaw,
        CancellationToken cancellationToken,
        string? remoteRaw = null)
    {
        string conflictUid = "conflict-" + uid;
        string summary = IcsCalendarReader.GetValue(localRaw, "SUMMARY");
        string description =
            "冲突事件: " + IcsCalendarReader.Unescape(summary) + "\n"
            + "UID: " + uid + "\n"
            + "BASE = 上次同步时的公共版本\n"
            + "LOCAL = DeskBox 本地改动\n"
            + "REMOTE = 服务器当前版本\n"
            + "===== BASE =====\n" + baseRaw + "\n"
            + "===== LOCAL =====\n" + localRaw + "\n"
            + "===== REMOTE =====\n" + (remoteRaw ?? "(未取到)");

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string body = string.Join("\r\n",
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//DeskBox//conflicts//CN",
            "BEGIN:VTODO",
            "UID:" + conflictUid,
            "DTSTAMP:" + stamp,
            "SUMMARY:[冲突] " + IcsCalendarReader.Escape(IcsCalendarReader.Unescape(summary)),
            "STATUS:NEEDS-ACTION",
            "PRIORITY:1",
            "RELATED-TO:" + uid,
            "X-DESKBOX-CONFLICT:1",
            "CATEGORIES:caldav-conflict",
            "DESCRIPTION:" + IcsCalendarReader.Escape(description),
            "END:VTODO",
            "END:VCALENDAR") + "\r\n";

        string href = account.NormalizedConflictPath + Uri.EscapeDataString(conflictUid) + ".ics";
        CalDavWriteResult result = await client.PutAsync(href, body, null, false, cancellationToken).ConfigureAwait(false);
        if (!result.IsOk)
        {
            _log?.Invoke($"[CalDAV] 冲突上报失败 {uid}: {result.Error}");
            return 0;
        }

        return 1;
    }

    private CalendarSyncOutcome Fail(string error)
    {
        lock (_gate)
        {
            _document.LastError = error;
            _stateStore.Save(_document);
        }

        return CalendarSyncOutcome.Failure(error);
    }

    private void RebuildSnapshot()
    {
        var list = new List<IcsCalendarEvent>();
        foreach (CalDavSyncEntry entry in _document.Events.Values)
        {
            foreach (IcsCalendarEvent parsed in IcsCalendarReader.ReadAll(entry.Raw))
            {
                list.Add(parsed);
            }
        }

        _events = list.OrderBy(item => item.StartsAt).ToList();
    }

    private static string UidFromHref(string href)
    {
        string name = href.TrimEnd('/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        name = Uri.UnescapeDataString(name);
        return name.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ? name[..^4] : string.Empty;
    }

    internal static string NewUid() => "deskbox-" + Guid.NewGuid().ToString("N")[..12];

    internal static string WrapCalendar(string block) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//DeskBox//calendar//CN\r\nCALSCALE:GREGORIAN\r\n"
        + block.Replace("\r\n", "\n").Replace("\n", "\r\n").TrimEnd('\r', '\n')
        + "\r\nEND:VCALENDAR\r\n";

    internal static string BuildNewBlock(CalDavPendingEdit edit)
    {
        bool allDay = edit.IsAllDay ?? false;
        DateTimeOffset start = edit.StartsAt ?? DateTimeOffset.Now;
        DateTimeOffset end = edit.EndsAt ?? start.AddHours(1);
        if (allDay && end.Date <= start.Date)
        {
            end = start.Date.AddDays(1);
        }

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            "BEGIN:VEVENT",
            "UID:" + edit.Uid,
            "DTSTAMP:" + stamp,
            allDay
                ? "DTSTART;VALUE=DATE:" + start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : "DTSTART:" + start.ToLocalTime().ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture),
            allDay
                ? "DTEND;VALUE=DATE:" + end.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : "DTEND:" + end.ToLocalTime().ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture),
            "SUMMARY:" + IcsCalendarReader.Escape(edit.Summary),
            "SEQUENCE:0",
            "STATUS:CONFIRMED"
        };

        if (!string.IsNullOrEmpty(edit.Description))
        {
            lines.Insert(6, "DESCRIPTION:" + IcsCalendarReader.Escape(edit.Description));
        }

        if (!string.IsNullOrEmpty(edit.Location))
        {
            lines.Insert(lines.Count - 2, "LOCATION:" + IcsCalendarReader.Escape(edit.Location));
        }

        lines.Add("END:VEVENT");
        return string.Join("\r\n", lines.Select(IcsEventPatcher.Fold));
    }
}
