using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Kite.Ui;

internal sealed class InputLine {
    private const string InputPrefix = "┃ ";
    private static readonly int PrefixWidth = CellTextLayout.CellWidth(InputPrefix);

    private readonly Lock _gate = new();
    private readonly List<string> _history = [];
    private string _text = string.Empty;
    private string _historySnapshot = string.Empty;
    private int _historyIndex;
    private int _caret;

    public string Text {
        get {
            lock (_gate) {
                return _text;
            }
        }
    }

    public async Task<string?> ReadAsync(bool masked, Action onChanged, Func<ConsoleKeyInfo, bool>? onSpecialKey,
        Action<TerminalMouseEvent>? onMouseEvent, bool recordHistory, CancellationToken ct, string initialText = "") {
        Reset();
        if (initialText.Length > 0) {
            SetText(initialText);
        }

        onChanged();
        var inputParser = new TerminalInputParser();
        var pasteBuffer = new StringBuilder();
        var lastPasteWasCr = false;

        while (!ct.IsCancellationRequested) {
            if (!Console.KeyAvailable) {
                FlushPasteBuffer();

                if (inputParser.Flush()) {
                    HandleEscape();
                    onChanged();
                }

                await Task.Delay(8, ct);
                continue;
            }

            var key = Console.ReadKey(intercept: true);
            var consumed = inputParser.Consume(
                key,
                out var mouseEvent,
                out var replayEscape,
                out var decodedKey);
            if (!inputParser.IsPasting) {
                lastPasteWasCr = false;
                FlushPasteBuffer();
            }

            if (decodedKey is { } decoded) {
                key = decoded;
                consumed = false;
            }

            if (replayEscape) {
                HandleEscape();
            }

            if (mouseEvent.Kind != MouseEventKind.None) {
                onMouseEvent?.Invoke(mouseEvent);
            }

            if (consumed) continue;

            if (inputParser.IsPasting) {
                AppendPastedChar(key.KeyChar, pasteBuffer, ref lastPasteWasCr);
                continue;
            }

            if (onSpecialKey?.Invoke(key) == true) {
                onChanged();
                continue;
            }

            string? result = null;
            var completed = false;
            lock (_gate) {
                var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
                var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;
                var wordMod = ctrl || alt;

                switch (key.Key) {
                    case ConsoleKey.Enter when alt:
                        InsertLocked("\n");
                        break;
                    case ConsoleKey.Enter:
                        result = _text;
                        if (result.Length > 0 && !masked && recordHistory) {
                            _history.Add(result);
                        }

                        completed = true;
                        break;
                    case ConsoleKey.C when ctrl:
                        completed = true;
                        break;
                    case ConsoleKey.Escape:
                        ClearTextLocked();
                        break;
                    case ConsoleKey.LeftArrow when wordMod:
                    case ConsoleKey.B when alt:
                        _caret = FindWordBoundaryLeftLocked(_caret);
                        break;
                    case ConsoleKey.RightArrow when wordMod:
                    case ConsoleKey.F when alt:
                        _caret = FindWordBoundaryRightLocked(_caret);
                        break;
                    case ConsoleKey.Backspace when wordMod:
                    case ConsoleKey.W when ctrl:
                        DeleteWordBackwardLocked();
                        break;
                    case ConsoleKey.Delete when wordMod:
                    case ConsoleKey.D when alt:
                        DeleteWordForwardLocked();
                        break;
                    case ConsoleKey.Backspace when _caret > 0: {
                        var prev = PrevElementIndex(_text, _caret);
                        _text = _text.Remove(prev, _caret - prev);
                        _caret = prev;
                        break;
                    }
                    case ConsoleKey.Delete when _caret < _text.Length: {
                        var next = NextElementIndex(_text, _caret);
                        _text = _text.Remove(_caret, next - _caret);
                        break;
                    }
                    case ConsoleKey.LeftArrow when _caret > 0:
                        _caret = PrevElementIndex(_text, _caret);
                        break;
                    case ConsoleKey.RightArrow when _caret < _text.Length:
                        _caret = NextElementIndex(_text, _caret);
                        break;
                    case ConsoleKey.Home:
                    case ConsoleKey.A when ctrl:
                        _caret = 0;
                        break;
                    case ConsoleKey.End:
                    case ConsoleKey.E when ctrl:
                        _caret = _text.Length;
                        break;
                    case ConsoleKey.UpArrow:
                        if (!masked) {
                            MoveHistoryLocked(-1);
                        }

                        break;
                    case ConsoleKey.DownArrow:
                        if (!masked) {
                            MoveHistoryLocked(1);
                        }

                        break;
                    default:
                        if (key.Key == ConsoleKey.Spacebar || !char.IsControl(key.KeyChar)) {
                            InsertLocked(key.Key == ConsoleKey.Spacebar ? " " : key.KeyChar.ToString());
                        }

                        break;
                }
            }

            onChanged();
            if (!completed) continue;

            Reset();
            onChanged();
            return result;
        }

        Reset();
        onChanged();
        return null;

        void HandleEscape() {
            if (onSpecialKey?.Invoke(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)) == true) {
                return;
            }

            lock (_gate) {
                ClearTextLocked();
            }
        }

