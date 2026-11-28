using System.Globalization;
using System.Text;

namespace Kite.Ui;

internal sealed class CellTextLayout(bool markdown = false) {
    private readonly List<string> _completedParagraphs = [];
    private readonly StringBuilder _currentParagraph = new();
    private readonly List<string> _completedLines = [];
    private readonly List<string> _currentLines = [string.Empty];
    private int _width = 1;
    private int _length;

    public int Length => _length;
    public int LineCount => _completedLines.Count + _currentLines.Count;

    public string GetLine(int index) {
        if (index < 0 || index >= LineCount) {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return index < _completedLines.Count
            ? _completedLines[index]
            : _currentLines[index - _completedLines.Count];
    }

    public void SetWidth(int width) {
        width = Math.Max(1, width);
        if (width == _width) return;

        _width = width;
        _completedLines.Clear();
        foreach (var paragraph in _completedParagraphs) {
            WrapParagraph(paragraph, _width, markdown, _completedLines);
        }

        _currentLines.Clear();
        WrapParagraph(_currentParagraph.ToString(), _width, markdown, _currentLines);
    }

    public void Append(string text) {
        if (text.Length == 0) return;

        _length += text.Length;
        var segmentStart = 0;

        for (var i = 0; i < text.Length; i++) {
            if (text[i] != '\n') continue;

            var piece = text.AsSpan(segmentStart, i - segmentStart);
            if (piece.EndsWith('\r')) {
                piece = piece[..^1];
            }

            _currentParagraph.Append(piece);
            var paragraph = _currentParagraph.ToString();
            _completedParagraphs.Add(paragraph);
            WrapParagraph(paragraph, _width, markdown, _completedLines);
            _currentParagraph.Clear();
            segmentStart = i + 1;
        }

        if (segmentStart < text.Length) {
            _currentParagraph.Append(text.AsSpan(segmentStart));
        }

        _currentLines.Clear();
        WrapParagraph(_currentParagraph.ToString(), _width, markdown, _currentLines);
    }

    public static int CellWidth(string text) => CellWidth(text.AsSpan());

    public static int CellWidth(ReadOnlySpan<char> text) {
        var width = 0;
        var afterZwj = false;
        var prevRune = 0;
        foreach (var rune in text.EnumerateRunes()) {
            var v = rune.Value;
            if (v == 0x200D) {
                afterZwj = true;
                continue;
            }

            if (v == 0xFE0F && prevRune is >= 0x2100 and <= 0x2BFF && !IsWide(prevRune)) {
                width += 1;
                prevRune = 0;
                continue;
            }

            var w = CellWidth(rune);
            if (afterZwj && w > 0) {
                afterZwj = false;
                prevRune = v;
                continue;
            }

            width += w;
            if (w > 0) {
                prevRune = v;
            }
        }

        return width;
    }

    public static int CellWidth(Rune rune) {
        var v = rune.Value;
        if (v is >= 0x20 and <= 0x7E) {
            return 1;
        }

        if (v < 0x20 || v is (>= 0x7F and <= 0x9F) or (>= 0x1160 and <= 0x11FF) or (>= 0x1F3FB and <= 0x1F3FF)) {
            return 0;
        }

        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Format) {
            return 0;
        }

        return IsWide(v) ? 2 : 1;
    }

    public static string Clip(string text, int width) {
        if (width <= 0) {
            return string.Empty;
        }

        var cells = 0;
        var i = 0;
        while (i < text.Length) {
            var (elemLen, elemWidth) = NextElement(text, i);
            if (cells + elemWidth > width) {
                return text[..i];
            }

            cells += elemWidth;
            i += elemLen;
        }

        return text;
    }

    public static string Truncate(string text, int width) {
        if (width <= 0) {
            return string.Empty;
        }

        var cells = 0;
        var cutIndex = 0;
        var ellipsisWidth = width - 1;
        var i = 0;

        while (i < text.Length) {
            var (elemLen, elemWidth) = NextElement(text, i);
            if (cells + elemWidth > width) {
                return width == 1 ? "…" : $"{text[..cutIndex]}…";
            }

            cells += elemWidth;
            i += elemLen;
            if (cells <= ellipsisWidth) {
                cutIndex = i;
            }
        }

        return text;
    }

