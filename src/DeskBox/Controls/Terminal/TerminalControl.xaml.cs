using System.Diagnostics;
using System.Text;
using DeskBox.Services.Terminal;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace DeskBox.Controls.Terminal;

/// <summary>
/// Hosts one WSL/Linux pseudo-console session and paints it as a fixed character grid.
///
/// Rendering strategy: every visible row is one absolutely positioned <see cref="TextBlock"/>
/// whose inlines are grouped by attribute, repainted from a coalesced DispatcherQueue callback.
/// That keeps the control dependency-free (no Win2D, no WebView2) which matters because DeskBox
/// ships as Native AOT and deliberately avoids both.
/// </summary>
public sealed partial class TerminalControl : UserControl
{
    private const string TerminalFontStack = "Cascadia Mono, Consolas, Courier New";
    private const double TerminalFontSize = 13.5;
    private const int CursorBlinkIntervalMs = 530;

    private static readonly SolidColorBrush DefaultForegroundBrush =
        new(Windows.UI.Color.FromArgb(0xFF, 0xE4, 0xEB, 0xE7));

    private readonly TerminalBuffer _buffer = new(columns: 100, rows: 30);
    private readonly List<TextBlock> _rowBlocks = [];

    private ConPtySession? _session;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _cursorTimer;
    private bool _renderQueued;
    private bool _cursorOn = true;
    private bool _suppressInputEcho;
    private bool _started;
    private double _cellWidth = 8;
    private double _cellHeight = 17;
    private string? _distro;

    public TerminalControl()
    {
        InitializeComponent();

        ScreenCanvas.SizeChanged += OnScreenCanvasSizeChanged;
        ScreenCanvas.PointerPressed += OnScreenCanvasPointerPressed;
        InputCatcher.KeyDown += OnInputKeyDown;
        InputCatcher.TextChanged += OnInputTextChanged;
        ClearButton.Click += OnClearClicked;
        RestartButton.Click += OnRestartClicked;
        Unloaded += OnTerminalUnloaded;

        _buffer.Changed += OnBufferChanged;
        _buffer.TitleChanged += OnTerminalTitleChanged;
    }

