namespace DeskBox.Services.Calendar;

/// <summary>
/// Process-wide CalDAV calendar owner: one sync service, one poll timer.
///
/// Poll cadence is 30 minutes by product decision (the account owner edits mostly on the
/// phone/agent side, and every write from DeskBox is pushed immediately anyway). Actions
/// that need freshness — opening the day sheet, the tray "sync now" item — call
/// <see cref="RefreshAsync"/> instead of waiting for the timer.
/// </summary>
public static class CalDavCalendarRuntime
{
    private static readonly object Gate = new();
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(30);

    private static CalDavCalendarSyncService? _sync;
    private static Timer? _timer;
    private static int _started;

    /// <summary>Raised on the thread pool after a sync attempt finishes.</summary>
    public static event Action? Changed;

    public static CalDavCalendarSyncService? Current
    {
        get
        {
            EnsureStarted();
            return _sync;
        }
    }

    public static bool IsConfigured => new CalDavAccountStore().Load().IsConfigured;

    /// <summary>Idempotent: safe to call from startup and from the widget constructor.</summary>
    public static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                var store = new CalDavAccountStore();
                if (!store.Load().IsConfigured)
                {
                    App.Log("[CalDAV] 未配置日历账户，跳过启动");
                    return;
                }

                var sync = new CalDavCalendarSyncService(store, new CalendarSyncStateStore(), App.Log);
                sync.Changed += () => Changed?.Invoke();
                _sync = sync;

                // 启动后 5 秒首刷，避开启动高峰（与其它可选启动步骤一致）。
                _timer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(5), PollInterval);
                App.Log($"[CalDAV] 已启动，轮询间隔 {PollInterval.TotalMinutes:0} 分钟");
            }
            catch (Exception ex)
            {
                App.Log($"[CalDAV] 启动失败: {ex.Message}");
            }
        }
    }

    public static async Task<CalendarSyncOutcome> RefreshAsync()
    {
        CalDavCalendarSyncService? sync = _sync;
        if (sync is null)
        {
            return CalendarSyncOutcome.Failure("日历账户未配置");
        }

        try
        {
            CalendarSyncOutcome outcome = await sync.SyncAsync().ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                App.Log($"[CalDAV] 同步失败: {outcome.Error}");
            }
            else if (outcome.Pushed + outcome.Pulled + outcome.Conflicts + outcome.Deleted > 0)
            {
                App.Log(
                    $"[CalDAV] 同步完成: 推 {outcome.Pushed} 拉 {outcome.Pulled} " +
                    $"冲突 {outcome.Conflicts} 删 {outcome.Deleted}");
            }

            return outcome;
        }
        catch (Exception ex)
        {
            App.Log($"[CalDAV] 同步异常: {ex.Message}");
            return CalendarSyncOutcome.Failure(ex.Message);
        }
    }
}
