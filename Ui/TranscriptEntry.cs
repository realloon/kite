namespace Kite.Ui;

internal enum TranscriptEntryKind {
    User,
    Assistant,
    Reasoning,
    Tool,
    Info,
    Error
}

internal sealed record TranscriptItem(TranscriptEntryKind Kind, string Text, bool IsStreaming, bool Expanded);

internal sealed class TranscriptEntry(TranscriptEntryKind kind, bool expanded = true) {
    private readonly CellTextLayout? _layout = kind == TranscriptEntryKind.Tool
        ? null
        : new(markdown: kind == TranscriptEntryKind.Assistant);

    private string _singleLine = string.Empty;
    private int _screenWidth = 1;

    public TranscriptEntryKind Kind { get; } = kind;
    public bool Expanded { get; set; } = expanded;
    public bool IsStreaming { get; set; }
    public bool IsEmpty => _layout is null ? _singleLine.Length == 0 : _layout.Length == 0;

    public int DisplayLineCount {
        get {
            if (_layout is null) {
                return 1;
            }

            if (Kind == TranscriptEntryKind.Reasoning) {
                return Expanded && _layout.Length > 0 ? _layout.LineCount + 1 : 1;
            }

            return _layout.Length > 0 || IsStreaming ? _layout.LineCount : 1;
        }
    }

    public void Append(string text) {
        if (_layout is null) {
            _singleLine += text;
            return;
        }

        _layout.Append(text);
    }

    public void SetScreenWidth(int screenWidth) {
        _screenWidth = Math.Max(1, screenWidth);
        if (_layout is null) return;

        const int prefixCells = 2;
        _layout.SetWidth(Math.Max(1, _screenWidth - prefixCells));
    }

    public string DisplayLine(int index, bool blinkMarker) {
        if (_layout is null) {
            return CellTextLayout.Truncate(_singleLine, _screenWidth);
        }

        if (Kind != TranscriptEntryKind.Reasoning) {
            return _layout.Length == 0 ? Prefix : $"{Prefix}{_layout.GetLine(index)}";
        }

        var label = IsStreaming ? "Thinking" : "Thought";
        var marker = IsStreaming && !blinkMarker ? " " : "•";
        if (!Expanded || _layout.Length == 0) {
            return $"{marker} {label}";
        }

        return index == 0 ? $"{marker} {label}" : $"  {_layout.GetLine(index - 1)}";
    }

    private string Prefix => Kind switch {
        TranscriptEntryKind.User => "┃ ",
        TranscriptEntryKind.Error => "! ",
        _ => "  "
    };
}