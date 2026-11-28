using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Owns the "hide the native Windows desktop icons and let DeskBox draw the desktop" mode.
///
/// The mode is deliberately session scoped: nothing is persisted, every app start restores the
/// native icon surface, and shutdown restores it again. Hiding the shell's icon list view is an
/// Explorer-side state change, so a crash with the icons hidden would otherwise leave the user
/// with an empty desktop and no way back — the startup repair is what makes this safe.
/// </summary>
internal static class DesktopIconVisibilityService
{
    private const int VerificationAttempts = 3;
    private const int VerificationBaseDelayMs = 350;

    private static readonly object Gate = new();
    private static bool s_hiddenByDeskBox;

    /// <summary>True while DeskBox is the one hiding the native icon surface.</summary>
    internal static bool IsHiddenByDeskBox
    {
        get
        {
            lock (Gate)
            {
                return s_hiddenByDeskBox;
            }
        }
    }

    /// <summary>
    /// Flips the native desktop icon surface and returns the resulting hidden state. Returns the
    /// previous state unchanged when the desktop host cannot be located (Explorer not ready).
    /// </summary>
    internal static bool Toggle()
    {
        lock (Gate)
        {
            bool targetHidden = !s_hiddenByDeskBox;
            if (!TryApply(targetHidden))
            {
                App.Log("[DesktopIcons] Desktop icon host not available; toggle skipped.");
                return s_hiddenByDeskBox;
            }

            s_hiddenByDeskBox = targetHidden;
            App.Log($"[DesktopIcons] Native desktop icons hidden={targetHidden}.");
            ScheduleVerification(targetHidden);
            return s_hiddenByDeskBox;
        }
    }

    /// <summary>Restores the native icon surface. Safe to call at any time, including shutdown.</summary>
    internal static void Restore()
    {
        lock (Gate)
        {
            if (!s_hiddenByDeskBox)
            {
                return;
            }

            TryApply(targetHidden: false);
            s_hiddenByDeskBox = false;
            App.Log("[DesktopIcons] Native desktop icons restored.");
        }
    }

    /// <summary>
    /// Startup self-heal: unconditionally make the native icons visible so a session that died
    /// while they were hidden can never strand the user on an empty desktop.
    /// </summary>
    internal static void EnsureVisibleOnStartup()
    {
        lock (Gate)
        {
            s_hiddenByDeskBox = false;
        }

        if (DesktopIconPositionInterop.TrySetDesktopIconsVisible(visible: true))
        {
            App.Log("[DesktopIcons] Startup repair ensured native desktop icons are visible.");
        }
    }

    private static bool TryApply(bool targetHidden) =>
        DesktopIconPositionInterop.TrySetDesktopIconsVisible(visible: !targetHidden);

    /// <summary>
    /// Explorer rebuilds the desktop view on refresh (theme change, display change, shell
    /// restart) and the new list view comes back visible. Re-assert the state a few times so the
    /// hidden mode survives those rebuilds without a polling loop.
    /// </summary>
    private static void ScheduleVerification(bool hidden)
    {
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < VerificationAttempts; i++)
            {
                await Task
                    .Delay(VerificationBaseDelayMs * (i + 1))
                    .ConfigureAwait(false);

                lock (Gate)
                {
                    if (s_hiddenByDeskBox != hidden)
                    {
                        return;
                    }
                }

                TryApply(hidden);
            }
        });
    }
}
