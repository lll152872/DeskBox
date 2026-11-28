using System.Text;

namespace DeskBox.Services.Terminal;

/// <summary>Colour model for one cell: a default slot, an indexed palette entry, or true colour.</summary>
internal readonly record struct TerminalColor(byte Red, byte Green, byte Blue, bool IsDefault)
{
    public static TerminalColor Default { get; } = new(0, 0, 0, true);

    public static TerminalColor FromIndex(byte index) => index switch
    {
        0 => Rgb(0x1a, 0x1a, 0x1e),
        1 => Rgb(0xe0, 0x8a, 0x7c),
        2 => Rgb(0x7f, 0xc9, 0x8a),
        3 => Rgb(0xf0, 0xc4, 0x6b),
        4 => Rgb(0x7a, 0x9b, 0xe0),
        5 => Rgb(0xa8, 0x8a, 0xc8),
        6 => Rgb(0x6f, 0xb8, 0xba),
        7 => Rgb(0xa8, 0xa8, 0xb4),
        8 => Rgb(0x4a, 0x4a, 0x52),
        9 => Rgb(0xf0, 0xa0, 0x93),
        10 => Rgb(0x7f, 0xc9, 0x8a),
        11 => Rgb(0xf0, 0xc4, 0x6b),
        12 => Rgb(0x8f, 0xb0, 0xf0),
        13 => Rgb(0xb8, 0x9a, 0xd8),
        14 => Rgb(0x8f, 0xd0, 0xd2),
        15 => Rgb(0xf2, 0xf2, 0xf4),
        _ => Rgb((byte)(index * 8), (byte)(index * 8), (byte)(index * 8))
    };

    public static TerminalColor Rgb(byte red, byte green, byte blue) => new(red, green, blue, false);
}

/// <summary>One character cell: the glyph, its colours and the SGR attribute flags.</summary>
internal struct TerminalCell
{
    public char Character;
    public TerminalColor Foreground;
    public TerminalColor Background;
    public bool Bold;
    public bool Italic;
    public bool Underline;
    public bool Reverse;

    public static TerminalCell Blank(TerminalColor foreground, TerminalColor background) => new()
    {
        Character = ' ',
        Foreground = foreground,
        Background = background
    };

    public void Reset(TerminalColor foreground, TerminalColor background)
    {
        Character = ' ';
        Foreground = foreground;
        Background = background;
        Bold = false;
        Italic = false;
        Underline = false;
        Reverse = false;
    }

    public readonly TerminalColor EffectiveForeground => Reverse ? Background : Foreground;

    public readonly TerminalColor EffectiveBackground => Reverse ? Foreground : Background;
}

/// <summary>
/// A VT100/xterm-compatible screen buffer driven by the byte stream coming out of ConPTY.
/// Covers the sequences a Linux shell actually emits (<c>bash</c>, <c>git</c>, <c>vim</c>,
/// <c>htop</c>): C0 controls, CSI cursor/erase/insert/delete, SGR 16/256/true colour, scroll
/// regions, alternate screen and the private modes that change how input is interpreted.
/// </summary>
internal sealed class TerminalBuffer
{
    private readonly List<TerminalCell[]> _scrollback = [];
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly char[] _decodeBuffer = new char[4];

    private TerminalCell[][] _lines;
    private TerminalCell[][]? _alternateLines;
    private int _cursorX;
    private int _cursorY;
    private int _savedCursorX;
    private int _savedCursorY;
    private int _scrollTop;
    private int _scrollBottom;
    private bool _wrapPending;
    private bool _usingAlternateScreen;

    private readonly List<int> _parameters = new(8);
    private readonly StringBuilder _stringBuilder = new(16);
    private ParserState _state = ParserState.Ground;
    private char _sequencePrefix;

    public TerminalBuffer(int columns, int rows, int scrollbackLimit = 2000)
    {
        Columns = Math.Max(20, columns);
        Rows = Math.Max(5, rows);
        ScrollbackLimit = Math.Max(0, scrollbackLimit);
        _lines = CreateLines(Rows);
        DefaultForeground = TerminalColor.Default;
        DefaultBackground = TerminalColor.Default;
        CurrentForeground = DefaultForeground;
        CurrentBackground = DefaultBackground;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        CursorVisible = true;
        AutoWrap = true;
        EnsureLineWidth();
    }

    private enum ParserState
    {
        Ground,
        Escape,
        CsiEntry,
        CsiParam,
        OscString
    }