        void FlushPasteBuffer() {
            if (pasteBuffer.Length == 0) return;

            lock (_gate) {
                InsertLocked(pasteBuffer.ToString());
            }

            pasteBuffer.Clear();
            onChanged();
        }
    }

    private static void AppendPastedChar(char ch, StringBuilder buffer, ref bool lastWasCr) {
        var wasCr = lastWasCr;
        lastWasCr = ch == '\r';

        if (ch == '\r' || (ch == '\n' && !wasCr)) {
            buffer.Append('\n');
        } else if (ch == '\t' || !char.IsControl(ch)) {
            buffer.Append(ch);
        }
    }

    public void SetText(string text) {
        lock (_gate) {
            _text = text;
            _caret = text.Length;
            _historyIndex = _history.Count;
            _historySnapshot = string.Empty;
        }
    }

    public InputLayout Layout(bool masked, int width) {
        lock (_gate) {
            width = Math.Max(1, width);
            var available = Math.Max(1, width - PrefixWidth);
            return LayoutWithCaret(_text, _caret, masked, width, available);
        }
    }

    private static InputLayout LayoutWithCaret(string text, int caret, bool masked, int width, int available) {
        var lines = new List<string>();
        var current = new StringBuilder(InputPrefix);
        var currentWidth = 0;
        var caretRow = -1;
        var caretCol = 0;

        for (var i = 0; i < text.Length;) {
            var ch = text[i];
            if (ch == '\r') {
                if (i == caret) {
                    caretRow = lines.Count;
                    caretCol = currentWidth;
                }

                i += 1;
                continue;
            }

            if (ch == '\n') {
                if (i == caret) {
                    caretRow = lines.Count;
                    caretCol = currentWidth;
                }

                lines.Add(current.ToString());
                current.Clear();
                current.Append(InputPrefix);
                currentWidth = 0;
                i += 1;
                continue;
            }

            if (ch == '\t') {
                var spaces = masked ? "•" : "    ";
                var tabWidth = masked ? 1 : 4;
                if (currentWidth > 0 && currentWidth + tabWidth > available) {
                    lines.Add(current.ToString());
                    current.Clear();
                    current.Append(InputPrefix);
                    currentWidth = 0;
                }

                if (i == caret) {
                    caretRow = lines.Count;
                    caretCol = currentWidth;
                }

                current.Append(spaces);
                currentWidth += tabWidth;
                i += 1;
                continue;
            }

            var elemLen = StringInfo.GetNextTextElementLength(text.AsSpan(i));
            var elem = text.AsSpan(i, elemLen);
            if (elemLen == 1 && (ch < 0x20 || ch is >= (char)0x7F and <= (char)0x9F)) {
                if (i == caret) {
                    caretRow = lines.Count;
                    caretCol = currentWidth;
                }

                i += 1;
                continue;
            }

            var elemWidth = masked ? 1 : CellTextLayout.CellWidth(elem);
            if (currentWidth > 0 && currentWidth + elemWidth > available) {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(InputPrefix);
                currentWidth = 0;
            }

            if (caretRow < 0 && caret >= i && caret < i + elemLen) {
                caretRow = lines.Count;
                caretCol = currentWidth;
            }

            if (masked) {
                current.Append('•');
            } else {
                current.Append(elem);
            }

            currentWidth += elemWidth;
            i += elemLen;
        }

        lines.Add(current.ToString());

        if (caretRow < 0) {
            // Caret at end of input: wrap onto a fresh visual row when the last row is full.
            if (currentWidth >= available) {
                lines.Add(InputPrefix);
                caretRow = lines.Count - 1;
                caretCol = 0;
            } else {
                caretRow = lines.Count - 1;
                caretCol = currentWidth;
            }
        }

        var caretColumn = Math.Clamp(PrefixWidth + caretCol + 1, PrefixWidth + 1, width);
        return new InputLayout(lines, caretRow, caretColumn);
    }

    private static int PrevElementIndex(string text, int index) {
        if (index <= 0) {
            return 0;
        }

        var pos = text.LastIndexOf('\n', index - 1) + 1;
        if (pos == index) {
            return index - 1;
        }

        while (true) {
            var next = pos + StringInfo.GetNextTextElementLength(text.AsSpan(pos));
            if (next >= index) {
                return pos;
            }

            pos = next;
        }
    }

    private static int NextElementIndex(string text, int index) =>
        index >= text.Length ? text.Length : index + StringInfo.GetNextTextElementLength(text.AsSpan(index));

    private void Reset() {
        lock (_gate) {
            ClearTextLocked();
            _historyIndex = _history.Count;
            _historySnapshot = string.Empty;
        }
    }

    private void ClearTextLocked() {
        _text = string.Empty;
        _caret = 0;
    }

    private void InsertLocked(string value) {
        _text = _text.Insert(_caret, value);
        _caret += value.Length;
    }

    private void MoveHistoryLocked(int direction) {
        if (_history.Count == 0) return;

        if (_historyIndex == _history.Count) {
            _historySnapshot = _text;
        }

        var next = Math.Clamp(_historyIndex + direction, 0, _history.Count);
        if (next == _historyIndex) return;

        _historyIndex = next;
        _text = next == _history.Count ? _historySnapshot : _history[next];
        _caret = _text.Length;
    }

    private void DeleteWordBackwardLocked() {
        if (_caret <= 0) return;

        var target = FindWordBoundaryLeftLocked(_caret);
        _text = _text.Remove(target, _caret - target);
        _caret = target;
    }

    private void DeleteWordForwardLocked() {
        if (_caret >= _text.Length) return;

        var target = FindWordBoundaryRightLocked(_caret);
        _text = _text.Remove(_caret, target - _caret);
    }

    private int FindWordBoundaryLeftLocked(int start) {
        var index = start;
        while (index > 0) {
            var prev = PrevElementIndex(_text, index);
            if (!char.IsWhiteSpace(_text[prev])) break;

            index = prev;
        }

        if (index == 0) {
            return 0;
        }

        var targetClass = GetCharClass(_text[PrevElementIndex(_text, index)]);
        while (index > 0) {
            var prev = PrevElementIndex(_text, index);
            if (GetCharClass(_text[prev]) != targetClass) break;

            index = prev;
        }

        return index;
    }

    private int FindWordBoundaryRightLocked(int start) {
        var index = start;
        while (index < _text.Length && char.IsWhiteSpace(_text[index])) {
            index = NextElementIndex(_text, index);
        }

        if (index >= _text.Length) {
            return _text.Length;
        }

        var targetClass = GetCharClass(_text[index]);
        while (index < _text.Length && GetCharClass(_text[index]) == targetClass) {
            index = NextElementIndex(_text, index);
        }

        return index;
    }

    private static CharCategory GetCharClass(char c) =>
        char.IsWhiteSpace(c) ? CharCategory.Whitespace
        : char.IsLetterOrDigit(c) || c == '_' || c >= 0x0080 ? CharCategory.Word
        : CharCategory.Punctuation;

    private enum CharCategory {
        Whitespace,
        Word,
        Punctuation
    }
}

