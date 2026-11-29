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
    /// previous session that died with the icons hidden can never strand the user: the icons are
    /// forced visible first, then the user's saved preference is re-applied on a short retry
    /// ladder (Explorer's list view does not exist yet this early in boot).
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

        if (ReadPersistedHidden())
        {
            SchedulePersistedHide();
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
            PersistHidden(targetHidden);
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
            // Deliberately does NOT touch the saved preference: this runs on process exit as a
            // safety net, and the user's "keep them hidden" choice must survive the restart.
            App.Log("[DesktopIcons] Native desktop icons restored.");
        }
    }

    private static string PreferenceFilePath
    {
        get
        {
            // This is read from a module initializer, before the data-path service has
            // resolved its root. Falling back to the documented non-Store location keeps the
            // saved choice working instead of silently reading a path that throws.
            string dataRoot;
            try
            {
                dataRoot = DeskBoxDataPathService.Current.RootPath;
            }
            catch
            {
                dataRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DeskBox",
                    "data");
            }

            return Path.Combine(dataRoot, "desktop-icons-hidden.txt");
        }
    }

    /// <summary>
    /// Saved preference. A plain marker file (not settings.json) because this runs from a module
    /// initializer, before SettingsService exists.
    /// </summary>
    private static bool ReadPersistedHidden()
    {
        try
        {
            string path = PreferenceFilePath;
            return File.Exists(path) &&
                   File.ReadAllText(path).Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void PersistHidden(bool hidden)
    {
        try
        {
            string path = PreferenceFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, hidden ? "hidden" : "visible");
        }
        catch
        {
            // Preference persistence must never break the toggle itself.
        }
    }

    /// <summary>
    /// Re-applies the saved "icons hidden" mode once Explorer's desktop list view exists.
    /// Bounded retries only; if the shell never comes up, the icons simply stay visible.
    /// </summary>
    private static void SchedulePersistedHide()
    {
        _ = Task.Run(async () =>
        {
            for (int attempt = 1; attempt <= 8; attempt++)
            {
                await Task.Delay(300 * attempt).ConfigureAwait(false);

                lock (Gate)
                {
                    if (s_hiddenByDeskBox)
                    {
                        return;
                    }

                    s_hiddenByDeskBox = true;
                }

                if (TryApply(targetHidden: true))
                {
                    App.Log("[DesktopIcons] Re-applied saved hidden state at startup.");
                    return;
                }
            }

            lock (Gate)
            {
                s_hiddenByDeskBox = false;
            }
        });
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
