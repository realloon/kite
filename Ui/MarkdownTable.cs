using System.Text;

namespace Kite.Ui;

internal static class MarkdownTable {
    private enum Alignment {
        Left,
        Center,
        Right
    }

    public static bool IsCandidate(string line) => line.Contains('|');

    public static bool IsTableStart(string headerLine, string separatorLine) =>
        TryParseRow(headerLine, out var header) &&
        TryParseSeparator(separatorLine, header.Count, out _);

    public static bool TryRender(ReadOnlySpan<string> lines, int width, List<string> output) {
        if (lines.Length < 2 ||
            !TryParseRow(lines[0], out var headerCells) ||
            !TryParseSeparator(lines[1], headerCells.Count, out var alignments)) {
            return false;
        }

        var columnCount = headerCells.Count;
        var overhead = columnCount * 3 + 1;
        if (width < overhead + columnCount) {
            return false;
        }

        var renderedRows = new List<string[]>(lines.Length - 1);
        var colWidths = new int[columnCount];
        var minWidths = new int[columnCount];
        Array.Fill(colWidths, 1);
        Array.Fill(minWidths, 1);

        AddRenderedRow(headerCells, isHeader: true, renderedRows, colWidths, minWidths);
        for (var i = 2; i < lines.Length; i++) {
            if (!TryParseRow(lines[i], out var rowCells)) {
                return false;
            }

            AddRenderedRow(rowCells, isHeader: false, renderedRows, colWidths, minWidths);
        }

        if (width < overhead + minWidths.Sum()) {
            return false;
        }

        FitWidths(colWidths, minWidths, width - overhead);

        output.Add(BuildBorder('┌', '┬', '┐', colWidths));
        EmitRow(renderedRows[0], colWidths, alignments, bold: true, output);
        if (renderedRows.Count > 1) {
            output.Add(BuildBorder('├', '┼', '┤', colWidths));
            for (var r = 1; r < renderedRows.Count; r++) {
                EmitRow(renderedRows[r], colWidths, alignments, bold: false, output);
            }
        }

        output.Add(BuildBorder('└', '┴', '┘', colWidths));
        return true;
    }

    private static void AddRenderedRow(
        List<string> rawCells,
        bool isHeader,
        List<string[]> renderedRows,
        int[] colWidths,
        int[] minWidths) {
        var columnCount = colWidths.Length;
        var rendered = new string[columnCount];
        for (var c = 0; c < columnCount; c++) {
            var raw = c < rawCells.Count ? rawCells[c] : string.Empty;
            var text = MarkdownRenderer.Render(CellTextLayout.Sanitize(raw), allowListMarker: false);
            if (isHeader) {
                text = AnsiText.Strip(text);
            }

            rendered[c] = text;
            var (cellWidth, hasWide) = CellTextLayout.MeasureVisible(text);
            if (cellWidth > colWidths[c]) {
                colWidths[c] = cellWidth;
            }

            if (hasWide) {
                minWidths[c] = 2;
            }
        }

        renderedRows.Add(rendered);
    }

    private static void FitWidths(int[] widths, int[] minWidths, int budget) {
        var excess = widths.Sum() - budget;
        while (excess > 0) {
            var max = 0;
            for (var i = 0; i < widths.Length; i++) {
                if (widths[i] > minWidths[i] && widths[i] > max) {
                    max = widths[i];
                }
            }

            if (max == 0) break;

            for (var i = 0; i < widths.Length && excess > 0; i++) {
                if (widths[i] != max || widths[i] <= minWidths[i]) continue;

                widths[i] -= 1;
                excess -= 1;
            }
        }
    }