    /// <summary>Starts the session once; safe to call from a Loaded handler.</summary>
    public async Task StartAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        MeasureCellMetrics();
        await StartSessionAsync().ConfigureAwait(true);
    }

    private async Task StartSessionAsync()
    {
        StatusText.Text = "正在启动 WSL…";
        StatusText.Visibility = Visibility.Visible;

        _distro ??= await Task.Run(ResolveDefaultDistroAsync).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(_distro))
        {
            StatusText.Text = "没有检测到 WSL 发行版。先运行 wsl --install，再点「重启」。";
            return;
        }

        TitleText.Text = $"{_distro} · WSL";

        try
        {
            UpdateGridSize(force: true);
            string commandLine = $@"wsl.exe -d ""{_distro}"" --cd ~";
            _session = ConPtySession.Start(
                commandLine,
                (short)_buffer.Columns,
                (short)_buffer.Rows);
            _session.OutputReceived += OnSessionOutput;
            _session.Exited += OnSessionExited;
            StatusText.Visibility = Visibility.Collapsed;

            EnsureCursorTimer();
            RenderNow();
            FocusInput();
        }
        catch (Exception ex)
        {
            App.Log($"[Terminal] Session start failed: {ex}");
            StatusText.Text = $"启动失败：{ex.Message}";
            StatusText.Visibility = Visibility.Visible;
            _session = null;
        }
    }

    private static Task<string?> ResolveDefaultDistroAsync()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "-l -q",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // wsl.exe writes its console output as UTF-16LE, not UTF-8.
                StandardOutputEncoding = Encoding.Unicode
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return Task.FromResult<string?>(null);
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(4000);

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim().Trim('\0', '\r', ' ');
                if (line.Length > 0)
                {
                    return Task.FromResult<string?>(line);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Terminal] wsl.exe probe failed: {ex.Message}");
        }

        return Task.FromResult<string?>(null);
    }

    private void OnSessionOutput(byte[] chunk) => _buffer.Write(chunk);

    private void OnSessionExited(int exitCode)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            StatusText.Text = exitCode == 0
                ? "会话已结束。点「重启」再开一个。"
                : $"会话结束（exit {exitCode}）。点「重启」再开一个。";
            StatusText.Visibility = Visibility.Visible;
        });
    }

    private void OnTerminalTitleChanged(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(() => TitleText.Text = title);
    }

    /// <summary>
    /// Coalesces output bursts into one repaint per UI dispatch so a build log streaming
    /// thousands of bytes does not queue thousands of layout passes.
    /// </summary>
    private void OnBufferChanged()
    {
        if (_renderQueued)
        {
            return;
        }

        _renderQueued = true;
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            _renderQueued = false;
            RenderNow();
        });
    }

    private void EnsureCursorTimer()
    {
        if (_cursorTimer is not null)
        {
            _cursorTimer.Start();
            return;
        }

        _cursorTimer = DispatcherQueue.CreateTimer();
        _cursorTimer.Interval = TimeSpan.FromMilliseconds(CursorBlinkIntervalMs);
        _cursorTimer.Tick += (_, _) =>
        {
            _cursorOn = !_cursorOn;
            UpdateCursorVisual();
        };
        _cursorTimer.Start();
    }

    private void MeasureCellMetrics()
    {
        var widthProbe = new TextBlock
        {
            Text = "MMMMMMMMMM",
            FontFamily = new FontFamily(TerminalFontStack),
            FontSize = TerminalFontSize
        };
        widthProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (widthProbe.DesiredSize.Width > 0)
        {
            _cellWidth = Math.Max(4, widthProbe.DesiredSize.Width / 10.0);
        }

        var heightProbe = new TextBlock
        {
            Text = "Mg",
            FontFamily = new FontFamily(TerminalFontStack),
            FontSize = TerminalFontSize
        };
        heightProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (heightProbe.DesiredSize.Height > 0)
        {
            _cellHeight = Math.Max(8, heightProbe.DesiredSize.Height);
        }
    }

    private void OnScreenCanvasSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateGridSize(force: false);

    private void UpdateGridSize(bool force)
    {
        double width = ScreenCanvas.ActualWidth;
        double height = ScreenCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        int columns = (int)Math.Floor(width / _cellWidth);
        int rows = (int)Math.Floor(height / _cellHeight);
        if (!force && columns == _buffer.Columns && rows == _buffer.Rows)
        {
            return;
        }

        _buffer.Resize(columns, rows);
        _session?.Resize((short)_buffer.Columns, (short)_buffer.Rows);
        RenderNow();
    }

    private void RenderNow()
    {
        IReadOnlyList<TerminalCell[]> lines = _buffer.VisibleLines;
        while (_rowBlocks.Count < lines.Count)
        {
            var block = new TextBlock
            {
                FontFamily = new FontFamily(TerminalFontStack),
                FontSize = TerminalFontSize,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.NoWrap,
                Foreground = DefaultForegroundBrush
            };
            _rowBlocks.Add(block);
            ScreenCanvas.Children.Insert(ScreenCanvas.Children.Count - 2, block);
        }

        for (int y = 0; y < lines.Count; y++)
        {
            TextBlock block = _rowBlocks[y];
            Canvas.SetLeft(block, 0);
            Canvas.SetTop(block, y * _cellHeight);
            block.Inlines.Clear();
            AppendRowInlines(block, lines[y]);
        }

        UpdateCursorVisual();

        double cursorLeft = _buffer.CursorX * _cellWidth;
        double cursorTop = _buffer.CursorY * _cellHeight;
        Canvas.SetLeft(CursorRect, cursorLeft);
        Canvas.SetTop(CursorRect, cursorTop);
        Canvas.SetLeft(InputCatcher, cursorLeft);
        Canvas.SetTop(InputCatcher, cursorTop);
    }

    private void AppendRowInlines(TextBlock block, TerminalCell[] line)
    {
        int end = line.Length;
        while (end > 0 && line[end - 1].Character == ' ' && line[end - 1].EffectiveBackground.IsDefault)
        {
            end--;
        }

        var runText = new StringBuilder(32);
        TerminalColor? runForeground = null;
        bool runBold = false;
        bool runItalic = false;
        bool runUnderline = false;

        void Flush()
        {
            if (runText.Length == 0 || runForeground is not { } foreground)
            {
                runText.Clear();
                return;
            }

            var run = new Run
            {
                Text = runText.ToString(),
                Foreground = new SolidColorBrush(
                    Windows.UI.Color.FromArgb(0xFF, foreground.Red, foreground.Green, foreground.Blue)),
                FontWeight = runBold
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal
            };
            if (runItalic)
            {
                run.FontStyle = Windows.UI.Text.FontStyle.Italic;
            }

            if (runUnderline)
            {
                run.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
            }

            block.Inlines.Add(run);
            runText.Clear();
        }

        for (int x = 0; x < end; x++)
        {
            TerminalCell cell = line[x];
            TerminalColor foreground = cell.EffectiveForeground;
            if (runForeground is null ||
                runForeground.Value != foreground ||
                runBold != cell.Bold ||
                runItalic != cell.Italic ||
                runUnderline != cell.Underline)
            {
                Flush();
                runForeground = foreground;
                runBold = cell.Bold;
                runItalic = cell.Italic;
                runUnderline = cell.Underline;
            }

            runText.Append(cell.Character == '\0' ? ' ' : cell.Character);
        }

        Flush();
    }

    private void UpdateCursorVisual()
    {
        if (!_buffer.CursorVisible || !_cursorOn)
        {
            CursorRect.Visibility = Visibility.Collapsed;
            return;
        }

        CursorRect.Visibility = Visibility.Visible;
        CursorRect.Width = Math.Max(2, _cellWidth);
        CursorRect.Height = Math.Max(4, _cellHeight - 2);
    }

    private void OnScreenCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        FocusInput();
        e.Handled = true;
    }

    private void FocusInput()
    {
        InputCatcher.Focus(FocusState.Programmatic);
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressInputEcho)
        {
            return;
        }

        string text = InputCatcher.Text;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _suppressInputEcho = true;
        try
        {
            InputCatcher.Text = string.Empty;
        }
        finally
        {
            _suppressInputEcho = false;
        }

        _ = SendTextAsync(text);
    }

    private void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool control = IsControlDown();

        switch (e.Key)
        {
            case VirtualKey.Enter:
                _ = SendTextAsync("\r");
                e.Handled = true;
                return;
            case VirtualKey.Back:
                _ = SendTextAsync("\x7f");
                e.Handled = true;
                return;
            case VirtualKey.Tab:
                _ = SendTextAsync("\t");
                e.Handled = true;
                return;
            case VirtualKey.Escape:
                _ = SendTextAsync("\x1b");
                e.Handled = true;
                return;
            case VirtualKey.Up:
                _ = SendTextAsync("\x1b[A");
                e.Handled = true;
                return;
            case VirtualKey.Down:
                _ = SendTextAsync("\x1b[B");
                e.Handled = true;
                return;
            case VirtualKey.Right:
                _ = SendTextAsync("\x1b[C");
                e.Handled = true;
                return;
            case VirtualKey.Left:
                _ = SendTextAsync("\x1b[D");
                e.Handled = true;
                return;
            case VirtualKey.Home:
                _ = SendTextAsync("\x1b[H");
                e.Handled = true;
                return;
            case VirtualKey.End:
                _ = SendTextAsync("\x1b[F");
                e.Handled = true;
                return;
            case VirtualKey.Delete:
                _ = SendTextAsync("\x1b[3~");
                e.Handled = true;
                return;
            case VirtualKey.PageUp:
                _ = SendTextAsync("\x1b[5~");
                e.Handled = true;
                return;
            case VirtualKey.PageDown:
                _ = SendTextAsync("\x1b[6~");
                e.Handled = true;
                return;
        }

        if (!control)
        {
            return;
        }

        if (e.Key == VirtualKey.V)
        {
            _ = PasteFromClipboardAsync();
            e.Handled = true;
            return;
        }

        if (e.Key is >= VirtualKey.A and <= VirtualKey.Z)
        {
            char controlCode = (char)(e.Key - VirtualKey.A + 1);
            _ = SendTextAsync(controlCode.ToString());
            e.Handled = true;
        }
    }

    private static bool IsControlDown()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    private async Task PasteFromClipboardAsync()
    {
        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
            {
                return;
            }

            string text = await content.GetTextAsync();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (_buffer.BracketedPaste)
            {
                await SendTextAsync("\x1b[200~");
                await SendTextAsync(text);
                await SendTextAsync("\x1b[201~");
            }
            else
            {
                await SendTextAsync(text.Replace("\r\n", "\r"));
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Terminal] Paste failed: {ex.Message}");
        }
    }

    private async Task SendTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _cursorOn = true;
        UpdateCursorVisual();

        ConPtySession? session = _session;
        if (session is null)
        {
            return;
        }

        try
        {
            await session.WriteAsync(Encoding.UTF8.GetBytes(text)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            App.Log($"[Terminal] Send failed: {ex.Message}");
        }
    }

    private async void OnClearClicked(object sender, RoutedEventArgs e)
    {
        await SendTextAsync("clear\r");
        FocusInput();
    }

    private async void OnRestartClicked(object sender, RoutedEventArgs e) => await RestartSessionAsync();

    private async Task RestartSessionAsync()
    {
        ConPtySession? previous = _session;
        _session = null;
        if (previous is not null)
        {
            previous.OutputReceived -= OnSessionOutput;
            previous.Exited -= OnSessionExited;
            try
            {
                await previous.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                App.Log($"[Terminal] Session dispose failed: {ex.Message}");
            }
        }

        await StartSessionAsync().ConfigureAwait(true);
    }

    private async void OnTerminalUnloaded(object sender, RoutedEventArgs e)
    {
        _cursorTimer?.Stop();
        ConPtySession? session = _session;
        _session = null;
        if (session is not null)
        {
            session.OutputReceived -= OnSessionOutput;
            session.Exited -= OnSessionExited;
            try
            {
                await session.DisposeAsync().ConfigureAwait(true);
            }
            catch
            {
            }
        }
    }
}