    public int Columns { get; private set; }

    public int Rows { get; private set; }

    public int ScrollbackLimit { get; }

    public TerminalColor DefaultForeground { get; }

    public TerminalColor DefaultBackground { get; }

    public TerminalColor CurrentForeground { get; private set; }

    public TerminalColor CurrentBackground { get; private set; }

    public bool Bold { get; private set; }

    public bool Italic { get; private set; }

    public bool Underline { get; private set; }

    public bool Reverse { get; private set; }

    public bool CursorVisible { get; private set; }

    public bool AutoWrap { get; private set; }

    public bool BracketedPaste { get; private set; }

    public int CursorX => _cursorX;

    public int CursorY => _cursorY;

    public bool UsingAlternateScreen => _usingAlternateScreen;

    /// <summary>Raised whenever the visible content or cursor moved and a repaint is due.</summary>
    public event Action? Changed;

    /// <summary>Raised when the running program asks the host window to resize (never auto-applied).</summary>
    public event Action<int,int>? ResizeRequested;

    /// <summary>Raised for OSC 0/2 title updates.</summary>
    public event Action<string>? TitleChanged;

    public IReadOnlyList<TerminalCell[]> VisibleLines => _lines;

    public IReadOnlyList<TerminalCell[]> Scrollback => _scrollback;

    /// <summary>Feeds raw ConPTY bytes through the UTF-8 decoder and the VT state machine.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        int charCount = _decoder.GetChars(data, _decodeBuffer, flush: false);
        for (int i = 0; i < charCount; i++)
        {
            Process(_decodeBuffer[i]);
        }