    private static void EmitRow(string[] cells, int[] colWidths, Alignment[] alignments, bool bold,
        List<string> output) {
        var wrapped = new List<string>[cells.Length];
        var height = 1;
        for (var c = 0; c < cells.Length; c++) {
            var cellLines = new List<string>();
            CellTextLayout.WrapRendered(cells[c], colWidths[c], cellLines);
            wrapped[c] = cellLines;
            if (cellLines.Count > height) {
                height = cellLines.Count;
            }
        }

        var rowBuilder = new StringBuilder();
        for (var sub = 0; sub < height; sub++) {
            rowBuilder.Clear();
            rowBuilder.Append("\e[2m│\e[0m");
            for (var c = 0; c < cells.Length; c++) {
                var content = sub < wrapped[c].Count ? wrapped[c][sub] : string.Empty;
                var visible = CellTextLayout.VisibleWidth(content);
                var pad = colWidths[c] - visible;
                var (padLeft, padRight) = alignments[c] switch {
                    Alignment.Right => (pad, 0),
                    Alignment.Center => (pad / 2, pad - pad / 2),
                    _ => (0, pad)
                };

                rowBuilder.Append(' ', padLeft + 1);
                if (content.Length > 0) {
                    if (bold) {
                        rowBuilder.Append("\e[1m").Append(content).Append("\e[0m");
                    } else {
                        rowBuilder.Append(content);
                    }
                }

                rowBuilder.Append(' ', padRight + 1).Append("\e[2m│\e[0m");
            }

            output.Add(rowBuilder.ToString());
        }
    }

    private static string BuildBorder(char left, char mid, char right, int[] colWidths) {
        var sb = new StringBuilder();
        sb.Append("\e[2m").Append(left);
        for (var c = 0; c < colWidths.Length; c++) {
            if (c > 0) {
                sb.Append(mid);
            }

            sb.Append('─', colWidths[c] + 2);
        }

        sb.Append(right).Append("\e[0m");
        return sb.ToString();
    }

    private static bool TryParseRow(string line, out List<string> cells) {
        var trimmed = line.AsSpan().Trim();
        if (!trimmed.Contains('|')) {
            cells = [];
            return false;
        }

        var start = trimmed[0] == '|' ? 1 : 0;
        var end = trimmed.Length;
        if (end > start && trimmed[end - 1] == '|' && !IsEscaped(trimmed, end - 1)) {
            end -= 1;
        }

        var content = trimmed[start..end];
        cells = [];
        var cellStart = 0;
        var hasEscapedPipe = false;

        for (var i = 0; i < content.Length; i++) {
            if (content[i] != '|') continue;

            if (IsEscaped(content, i)) {
                hasEscapedPipe = true;
                continue;
            }

            AddCell(content[cellStart..i], hasEscapedPipe, cells);
            cellStart = i + 1;
            hasEscapedPipe = false;
        }

        AddCell(content[cellStart..], hasEscapedPipe, cells);
        return true;
    }

    private static void AddCell(ReadOnlySpan<char> raw, bool hasEscapedPipe, List<string> cells) {
        var trimmed = raw.Trim();
        if (!hasEscapedPipe) {
            cells.Add(trimmed.ToString());
            return;
        }

        var sb = new StringBuilder(trimmed.Length);
        for (var i = 0; i < trimmed.Length; i++) {
            if (trimmed[i] == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|' && !IsEscaped(trimmed, i)) {
                sb.Append('|');
                i += 1;
                continue;
            }

            sb.Append(trimmed[i]);
        }

        cells.Add(sb.ToString());
    }

    private static bool TryParseSeparator(string line, int expectedColumns, out Alignment[] alignments) {
        alignments = [];
        if (!TryParseRow(line, out var cells) || cells.Count != expectedColumns) {
            return false;
        }

        var parsed = new Alignment[cells.Count];
        for (var i = 0; i < cells.Count; i++) {
            var span = cells[i].AsSpan();
            var leftColon = span.StartsWith(':');
            if (leftColon) {
                span = span[1..];
            }

            var rightColon = span.EndsWith(':');
            if (rightColon) {
                span = span[..^1];
            }

            if (span.IsEmpty || span.ContainsAnyExcept('-')) {
                return false;
            }

            parsed[i] = (leftColon, rightColon) switch {
                (true, true) => Alignment.Center,
                (false, true) => Alignment.Right,
                _ => Alignment.Left
            };
        }

        alignments = parsed;
        return true;
    }

    private static bool IsEscaped(ReadOnlySpan<char> text, int index) {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && text[i] == '\\'; i--) {
            backslashes += 1;
        }

        return (backslashes & 1) == 1;
    }
}