    private static (int Length, int Width) NextElement(string text, int index) {
        var ch = text[index];
        if (ch is >= (char)0x20 and <= (char)0x7E &&
            (index + 1 >= text.Length || text[index + 1] < 0x80)) {
            return (1, 1);
        }

        var len = StringInfo.GetNextTextElementLength(text.AsSpan(index));
        return (len, CellWidth(text.AsSpan(index, len)));
    }

    private static void WrapParagraph(string raw, int width, bool markdown, List<string> output) {
        var sanitized = Sanitize(raw);
        if (sanitized.Length == 0) {
            output.Add(string.Empty);
            return;
        }

        var text = markdown ? MarkdownRenderer.Render(sanitized) : sanitized;
        var line = new StringBuilder();
        var lineWidth = 0;
        var hasNonSpace = false;
        string? activeSgr = null;

        var breakPos = -1;
        var breakResumePos = -1;
        var breakResumeWidth = 0;
        string? breakSgr = null;

        for (var i = 0; i < text.Length;) {
            if (text[i] == '\e') {
                var next = AnsiText.SkipEscapeSequence(text, i);
                var seq = text[i..next];
                i = next;
                line.Append(seq);
                activeSgr = UpdateSgr(activeSgr, seq);
                continue;
            }

            var (elemLen, elemWidth) = NextElement(text, i);
            var elem = text.AsSpan(i, elemLen);
            i += elemLen;

            if (elemLen == 1 && elem[0] == ' ') {
                if (lineWidth + 1 > width) {
                    if (breakPos >= 0) {
                        FlushAtBreak(output, line, ref lineWidth, ref hasNonSpace, activeSgr,
                            ref breakPos, ref breakResumePos, ref breakResumeWidth, ref breakSgr);
                    } else {
                        FlushWhole(output, line, ref lineWidth, ref hasNonSpace, activeSgr,
                            ref breakPos, ref breakResumePos, ref breakResumeWidth, ref breakSgr);
                    }

                    continue;
                }

                if (hasNonSpace && (breakPos < 0 || breakResumePos != line.Length)) {
                    breakPos = line.Length;
                    breakSgr = activeSgr;
                }

                line.Append(' ');
                lineWidth += 1;
                if (hasNonSpace) {
                    breakResumePos = line.Length;
                    breakResumeWidth = lineWidth;
                }

                continue;
            }

            if (lineWidth > 0 && lineWidth + elemWidth > width) {
                if (breakPos >= 0) {
                    FlushAtBreak(output, line, ref lineWidth, ref hasNonSpace, activeSgr,
                        ref breakPos, ref breakResumePos, ref breakResumeWidth, ref breakSgr);
                    if (lineWidth > 0 && lineWidth + elemWidth > width) {
                        FlushWhole(output, line, ref lineWidth, ref hasNonSpace, activeSgr,
                            ref breakPos, ref breakResumePos, ref breakResumeWidth, ref breakSgr);
                    }
                } else {
                    FlushWhole(output, line, ref lineWidth, ref hasNonSpace, activeSgr,
                        ref breakPos, ref breakResumePos, ref breakResumeWidth, ref breakSgr);
                }
            }

            line.Append(elem);
            lineWidth += elemWidth;
            hasNonSpace = true;

            if (elemWidth == 2) {
                breakPos = line.Length;
                breakResumePos = line.Length;
                breakResumeWidth = lineWidth;
                breakSgr = activeSgr;
            }
        }

        output.Add(line.ToString());
    }

