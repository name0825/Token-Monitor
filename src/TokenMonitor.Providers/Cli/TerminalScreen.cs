namespace TokenMonitor.Providers.Cli;

public sealed class TerminalScreen
{
    private readonly int _rows;
    private readonly int _columns;
    private readonly char[,] _grid;
    private int _row;
    private int _col;
    private bool _wrapPending;
    private int _savedRow;
    private int _savedCol;
    private bool _savedWrapPending;
    private string _pending = string.Empty;

    private const int MaxPendingSequenceLength = 4096;

    private enum DiscardKind
    {
        None,
        Csi,
        StringBel,
        StringSt,
    }

    private DiscardKind _discard;
    private bool _discardEsc;

    private void BeginDiscard(string s, int i)
    {
        _discard = s[i + 1] switch
        {
            '[' => DiscardKind.Csi,
            ']' => DiscardKind.StringBel,
            _ => DiscardKind.StringSt,
        };
        _discardEsc = s[^1] == '\u001b';
    }

    private int SkipDiscarded(string text)
    {
        for (var k = 0; k < text.Length; k++)
        {
            var c = text[k];
            if (_discard == DiscardKind.Csi)
            {
                if (c == '\u001b')
                {
                    _discard = DiscardKind.None;
                    return k;
                }

                if (c >= '@')
                {
                    _discard = DiscardKind.None;
                    return k + 1;
                }
                continue;
            }

            if (_discardEsc)
            {
                _discardEsc = false;
                if (c == '\\')
                {
                    _discard = DiscardKind.None;
                    return k + 1;
                }
            }

            if (c == '\u0007' && _discard == DiscardKind.StringBel)
            {
                _discard = DiscardKind.None;
                _discardEsc = false;
                return k + 1;
            }

            if (c == '\u001b')
                _discardEsc = true;
        }

        return text.Length;
    }

    public TerminalScreen(int columns = 120, int rows = 40)
    {
        _columns = columns;
        _rows = rows;
        _grid = new char[rows, columns];
        for (var r = 0; r < rows; r++)
        for (var c = 0; c < columns; c++)
            _grid[r, c] = ' ';
    }

    public void Write(string text)
    {
        var start = 0;
        if (_discard != DiscardKind.None)
        {
            start = SkipDiscarded(text);
            if (_discard != DiscardKind.None)
                return;
        }

        var s = start == 0 ? _pending + text : text.Substring(start);
        _pending = string.Empty;
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '')
            {
                var consumed = ProcessEscape(s, i, out var needMore);
                if (needMore)
                {
                    if (s.Length - i <= MaxPendingSequenceLength)
                        _pending = s.Substring(i);
                    else
                        BeginDiscard(s, i);
                    return;
                }
                i += consumed;
                continue;
            }

