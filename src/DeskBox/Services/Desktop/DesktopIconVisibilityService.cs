using System.Runtime.CompilerServices;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Owns the "hide the native Windows desktop icons and let DeskBox draw the desktop" mode.
///
/// The mode is deliberately session scoped: nothing is persisted, every app start restores the
/// native icon surface, and shutdown restores it again. Hiding the shell's icon list view is an
/// Explorer-side state change, so a crash with the icons hidden would otherwise leave the user
/// with an empty desktop and no way back — the startup repair is what makes this safe.
///
/// Both hooks live here instead of App.xaml.cs on purpose: that file is pinned by the
/// architecture guardrails (FrozenMegaSourceFiles), and this feature does not justify growing it.
/// </summary>
internal static class DesktopIconVisibilityService
{
    private const int VerificationAttempts = 3;
    private const int VerificationBaseDelayMs = 350;

    private static readonly object Gate = new();
    private static bool s_hiddenByDeskBox;
    private static int s_exitHookInstalled;

    /// <summary>
    /// Startup repair. Runs before application code while the assembly module initializes, so a
    /// previous session that died with the icons hidden can never strand the user.
    /// </summary>
    [ModuleInitializer]
    internal static void InstallStartupRepair()
    {
        try
        {
            _ = DesktopIconPositionInterop.TrySetDesktopIconsVisible(visible: true);
        }
        catch
        {
            // Never let a shell probe break process start-up.
        }
    }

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
        EnsureExitHook();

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
    /// Restores the hidden state on process exit. Installed lazily on the first toggle so the
    /// handler only exists in sessions that actually changed the desktop, and never depends on
    /// the shutdown path in App.xaml.cs reaching this code.
    /// </summary>
    private static void EnsureExitHook()
    {
        if (Interlocked.Exchange(ref s_exitHookInstalled, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            try
            {
                Restore();
            }
            catch
            {
                // Process exit must never fail because of a shell probe.
            }
        };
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
