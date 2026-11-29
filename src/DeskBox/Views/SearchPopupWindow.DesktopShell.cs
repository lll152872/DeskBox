using Microsoft.UI.Dispatching;

namespace DeskBox.Views;

/// <summary>
/// Popup dismissal robustness and the shell desktop-icon affordance.
///
/// Kept in its own part file because <c>SearchPopupWindow.xaml.cs</c> sits at the
/// anti-mud line ceiling: it is already one of the largest window sources in the
/// repo, and the guardrail test forbids growing it further.
/// </summary>
public sealed partial class SearchPopupWindow
{
    private const uint WmKeyDown = 0x0100;
    private const uint WmSysKeyDown = 0x0104;
    private const int VkEscape = 0x1B;

    /// <summary>
    /// Grace window for the routed ESC path. The popup HWND can hold Windows keyboard
    /// focus while no XAML element owns it (fast Alt+D re-toggle racing the hide
    /// storyboard). Routed KeyDown never runs in that state, so the Win32 fallback is
    /// the only dismissal path left; it stays silent whenever the routed handlers
    /// marked the same keystroke.
    /// </summary>
    private const int EscapeRoutedGraceMs = 300;

    private long _lastRoutedEscapeTick;
    private int _escapeFallbackPending;

    /// <summary>
    /// Called from the window subclass for WM_KEYDOWN / WM_SYSKEYDOWN. Arms at most one
    /// deferred ESC fallback per burst; the deferred pass decides whether dismissal is
    /// actually warranted.
    /// </summary>
    private void TryArmEscapeFallback(int virtualKey)
    {
        if (virtualKey != VkEscape ||
            !IsPopupVisible ||
            _isWindowClosed ||
            Interlocked.Exchange(ref _escapeFallbackPending, 1) != 0)
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, RunEscapeFallback);
    }

    /// <summary>
    /// Last-resort ESC dismissal. Runs one dispatcher tick after the Win32 key message,
    /// so a healthy routed KeyDown has already refreshed <see cref="_lastRoutedEscapeTick"/>.
    /// Only dismisses when no routed handler consumed the key and no layered surface
    /// (flyout, folder overlay, rename editor, edit mode, multi-selection) owns the
    /// dismissal.
    /// </summary>
    private void RunEscapeFallback()
    {
        Interlocked.Exchange(ref _escapeFallbackPending, 0);

        if (!IsPopupVisible || _isWindowClosed)
        {
            return;
        }

        if (Environment.TickCount64 - Interlocked.Read(ref _lastRoutedEscapeTick) < EscapeRoutedGraceMs)
        {
            return;
        }

        if (HasOpenModalOrContextPopup() ||
            RecommendationOverlays.IsAnyOverlayOpen ||
            RecommendationOverlays.IsEditingFolderTitle ||
            RecommendedAppsGrid.IsEditMode ||
            _multiSelectedItems.Count > 0)
        {
            return;
        }

        App.Log("[Search] ESC fallback dismissing popup; routed key path did not run.");
        HidePopup();
    }

    /// <summary>Marks that a routed handler consumed the current ESC, muting the fallback.</summary>
    private void MarkRoutedEscapeHandled()
    {
        Interlocked.Exchange(ref _lastRoutedEscapeTick, Environment.TickCount64);
    }

    /// <summary>Schedules the post-show keyboard ownership re-check.</summary>
    private void ReassertPopupKeyboardFocusAfterShow()
    {
        _ = DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Low,
            EnsurePopupOwnsKeyboardFocus);
    }

    /// <summary>
    /// Re-checks keyboard ownership right after a show. Fast Alt+D re-toggle can leave the
    /// popup visible and in front while the XAML focus island owns no element, so the first
    /// keystroke (usually ESC) is routed nowhere.
    /// </summary>
    private void EnsurePopupOwnsKeyboardFocus()
    {
        if (!IsPopupVisible || _isWindowClosed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (Platform.Win32Helper.GetForegroundWindow() == _hwnd)
        {
            Helpers.TransientInputFocusGuard.FocusContentIsland(_hwnd);
            return;
        }

        App.Log("[Search] Popup did not own the foreground after show; re-activating.");
        Helpers.TransientInputFocusGuard.ActivateWindowAndFocusIsland(this, _hwnd);
        _ = TryFocusSearchTextBoxForInput();
    }

    /// <summary>
    /// Home-surface affordance for the shell desktop icon toggle. The same command already
    /// exists as a search action ("hide/show desktop icons"), but it is only reachable after
    /// typing a keyword — users who just want the native icons gone never found it.
    /// </summary>
    private void ToggleDesktopIconsButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        _ = Services.DesktopIconVisibilityService.Toggle();
        SyncToggleDesktopIconsButtonVisuals();
    }

    private void SyncToggleDesktopIconsButtonVisuals()
    {
        bool hidden = Services.DesktopIconVisibilityService.IsHiddenByDeskBox;
        string label = _localizationService.T("Search.Action.ToggleDesktopIcons");
        ToggleDesktopIconsLabel.Text = label;
        ToggleDesktopIconsIcon.Glyph = hidden ? "\uED1A" : "\uE7F4";
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(ToggleDesktopIconsButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ToggleDesktopIconsButton, label);
    }

    /// <summary>
    /// Appends a character typed at the desktop to the live query. Separate from
    /// ShowPopupWithQuery on purpose: pre-filling before the first show makes the height
    /// solver measure an empty result list and settle at search-row height (56px), so the
    /// popup appears as an almost invisible strip. Showing first and typing after keeps
    /// the normal recommendation-height entrance.
    /// </summary>
    internal void AppendDesktopTypedCharacter(char character)
    {
        if (!IsPopupVisible || _isWindowClosed)
        {
            return;
        }

        string current = SearchTextBox.Text ?? string.Empty;
        _suppressScopeLatchTextChange = true;
        try
        {
            SearchTextBox.Text = current + character;
        }
        finally
        {
            _suppressScopeLatchTextChange = false;
        }

        SearchTextBox.SelectionStart = SearchTextBox.Text.Length;
        SearchTextBox.SelectionLength = 0;
        TryLatchInlineScopeFromInput(SearchTextBox.Text);
        _viewModel.Query = GetEffectivePopupQuery();
        UpdatePanelVisibility();

        // Results arrive asynchronously; re-measure once they land so the window grows
        // with the list instead of staying at the pre-result height.
        _ = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (IsPopupVisible && !_isWindowClosed)
                {
                    UpdatePopupDynamicBounds(forceWhenOpening: true);
                }
            });
    }
}