            ProcessChar(c);
            i++;
        }
    }

    public string Render()
    {
        var lines = new string[_rows];
        for (var r = 0; r < _rows; r++)
        {
            var chars = new char[_columns];
            for (var c = 0; c < _columns; c++)
                chars[c] = _grid[r, c];
            lines[r] = new string(chars).TrimEnd(' ');
        }

        var lastNonBlank = _rows - 1;
        while (lastNonBlank >= 0 && lines[lastNonBlank].Length == 0)
            lastNonBlank--;

        return lastNonBlank < 0 ? string.Empty : string.Join("\n", lines, 0, lastNonBlank + 1);
    }

    private void ProcessChar(char c)
    {
        switch (c)
        {
            case '\r':
                _col = 0;
                _wrapPending = false;
                return;
            case '\n':
                _wrapPending = false;
                LineFeed();
                return;
            case '\b':
                _wrapPending = false;
                _col = Math.Max(0, _col - 1);
                return;
            case '\t':
                _wrapPending = false;
                _col = Math.Min(_columns - 1, (_col / 8 + 1) * 8);
                return;
        }

        if (c < 0x20)
            return;

        if (_wrapPending)
        {
            _col = 0;
            _wrapPending = false;
            LineFeed();
        }

        _grid[_row, _col] = c;
        if (_col == _columns - 1)
            _wrapPending = true;
        else
            _col++;
    }

    private void ReverseIndex()
    {
        if (_row == 0)
            ScrollDown(1);
        else
            _row--;
    }

    private void ResetScreen()
    {
        for (var r = 0; r < _rows; r++)
            ClearRow(r);
        _row = 0;
        _col = 0;
        _savedRow = 0;
        _savedCol = 0;
        _savedWrapPending = false;
    }

    private void LineFeed()
    {
        if (_row == _rows - 1)
            ScrollUp(1);
        else
            _row++;
    }

    private int ProcessEscape(string s, int i, out bool needMore)
    {
        needMore = false;
        if (i + 1 >= s.Length)
        {
            needMore = true;
            return 0;
        }

        var c1 = s[i + 1];
        switch (c1)
        {
            case '[':
                return ProcessCsi(s, i, out needMore);
            case ']':
                return ProcessStringSequence(s, i, allowBel: true, out needMore);
            case 'P':
            case 'X':
            case '^':
            case '_':
                return ProcessStringSequence(s, i, allowBel: false, out needMore);
            case '7':
                _savedRow = _row;
                _savedCol = _col;
                _savedWrapPending = _wrapPending;
                return 2;
            case '8':
                _row = Clamp(_savedRow, 0, _rows - 1);
                _col = Clamp(_savedCol, 0, _columns - 1);
                _wrapPending = _savedWrapPending;
                return 2;
            case 'D':
                _wrapPending = false;
                LineFeed();
                return 2;
            case 'E':
                _wrapPending = false;
                _col = 0;
                LineFeed();
                return 2;
            case 'M':
                _wrapPending = false;
                ReverseIndex();
                return 2;
            case 'c':
                _wrapPending = false;
                ResetScreen();
                return 2;
            case '(':
            case ')':
            case '*':
            case '+':
            case '-':
            case '.':
            case '/':
                if (i + 2 >= s.Length)
                {
                    needMore = true;
                    return 0;
                }
                return 3;
            default:
                return 2;
        }
    }

    private int ProcessCsi(string s, int i, out bool needMore)
    {
        needMore = false;
        var j = i + 2;
        var paramChars = new System.Text.StringBuilder();
        List<char>? controls = null;
        while (j < s.Length && s[j] < '@')
        {
            var ch = s[j];
            if (ch == '\u001b')
            {
                ExecuteControls(controls);
                return j - i;
            }

            if (ch < ' ')
                (controls ??= new List<char>()).Add(ch);
            else
                paramChars.Append(ch);
            j++;
        }

        if (j >= s.Length)
        {
            needMore = true;
            return 0;
        }

        var finalChar = s[j];
        var paramsPart = paramChars.ToString().Replace("?", string.Empty);
        var paramsList = ParseParams(paramsPart);
        ExecuteControls(controls);
        ApplyCsi(paramsList, finalChar);
        return j - i + 1;
    }

    private void ExecuteControls(List<char>? controls)
    {
        if (controls is null)
            return;

        foreach (var control in controls)
            ProcessChar(control);
    }

    private int ProcessStringSequence(string s, int i, bool allowBel, out bool needMore)
    {
        needMore = false;
        var k = i + 2;
        while (k < s.Length)
        {
            if (allowBel && s[k] == '')
                return k - i + 1;

            if (s[k] == '')
            {
                if (k + 1 >= s.Length)
                {
                    needMore = true;
                    return 0;
                }

                if (s[k + 1] == '\\')
                    return k - i + 2;
            }

            k++;
        }

        needMore = true;
        return 0;
    }

    private static List<int> ParseParams(string paramsPart)
    {
        var result = new List<int>();
        if (paramsPart.Length == 0)
            return result;

        foreach (var part in paramsPart.Split(';'))
        {
            result.Add(int.TryParse(part, out var value) ? value : 0);
        }

        return result;
    }

    private static int GetParam(List<int> list, int index, int defaultValue)
    {
        return index < list.Count && list[index] > 0 ? list[index] : defaultValue;
    }

    private void ApplyCsi(List<int> paramsList, char finalChar)
    {
        switch (finalChar)
        {
            case 'A':
                _row = Clamp(_row - GetParam(paramsList, 0, 1), 0, _rows - 1);
                break;
            case 'B':
                _row = Clamp(_row + GetParam(paramsList, 0, 1), 0, _rows - 1);
                break;
            case 'C':
                _col = Clamp(_col + GetParam(paramsList, 0, 1), 0, _columns - 1);
                break;
            case 'D':
                _col = Clamp(_col - GetParam(paramsList, 0, 1), 0, _columns - 1);
                break;
            case 'E':
                _row = Clamp(_row + GetParam(paramsList, 0, 1), 0, _rows - 1);
                _col = 0;
                break;
            case 'F':
                _row = Clamp(_row - GetParam(paramsList, 0, 1), 0, _rows - 1);
                _col = 0;
                break;
            case 'G':
            case '`':
                _col = Clamp(GetParam(paramsList, 0, 1) - 1, 0, _columns - 1);
                break;
            case 'd':
                _row = Clamp(GetParam(paramsList, 0, 1) - 1, 0, _rows - 1);
                break;
            case 'H':
            case 'f':
                _row = Clamp(GetParam(paramsList, 0, 1) - 1, 0, _rows - 1);
                _col = Clamp(GetParam(paramsList, 1, 1) - 1, 0, _columns - 1);
                break;
            case 'J':
                ApplyEraseDisplay(GetParam(paramsList, 0, 0));
                break;
            case 'K':
                ApplyEraseLine(GetParam(paramsList, 0, 0));
                break;
            case 'L':
                InsertLines(GetParam(paramsList, 0, 1));
                break;
            case 'M':
                DeleteLines(GetParam(paramsList, 0, 1));
                break;
            case 'P':
                DeleteChars(GetParam(paramsList, 0, 1));
                break;
            case '@':
                InsertChars(GetParam(paramsList, 0, 1));
                break;
            case 'X':
                EraseChars(GetParam(paramsList, 0, 1));
                break;
            case 'S':
                ScrollUp(GetParam(paramsList, 0, 1));
                break;
            case 'T':
                ScrollDown(GetParam(paramsList, 0, 1));
                break;
            default:
                return;
        }

        _wrapPending = false;
    }

    private void ApplyEraseDisplay(int mode)
    {
        if (mode == 0)
        {
            ClearRowRange(_row, _col, _columns);
            for (var r = _row + 1; r < _rows; r++)
                ClearRow(r);
        }
        else if (mode == 1)
        {
            for (var r = 0; r < _row; r++)
                ClearRow(r);
            ClearRowRange(_row, 0, _col + 1);
        }
        else
        {
            for (var r = 0; r < _rows; r++)
                ClearRow(r);
        }
    }

    private void ApplyEraseLine(int mode)
    {
        if (mode == 0)
            ClearRowRange(_row, _col, _columns);
        else if (mode == 1)
            ClearRowRange(_row, 0, _col + 1);
        else
            ClearRowRange(_row, 0, _columns);
    }

    private void InsertLines(int n)
    {
        n = Math.Min(n, _rows - _row);
        for (var r = _rows - 1; r >= _row + n; r--)
            CopyRow(r - n, r);
        for (var r = _row; r < _row + n; r++)
            ClearRow(r);
    }

    private void DeleteLines(int n)
    {
        n = Math.Min(n, _rows - _row);
        for (var r = _row; r < _rows - n; r++)
            CopyRow(r + n, r);
        for (var r = _rows - n; r < _rows; r++)
            ClearRow(r);
    }

    private void DeleteChars(int n)
    {
        n = Math.Min(n, _columns - _col);
        for (var c = _col; c < _columns - n; c++)
            _grid[_row, c] = _grid[_row, c + n];
        for (var c = _columns - n; c < _columns; c++)
            _grid[_row, c] = ' ';
    }

    private void InsertChars(int n)
    {
        n = Math.Min(n, _columns - _col);
        for (var c = _columns - 1; c >= _col + n; c--)
            _grid[_row, c] = _grid[_row, c - n];
        for (var c = _col; c < _col + n; c++)
            _grid[_row, c] = ' ';
    }

    private void EraseChars(int n)
    {
        n = Math.Min(n, _columns - _col);
        for (var c = _col; c < _col + n; c++)
            _grid[_row, c] = ' ';
    }

    private void ScrollUp(int n)
    {
        n = Math.Min(n, _rows);
        for (var r = 0; r < _rows - n; r++)
            CopyRow(r + n, r);
        for (var r = _rows - n; r < _rows; r++)
            ClearRow(r);
    }

    private void ScrollDown(int n)
    {
        n = Math.Min(n, _rows);
        for (var r = _rows - 1; r >= n; r--)
            CopyRow(r - n, r);
        for (var r = 0; r < n; r++)
            ClearRow(r);
    }

    private void CopyRow(int src, int dst)
    {
        for (var c = 0; c < _columns; c++)
            _grid[dst, c] = _grid[src, c];
    }

    private void ClearRow(int r)
    {
        ClearRowRange(r, 0, _columns);
    }

    private void ClearRowRange(int r, int startCol, int endColExclusive)
    {
        startCol = Clamp(startCol, 0, _columns);
        endColExclusive = Clamp(endColExclusive, 0, _columns);
        for (var c = startCol; c < endColExclusive; c++)
            _grid[r, c] = ' ';
    }

    private static int Clamp(int v, int min, int max) => v < min ? min : v > max ? max : v;
}