internal readonly record struct InputLayout(IReadOnlyList<string> Lines, int CaretRow, int CaretColumn);

internal enum MouseEventKind {
    None,
    Down,
    Drag,
    Up,
    WheelUp,
    WheelDown
}

internal readonly record struct TerminalMouseEvent(MouseEventKind Kind, int Column, int Row);

internal sealed class TerminalInputParser {
    private enum State {
        None,
        Escape,
        Csi,
        CsiParam,
        Button,
        Column,
        Row
    }

    private const int EscapeTimeoutMs = 50;

    private State _state;
    private long _escapeTimestamp;
    private int _button;
    private int _column;
    private int _value;
    private int _param1 = -1;

    public bool IsPasting { get; private set; }

    public bool Consume(
        ConsoleKeyInfo key,
        out TerminalMouseEvent mouseEvent,
        out bool replayEscape,
        out ConsoleKeyInfo? decodedKey) {
        mouseEvent = default;
        replayEscape = false;
        decodedKey = null;

        if (key.Key == ConsoleKey.Escape) {
            Reset();
            _state = State.Escape;
            _escapeTimestamp = Stopwatch.GetTimestamp();
            return true;
        }

        if (_state == State.None) {
            return false;
        }

        switch (_state) {
            case State.Escape:
                if (key.KeyChar == '[') {
                    _state = State.Csi;
                    return true;
                }

                if (!IsPasting) {
                    if (key.Key == ConsoleKey.Enter) {
                        return DecodeAlt(ConsoleKey.Enter, '\r', out decodedKey);
                    }

                    if (key.KeyChar is 'b' or 'B' || key.Key == ConsoleKey.B) {
                        return DecodeAlt(ConsoleKey.LeftArrow, '\0', out decodedKey);
                    }

                    if (key.KeyChar is 'f' or 'F' || key.Key == ConsoleKey.F) {
                        return DecodeAlt(ConsoleKey.RightArrow, '\0', out decodedKey);
                    }

                    if (key.KeyChar is 'd' or 'D' || key.Key == ConsoleKey.D) {
                        return DecodeAlt(ConsoleKey.Delete, '\0', out decodedKey);
                    }

                    if (key.KeyChar is '\x7f' or '\b' || key.Key == ConsoleKey.Backspace) {
                        return DecodeAlt(ConsoleKey.Backspace, '\b', out decodedKey);
                    }

                    replayEscape = true;
                }

                Reset();
                return false;

            case State.Csi:
                if (AppendDigit(key.KeyChar)) {
                    _state = State.CsiParam;
                    return true;
                }

                if (!IsPasting) {
                    switch (key.KeyChar) {
                        case '<':
                            _state = State.Button;
                            return true;
                        case 'b' or 'B' or 'D' or 'd':
                            return DecodeAlt(ConsoleKey.LeftArrow, '\0', out decodedKey);
                        case 'f' or 'F' or 'C' or 'c':
                            return DecodeAlt(ConsoleKey.RightArrow, '\0', out decodedKey);
                    }

                    replayEscape = true;
                }

                Reset();
                return false;

            case State.CsiParam:
                if (AppendDigit(key.KeyChar)) {
                    return true;
                }

                switch (key.KeyChar) {
                    case ';':
                        _param1 = _value;
                        _value = 0;
                        return true;
                    case '~' when _param1 < 0 && _value is 200 or 201:
                        IsPasting = _value == 200;
                        Reset();
                        return true;
                    case 'D' or 'd' when !IsPasting:
                        return DecodeAlt(ConsoleKey.LeftArrow, '\0', out decodedKey);
                    case 'C' or 'c' when !IsPasting:
                        return DecodeAlt(ConsoleKey.RightArrow, '\0', out decodedKey);
                    case '~' when !IsPasting && (_param1 == 3 || _value == 3):
                        return DecodeAlt(ConsoleKey.Delete, '\0', out decodedKey);
                    default:
                        Reset();
                        return true;
                }

            case State.Button:
                return ConsumeMousePart(key.KeyChar, ref _button, State.Column);

            case State.Column:
                return ConsumeMousePart(key.KeyChar, ref _column, State.Row);

            case State.Row:
                if (AppendDigit(key.KeyChar)) {
                    return true;
                }

                if (key.KeyChar is 'M' or 'm') {
                    mouseEvent = DecodeMouseEvent(key.KeyChar, _button, _column, _value);
                }

                Reset();
                return true;

            default:
                throw new InvalidOperationException("Unknown terminal input state");
        }
    }

