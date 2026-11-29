using System.Runtime.CompilerServices;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Type-to-search on the bare desktop: while the shell desktop owns the foreground,
/// a printable keystroke opens the search popup with that character already typed.
///
/// Scope is deliberately narrow. The hook only fires when <c>GetForegroundWindow()</c>
/// is the shell desktop itself (Progman/WorkerW), no Ctrl/Alt/Win is held, and the key
/// is not injected. Anything else — a browser, an editor, an IME, a synthetic key —
/// falls straight through to <c>CallNextHookEx</c>, so nothing can leak into the search
/// box while another application owns the keyboard.
///
/// The first captured character is swallowed (the popup is not on screen yet, so it
/// would otherwise go to the desktop) and pre-filled; keys pressed within
/// <see cref="HandoffWindowMs"/> afterwards are passed through, because by then the
/// popup owns the foreground and receives them natively.
/// </summary>
internal static class DesktopTypingCaptureService
{
    private const int HandoffWindowMs = 400;

    private const uint VkShift = 0x10;
    private const uint VkControl = 0x11;
    private const uint VkMenu = 0x12;
    private const uint VkLeftWindows = 0x5B;
    private const uint VkRightWindows = 0x5C;

    private static readonly object Gate = new();
    private static Win32Helper.LowLevelKeyboardProc? s_proc;
    private static IntPtr s_hook = IntPtr.Zero;
    private static Thread? s_thread;
    private static volatile bool s_started;
    private static long s_handoffUntilTick;

    /// <summary>
    /// Installed while the assembly module initializes so the hook exists before the user
    /// can type at the desktop. Callbacks bail out until <see cref="App.Current"/> and its
    /// dispatcher queue are available.
    /// </summary>
    [ModuleInitializer]
    internal static void InstallOnStartup() => Start();

    internal static void Start()
    {
        lock (Gate)
        {
            if (s_started)
            {
                return;
            }

            s_started = true;
            s_proc = HookProc;
            var ready = new ManualResetEventSlim(false);
            s_thread = new Thread(() => HookThreadMain(ready))
            {
                IsBackground = true,
                Name = "DeskBox.DesktopTypingCapture"
            };
            s_thread.Start();
            // Short wait only: this runs inside a module initializer, so it must never
            // dominate start-up. A failed install just logs and falls back to no capture.
            ready.Wait(TimeSpan.FromMilliseconds(250));
        }

        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Stop();
    }

    internal static void Stop()
    {
        IntPtr hook;
        lock (Gate)
        {
            hook = s_hook;
            s_hook = IntPtr.Zero;
        }

        if (hook != IntPtr.Zero)
        {
            try
            {
                _ = Win32Helper.UnhookWindowsHookEx(hook);
            }
            catch
            {
                // Process exit must never fail because of a hook teardown.
            }
        }
    }

    private static void HookThreadMain(ManualResetEventSlim ready)
    {
        try
        {
            _ = Win32Helper.PeekMessage(out _, IntPtr.Zero, 0, 0, Win32Helper.PM_NOREMOVE);
            IntPtr hook = Win32Helper.SetWindowsHookEx(
                Win32Helper.WH_KEYBOARD_LL,
                s_proc!,
                Win32Helper.GetModuleHandle(null),
                0);

            lock (Gate)
            {
                s_hook = hook;
            }

            ready.Set();
            if (hook == IntPtr.Zero)
            {
                App.Log("[DesktopTyping] Low-level keyboard hook installation failed.");
                return;
            }

            while (Win32Helper.GetMessage(out Win32Helper.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                Win32Helper.TranslateMessage(in msg);
                Win32Helper.DispatchMessage(in msg);
            }
        }
        catch (Exception ex)
        {
            ready.Set();
            App.Log($"[DesktopTyping] Hook thread aborted: {ex.GetType().Name}");
        }
    }

    private static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 &&
                wParam == (IntPtr)Win32Helper.WM_KEYDOWN &&
                TryCapture(lParam))
            {
                return (IntPtr)1;
            }
        }
        catch
        {
            // A hook callback must never let an exception escape into the input pipeline.
        }

        return Win32Helper.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static unsafe bool TryCapture(IntPtr lParam)
    {
        ref readonly Win32Helper.KBDLLHOOKSTRUCT data = ref *(Win32Helper.KBDLLHOOKSTRUCT*)lParam;
        if ((data.flags & Win32Helper.LLKHF_INJECTED) != 0)
        {
            return false;
        }

        if (!IsShellDesktopForeground())
        {
            return false;
        }

        if (IsAnyModifierDown())
        {
            return false;
        }

        bool shift = IsDown(VkShift);
        char? character = MapPrintableKey(data.vkCode, shift);
        if (character is null)
        {
            return false;
        }

        if (Environment.TickCount64 < Interlocked.Read(ref s_handoffUntilTick))
        {
            // The popup already owns the foreground for this burst; let it type natively.
            return false;
        }

        if (App.Current is not App app || app.UiDispatcherQueue is not { } queue)
        {
            return false;
        }

        Interlocked.Exchange(ref s_handoffUntilTick, Environment.TickCount64 + HandoffWindowMs);
        string text = character.Value.ToString();
        queue.TryEnqueue(() => app.OpenSearchPopupWithQuery(text));
        App.Log($"[DesktopTyping] Captured '{text}' with the shell desktop in the foreground.");
        return true;
    }

    private static bool IsShellDesktopForeground()
    {
        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        Span<char> buffer = stackalloc char[64];
        int length = Win32Helper.GetClassName(foreground, buffer);
        if (length <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> className = buffer[..length];
        return className.SequenceEqual("Progman") || className.SequenceEqual("WorkerW");
    }

    private static bool IsAnyModifierDown() =>
        IsDown(VkControl) ||
        IsDown(VkMenu) ||
        IsDown(VkLeftWindows) ||
        IsDown(VkRightWindows);

    private static bool IsDown(uint virtualKey) => Win32Helper.IsKeyDown((int)virtualKey);

    /// <summary>
    /// US-layout printable mapping. Deliberately covers letters, digits, space and the two
    /// punctuation keys people type into a search box; everything else (function keys,
    /// navigation, IME composition) falls through untouched.
    /// </summary>
    private static char? MapPrintableKey(uint virtualKey, bool shift)
    {
        if (virtualKey >= 0x41 && virtualKey <= 0x5A)
        {
            char letter = (char)('a' + (virtualKey - 0x41));
            return shift ? char.ToUpperInvariant(letter) : letter;
        }

        if (virtualKey >= 0x30 && virtualKey <= 0x39)
        {
            return (char)('0' + (virtualKey - 0x30));
        }

        return virtualKey switch
        {
            0x20 => ' ',
            0xBB => shift ? '+' : '=',
            0xBC => shift ? '<' : ',',
            0xBD => shift ? '_' : '-',
            0xBE => shift ? '>' : '.',
            _ => null
        };
    }
}