        Changed?.Invoke();
    }

    public void Resize(int columns, int rows)
    {
        int safeColumns = Math.Max(20, columns);
        int safeRows = Math.Max(5, rows);
        if (safeColumns == Columns && safeRows == Rows)
        {
            return;
        }

        TerminalCell[][] resized = CreateLines(safeRows);
        int copyRows = Math.Min(Rows, safeRows);
        for (int y = 0; y < copyRows; y++)
        {
            int copyColumns = Math.Min(Columns, safeColumns);
            Array.Copy(_lines[y], resized[y], copyColumns);
        }

        if (_usingAlternateScreen && _alternateLines is not null)
        {
            _alternateLines = ResizePreserving(_alternateLines, safeColumns, safeRows);
        }

        _lines = resized;
        Columns = safeColumns;
        Rows = safeRows;
        _scrollTop = 0;
        _scrollBottom = safeRows - 1;
        _cursorX = Math.Min(_cursorX, safeColumns - 1);
        _cursorY = Math.Min(_cursorY, safeRows - 1);
        _wrapPending = false;
        Changed?.Invoke();
    }

    private static TerminalCell[][] ResizePreserving(TerminalCell[][] source, int columns, int rows)
    {
        TerminalCell[][] resized = CreateLines(rows);
        int copyRows = Math.Min(source.Length, rows);
        for (int y = 0; y < copyRows; y++)
        {
            int copyColumns = Math.Min(source[y].Length, columns);
            Array.Copy(source[y], resized[y], copyColumns);
        }

        return resized;
    }

    private static TerminalCell[][] CreateLines(int rows)
    {
        var lines = new TerminalCell[rows][];
        for (int y = 0; y < rows; y++)
        {
            lines[y] = new TerminalCell[0];
        }

        return lines;
    }

    private void EnsureLineWidth()
    {
        for (int y = 0; y < _lines.Length; y++)
        {
            if (_lines[y].Length != Columns)
            {
                var widened = new TerminalCell[Columns];
                int copy = Math.Min(_lines[y].Length, Columns);
                Array.Copy(_lines[y], widened, copy);
                for (int x = copy; x < Columns; x++)
                {
                    widened[x] = TerminalCell.Blank(CurrentForeground, CurrentBackground);
                }

                _lines[y] = widened;
            }
        }
    }

    private void Process(char value)
    {
        switch (_state)
        {
            case ParserState.Ground:
                ProcessGround(value);
                break;

            case ParserState.Escape:
                ProcessEscape(value);
                break;

            case ParserState.CsiEntry:
            case ParserState.CsiParam:
                ProcessCsi(value);
                break;

            case ParserState.OscString:
                if (value == '\a')
                {
                    CompleteOsc();
                }
                else if (value == '\x1b')
                {
                    CompleteOsc();
                    _state = ParserState.Escape;
                }
                else
                {
                    _stringBuilder.Append(value);
                }

                break;
        }
    }

    private void ProcessGround(char value)
    {
        switch (value)
        {
            case '\x1b':
                _parameters.Clear();
                _stringBuilder.Clear();
                _state = ParserState.Escape;
                return;

            case '\r':
                _cursorX = 0;
                _wrapPending = false;
                return;

            case '\n':
            case '\v':
            case '\f':
                LineFeed();
                return;

            case '\b':
                if (_cursorX > 0)
                {
                    _cursorX--;
                }

                _wrapPending = false;
                return;

            case '\t':
                AdvanceTab();
                return;

            case '\a':
                return;

            case '\0':
                return;
        }

        if (value < ' ')
        {
            return;
        }

        PutChar(value);
    }

    private void ProcessEscape(char value)
    {
        switch (value)
        {
            case '[':
                _state = ParserState.CsiEntry;
                _parameters.Clear();
                _sequencePrefix = '\0';
                return;

            case ']':
                _stringBuilder.Clear();
                _state = ParserState.OscString;
                return;

            case '(':
            case ')':
            case '*':
            case '+':
                // Character set selection: consumed and ignored (VT100 line drawing is not
                // needed for a shell running in UTF-8 mode).
                _state = ParserState.Ground;
                return;

            case '7':
                _savedCursorX = _cursorX;
                _savedCursorY = _cursorY;
                _state = ParserState.Ground;
                return;

            case '8':
                _cursorX = Math.Clamp(_savedCursorX, 0, Columns - 1);
                _cursorY = Math.Clamp(_savedCursorY, 0, Rows - 1);
                _state = ParserState.Ground;
                return;

            case 'D':
                LineFeed();
                _state = ParserState.Ground;
                return;

            case 'M':
                ReverseIndex();
                _state = ParserState.Ground;
                return;

            case 'E':
                _cursorX = 0;
                LineFeed();
                _state = ParserState.Ground;
                return;

            case 'c':
                Reset();
                _state = ParserState.Ground;
                return;

            case '\x1b':
                return;

            default:
                _state = ParserState.Ground;
                return;
        }
    }

    private void ProcessCsi(char value)
    {
        if (value >= '0' && value <= '9')
        {
            EnsureParameterSlot();
            _parameters[^1] = (_parameters[^1] * 10) + (value - '0');
            _state = ParserState.CsiParam;
            return;
        }

        if (value == ';' || value == ':')
        {
            _parameters.Add(0);
            _state = ParserState.CsiParam;
            return;
        }

        if (value is '?' or '>' or '!' or '=')
        {
            _sequencePrefix = value;
            _state = ParserState.CsiParam;
            return;
        }

        if (value is >= ' ' and <= '/')
        {
            // Intermediate bytes (e.g. "CSI ! p"): not needed, but must not be treated as final.
            _state = ParserState.CsiParam;
            return;
        }

        ExecuteCsi(value);
        _parameters.Clear();
        _sequencePrefix = '\0';
        _state = ParserState.Ground;
    }

    private void EnsureParameterSlot()
    {
        if (_parameters.Count == 0)
        {
            _parameters.Add(0);
        }
    }

    private void ExecuteCsi(char final)
    {
        int first = ParameterAt(0, 0);
        switch (final)
        {
            case 'A':
                MoveCursor(0, -Math.Max(1, first));
                break;
            case 'B':
                MoveCursor(0, Math.Max(1, first));
                break;
            case 'C':
                MoveCursor(Math.Max(1, first), 0);
                break;
            case 'D':
                MoveCursor(-Math.Max(1, first), 0);
                break;
            case 'E':
                MoveCursor(0, Math.Max(1, first));
                _cursorX = 0;
                break;
            case 'F':
                MoveCursor(0, -Math.Max(1, first));
                _cursorX = 0;
                break;
            case 'G':
            case '`':
                _cursorX = Math.Clamp(Math.Max(1, first) - 1, 0, Columns - 1);
                _wrapPending = false;
                break;
            case 'H':
            case 'f':
                _cursorY = Math.Clamp(Math.Max(1, ParameterAt(0, 1)) - 1, 0, Rows - 1);
                _cursorX = Math.Clamp(Math.Max(1, ParameterAt(1, 1)) - 1, 0, Columns - 1);
                _wrapPending = false;
                break;
            case 'd':
                _cursorY = Math.Clamp(Math.Max(1, first) - 1, 0, Rows - 1);
                _wrapPending = false;
                break;
            case 'J':
                EraseInDisplay(first);
                break;
            case 'K':
                EraseInLine(first);
                break;
            case 'L':
                InsertLines(Math.Max(1, first));
                break;
            case 'M':
                DeleteLines(Math.Max(1, first));
                break;
            case 'P':
                DeleteCharacters(Math.Max(1, first));
                break;
            case 'X':
                EraseCharacters(Math.Max(1, first));
                break;
            case '@':
                InsertCharacters(Math.Max(1, first));
                break;
            case 'S':
                ScrollUp(Math.Max(1, first));
                break;
            case 'T':
                ScrollDown(Math.Max(1, first));
                break;
            case 'r':
                _scrollTop = Math.Clamp(Math.Max(1, ParameterAt(0, 1)) - 1, 0, Rows - 1);
                _scrollBottom = Math.Clamp(Math.Max(1, ParameterAt(1, Rows)) - 1, _scrollTop, Rows - 1);
                _cursorX = 0;
                _cursorY = _scrollTop;
                break;
            case 'm':
                ApplySgr();
                break;
            case 'h':
                SetMode(enabled: true);
                break;
            case 'l':
                SetMode(enabled: false);
                break;
            case 's':
                _savedCursorX = _cursorX;
                _savedCursorY = _cursorY;
                break;
            case 'u':
                _cursorX = Math.Clamp(_savedCursorX, 0, Columns - 1);
                _cursorY = Math.Clamp(_savedCursorY, 0, Rows - 1);
                break;
            case 't':
                if (first == 8)
                {
                    ResizeRequested?.Invoke(ParameterAt(1, Columns), ParameterAt(2, Rows));
                }

                break;
        }
    }

    private int ParameterAt(int index, int fallback) =>
        index < _parameters.Count ? _parameters[index] : fallback;

    private void SetMode(bool enabled)
    {
        for (int i = 0; i < Math.Max(1, _parameters.Count); i++)
        {
            int mode = ParameterAt(i, 0);
            if (_sequencePrefix != '?')
            {
                continue;
            }

            switch (mode)
            {
                case 7:
                    AutoWrap = enabled;
                    break;
                case 25:
                    CursorVisible = enabled;
                    break;
                case 1049:
                case 47:
                case 1047:
                    SetAlternateScreen(enabled);
                    break;
                case 2004:
                    BracketedPaste = enabled;
                    break;
            }
        }
    }

    private void SetAlternateScreen(bool enabled)
    {
        if (enabled == _usingAlternateScreen)
        {
            return;
        }

        if (enabled)
        {
            _alternateLines = _lines;
            _lines = CreateLines(Rows);
            EnsureLineWidth();
            _cursorX = 0;
            _cursorY = 0;
            _usingAlternateScreen = true;
        }
        else
        {
            if (_alternateLines is not null)
            {
                _lines = _alternateLines;
                _alternateLines = null;
            }

            _usingAlternateScreen = false;
            _cursorX = Math.Clamp(_cursorX, 0, Columns - 1);
            _cursorY = Math.Clamp(_cursorY, 0, Rows - 1);
        }
    }

    private void ApplySgr()
    {
        if (_parameters.Count == 0)
        {
            ResetAttributes();
            return;
        }

        for (int i = 0; i < _parameters.Count; i++)
        {
            int code = _parameters[i];
            switch (code)
            {
                case 0:
                    ResetAttributes();
                    break;
                case 1:
                    Bold = true;
                    break;
                case 3:
                    Italic = true;
                    break;
                case 4:
                    Underline = true;
                    break;
                case 7:
                    Reverse = true;
                    break;
                case 22:
                    Bold = false;
                    break;
                case 23:
                    Italic = false;
                    break;
                case 24:
                    Underline = false;
                    break;
                case 27:
                    Reverse = false;
                    break;
                case >= 30 and <= 37:
                    CurrentForeground = TerminalColor.FromIndex((byte)(code - 30));
                    break;
                case 39:
                    CurrentForeground = DefaultForeground;
                    break;
                case >= 40 and <= 47:
                    CurrentBackground = TerminalColor.FromIndex((byte)(code - 40));
                    break;
                case 49:
                    CurrentBackground = DefaultBackground;
                    break;
                case >= 90 and <= 97:
                    CurrentForeground = TerminalColor.FromIndex((byte)(code - 90 + 8));
                    break;
                case >= 100 and <= 107:
                    CurrentBackground = TerminalColor.FromIndex((byte)(code - 100 + 8));
                    break;
                case 38:
                case 48:
                    TerminalColor? extended = ReadExtendedColor(ref i);
                    if (extended is { } color)
                    {
                        if (code == 38)
                        {
                            CurrentForeground = color;
                        }
                        else
                        {
                            CurrentBackground = color;
                        }
                    }

                    break;
            }
        }
    }

    private TerminalColor? ReadExtendedColor(ref int index)
    {
        if (index + 1 >= _parameters.Count)
        {
            return null;
        }

        int kind = _parameters[++index];
        if (kind == 5 && index + 1 < _parameters.Count)
        {
            return TerminalColor.FromIndex((byte)Math.Clamp(_parameters[++index], 0, 255));
        }

        if (kind == 2 && index + 3 < _parameters.Count)
        {
            byte red = (byte)Math.Clamp(_parameters[++index], 0, 255);
            byte green = (byte)Math.Clamp(_parameters[++index], 0, 255);
            byte blue = (byte)Math.Clamp(_parameters[++index], 0, 255);
            return TerminalColor.Rgb(red, green, blue);
        }

        return null;
    }

    private void ResetAttributes()
    {
        CurrentForeground = DefaultForeground;
        CurrentBackground = DefaultBackground;
        Bold = false;
        Italic = false;
        Underline = false;
        Reverse = false;
    }

    private void PutChar(char value)
    {
        EnsureLineWidth();
        if (_wrapPending && AutoWrap)
        {
            _cursorX = 0;
            LineFeed();
        }

        if (_cursorX >= Columns)
        {
            _cursorX = Columns - 1;
        }

        TerminalCell[] line = _lines[_cursorY];
        line[_cursorX] = new TerminalCell
        {
            Character = value,
            Foreground = CurrentForeground,
            Background = CurrentBackground,
            Bold = Bold,
            Italic = Italic,
            Underline = Underline,
            Reverse = Reverse
        };

        if (_cursorX == Columns - 1)
        {
            _wrapPending = true;
        }
        else
        {
            _cursorX++;
        }
    }

    private void AdvanceTab()
    {
        int nextStop = ((_cursorX / 8) + 1) * 8;
        _cursorX = Math.Clamp(nextStop, 0, Columns - 1);
        _wrapPending = false;
    }

    private void LineFeed()
    {
        _wrapPending = false;
        if (_cursorY == _scrollBottom)
        {
            ScrollUp(1);
        }
        else if (_cursorY < Rows - 1)
        {
            _cursorY++;
        }
    }

    private void ReverseIndex()
    {
        if (_cursorY == _scrollTop)
        {
            ScrollDown(1);
        }
        else if (_cursorY > 0)
        {
            _cursorY--;
        }
    }

    private void MoveCursor(int deltaX, int deltaY)
    {
        _cursorX = Math.Clamp(_cursorX + deltaX, 0, Columns - 1);
        _cursorY = Math.Clamp(_cursorY + deltaY, 0, Rows - 1);
        _wrapPending = false;
    }

    private void ScrollUp(int lines)
    {
        EnsureLineWidth();
        for (int i = 0; i < lines; i++)
        {
            TerminalCell[] removed = _lines[_scrollTop];
            if (!_usingAlternateScreen && ScrollbackLimit > 0)
            {
                _scrollback.Add(removed);
                while (_scrollback.Count > ScrollbackLimit)
                {
                    _scrollback.RemoveAt(0);
                }
            }

            for (int y = _scrollTop; y < _scrollBottom; y++)
            {
                _lines[y] = _lines[y + 1];
            }

            _lines[_scrollBottom] = CreateBlankLine();
        }
    }

    private void ScrollDown(int lines)
    {
        EnsureLineWidth();
        for (int i = 0; i < lines; i++)
        {
            for (int y = _scrollBottom; y > _scrollTop; y--)
            {
                _lines[y] = _lines[y - 1];
            }

            _lines[_scrollTop] = CreateBlankLine();
        }
    }

    private TerminalCell[] CreateBlankLine()
    {
        var line = new TerminalCell[Columns];
        for (int x = 0; x < Columns; x++)
        {
            line[x] = TerminalCell.Blank(DefaultForeground, DefaultBackground);
        }

        return line;
    }

    private void EraseInDisplay(int mode)
    {
        EnsureLineWidth();
        switch (mode)
        {
            case 0:
                EraseInLine(0);
                for (int y = _cursorY + 1; y < Rows; y++)
                {
                    ResetLine(y);
                }

                break;
            case 1:
                EraseInLine(1);
                for (int y = 0; y < _cursorY; y++)
                {
                    ResetLine(y);
                }

                break;
            case 2:
            case 3:
                for (int y = 0; y < Rows; y++)
                {
                    ResetLine(y);
                }

                break;
        }
    }

    private void EraseInLine(int mode)
    {
        EnsureLineWidth();
        TerminalCell[] line = _lines[_cursorY];
        int from = mode switch
        {
            0 => _cursorX,
            1 => 0,
            _ => 0
        };
        int to = mode switch
        {
            0 => Columns - 1,
            1 => _cursorX,
            _ => Columns - 1
        };

        for (int x = from; x <= to && x < Columns; x++)
        {
            line[x] = TerminalCell.Blank(DefaultForeground, DefaultBackground);
        }
    }

    private void ResetLine(int index)
    {
        TerminalCell[] line = _lines[index];
        for (int x = 0; x < line.Length; x++)
        {
            line[x] = TerminalCell.Blank(DefaultForeground, DefaultBackground);
        }
    }

    private void InsertLines(int count)
    {
        EnsureLineWidth();
        int effective = Math.Min(count, _scrollBottom - _cursorY + 1);
        for (int i = 0; i < effective; i++)
        {
            for (int y = _scrollBottom; y > _cursorY; y--)
            {
                _lines[y] = _lines[y - 1];
            }

            _lines[_cursorY] = CreateBlankLine();
        }
    }

    private void DeleteLines(int count)
    {
        EnsureLineWidth();
        int effective = Math.Min(count, _scrollBottom - _cursorY + 1);
        for (int i = 0; i < effective; i++)
        {
            for (int y = _cursorY; y < _scrollBottom; y++)
            {
                _lines[y] = _lines[y + 1];
            }

            _lines[_scrollBottom] = CreateBlankLine();
        }
    }

    private void InsertCharacters(int count)
    {
        EnsureLineWidth();
        TerminalCell[] line = _lines[_cursorY];
        int effective = Math.Min(count, Columns - _cursorX);
        for (int x = Columns - 1; x >= _cursorX + effective; x--)
        {
            line[x] = line[x - effective];
        }

        for (int x = 0; x < effective; x++)
        {
            line[_cursorX + x] = TerminalCell.Blank(CurrentForeground, CurrentBackground);
        }
    }

    private void DeleteCharacters(int count)
    {
        EnsureLineWidth();
        TerminalCell[] line = _lines[_cursorY];
        int effective = Math.Min(count, Columns - _cursorX);
        for (int x = _cursorX; x + effective < Columns; x++)
        {
            line[x] = line[x + effective];
        }

        for (int x = Columns - effective; x < Columns; x++)
        {
            line[x] = TerminalCell.Blank(CurrentForeground, CurrentBackground);
        }
    }

    private void EraseCharacters(int count)
    {
        EnsureLineWidth();
        TerminalCell[] line = _lines[_cursorY];
        int effective = Math.Min(count, Columns - _cursorX);
        for (int x = 0; x < effective; x++)
        {
            line[_cursorX + x] = TerminalCell.Blank(CurrentForeground, CurrentBackground);
        }
    }

    private void CompleteOsc()
    {
        string payload = _stringBuilder.ToString();
        _stringBuilder.Clear();
        _state = ParserState.Ground;
        if (payload.Length > 2 && payload[0] is '0' or '2' && payload[1] == ';')
        {
            TitleChanged?.Invoke(payload[2..].Trim());
        }
    }

    private void Reset()
    {
        ResetAttributes();
        _lines = CreateLines(Rows);
        EnsureLineWidth();
        _cursorX = 0;
        _cursorY = 0;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        _wrapPending = false;
    }

    /// <summary>Plain-text dump of the visible screen; used by diagnostics and tests.</summary>
    public string GetVisibleText()
    {
        var builder = new StringBuilder();
        for (int y = 0; y < Rows; y++)
        {
            TerminalCell[] line = _lines[y];
            int end = line.Length;
            while (end > 0 && line[end - 1].Character == ' ')
            {
                end--;
            }

            var characters = new char[end];
            for (int x = 0; x < end; x++)
            {
                characters[x] = line[x].Character;
            }

            builder.Append(characters);
            if (y < Rows - 1)
            {
                builder.Append('\n');
            }
        }

        return builder.ToString();
    }
}