    private static void FlushAtBreak(
        List<string> output,
        StringBuilder line,
        ref int lineWidth,
        ref bool hasNonSpace,
        string? activeSgr,
        ref int breakPos,
        ref int breakResumePos,
        ref int breakResumeWidth,
        ref string? breakSgr) {
        var emitted = line.ToString(0, breakPos);
        if (breakSgr is not null) {
            emitted += "\e[0m";
        }

        output.Add(emitted);

        var remainder = line.ToString(breakResumePos, line.Length - breakResumePos);
        var remainderWidth = lineWidth - breakResumeWidth;
        line.Clear();
        if (breakSgr is not null && remainder.Length > 0) {
            line.Append(breakSgr);
        } else if (activeSgr is not null && remainder.Length == 0) {
            line.Append(activeSgr);
        }

        line.Append(remainder);
        lineWidth = remainderWidth;
        hasNonSpace = remainderWidth > 0;
        breakPos = -1;
        breakResumePos = -1;
        breakResumeWidth = 0;
        breakSgr = null;
    }

    private static void FlushWhole(
        List<string> output,
        StringBuilder line,
        ref int lineWidth,
        ref bool hasNonSpace,
        string? activeSgr,
        ref int breakPos,
        ref int breakResumePos,
        ref int breakResumeWidth,
        ref string? breakSgr) {
        if (activeSgr is not null) {
            line.Append("\e[0m");
        }

        output.Add(line.ToString());
        line.Clear();
        if (activeSgr is not null) {
            line.Append(activeSgr);
        }

        lineWidth = 0;
        hasNonSpace = false;
        breakPos = -1;
        breakResumePos = -1;
        breakResumeWidth = 0;
        breakSgr = null;
    }

    private static string? UpdateSgr(string? current, string seq) => seq switch {
        "\e[0m" or "\e[m" or "\e[22m" => null,
        "\e[1m" or "\e[2m" => seq,
        _ => current
    };

    private static string Sanitize(string text) {
        var needsSanitize = false;
        foreach (var ch in text) {
            if (ch < 0x20 || ch is >= (char)0x7F and <= (char)0x9F) {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize) {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) {
            switch (rune.Value) {
                case '\t':
                    sb.Append("    ");
                    break;
                case < 0x20:
                case >= 0x7F and <= 0x9F:
                    break;
                default:
                    sb.Append(rune);
                    break;
            }
        }

        return sb.ToString();
    }

    private static bool IsWide(int v) => v is
        (>= 0x1100 and <= 0x115F) or
        0x231A or 0x231B or 0x2329 or 0x232A or
        (>= 0x23E9 and <= 0x23EC) or 0x23F0 or 0x23F3 or
        0x25FD or 0x25FE or 0x2614 or 0x2615 or
        (>= 0x2648 and <= 0x2653) or
        0x267F or 0x2693 or 0x26A1 or 0x26AA or 0x26AB or
        0x26BD or 0x26BE or 0x26C4 or 0x26C5 or 0x26CE or 0x26D4 or
        0x26EA or 0x26F2 or 0x26F3 or 0x26F5 or 0x26FA or 0x26FD or
        0x2705 or 0x270A or 0x270B or 0x2728 or 0x274C or 0x274E or
        (>= 0x2753 and <= 0x2755) or 0x2757 or
        (>= 0x2795 and <= 0x2797) or 0x27B0 or 0x27BF or
        0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 or
        (>= 0x2E80 and <= 0x303E) or
        (>= 0x3040 and <= 0xA4CF) or
        (>= 0xA960 and <= 0xA97C) or
        (>= 0xAC00 and <= 0xD7A3) or
        (>= 0xF900 and <= 0xFAFF) or
        (>= 0xFE10 and <= 0xFE19) or
        (>= 0xFE30 and <= 0xFE6F) or
        (>= 0xFF00 and <= 0xFF60) or
        (>= 0xFFE0 and <= 0xFFE6) or
        0x1F004 or 0x1F0CF or 0x1F18E or
        (>= 0x1F191 and <= 0x1F19A) or
        (>= 0x1F200 and <= 0x1F2FF) or
        (>= 0x1F300 and <= 0x1FAFF) or
        (>= 0x20000 and <= 0x3FFFD);
}