    public bool Flush() {
        if (IsPasting || _state == State.None ||
            Stopwatch.GetElapsedTime(_escapeTimestamp).TotalMilliseconds < EscapeTimeoutMs) {
            return false;
        }

        var escaped = _state == State.Escape;
        Reset();
        return escaped;
    }

    private bool DecodeAlt(ConsoleKey key, char keyChar, out ConsoleKeyInfo? decodedKey) {
        decodedKey = new ConsoleKeyInfo(keyChar, key, false, true, false);
        Reset();
        return true;
    }

    private bool ConsumeMousePart(char ch, ref int target, State nextState) {
        if (AppendDigit(ch)) {
            return true;
        }

        if (ch == ';') {
            target = _value;
            _value = 0;
            _state = nextState;
            return true;
        }

        Reset();
        return true;
    }

    private static TerminalMouseEvent DecodeMouseEvent(char terminator, int button, int col, int row) =>
        (button & 64) != 0
            ? new TerminalMouseEvent((button & 1) == 0 ? MouseEventKind.WheelUp : MouseEventKind.WheelDown, col, row)
            : terminator switch {
                'M' when (button & 32) != 0 => new TerminalMouseEvent(MouseEventKind.Drag, col, row),
                'M' when (button & 3) == 0 => new TerminalMouseEvent(MouseEventKind.Down, col, row),
                'm' when (button & 3) == 0 => new TerminalMouseEvent(MouseEventKind.Up, col, row),
                _ => default
            };

    private bool AppendDigit(char value) {
        if (value is < '0' or > '9') {
            return false;
        }

        _value = Math.Min(1000, _value * 10 + value - '0');
        return true;
    }

    private void Reset() {
        _state = State.None;
        _button = 0;
        _column = 0;
        _value = 0;
        _param1 = -1;
    }
}