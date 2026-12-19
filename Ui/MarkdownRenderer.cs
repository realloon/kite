using System.Buffers;
using System.Text;

namespace Kite.Ui;

internal static class MarkdownRenderer {
    private const string BoldOpen = "\e[1m";
    private const string BoldClose = "\e[22m";
    private const string DimBullet = "\e[2m• \e[22m";

    private static readonly SearchValues<char> InlineMarkers = SearchValues.Create("*_");
    private static readonly SearchValues<char> BlockMarkers = SearchValues.Create("*_-");

    public static string Render(string text, bool allowListMarker = true) {
        if (!text.AsSpan().ContainsAny(allowListMarker ? BlockMarkers : InlineMarkers)) {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var lineStart = allowListMarker;
        var boldChar = '\0';

        for (var index = 0; index < text.Length;) {
            if (lineStart && TryReadListMarker(text, index, out var markerEnd)) {
                result.Append(text.AsSpan(index, markerEnd - index - 2));
                result.Append(DimBullet);
                index = markerEnd;
                lineStart = false;
                continue;
            }

            if (IsStrongMarker(text, index, boldChar)) {
                if (boldChar != '\0') {
                    result.Append(BoldClose);
                    boldChar = '\0';
                } else {
                    result.Append(BoldOpen);
                    boldChar = text[index];
                }

                index += 2;
                lineStart = false;
                continue;
            }

            var value = text[index];
            index += 1;
            result.Append(value);
            lineStart = allowListMarker && value == '\n';
        }

        if (boldChar != '\0') {
            result.Append(BoldClose);
        }

        return result.ToString();
    }

    private static bool TryReadListMarker(string text, int start, out int end) {
        var marker = start;
        while (marker < text.Length && text[marker] == ' ') {
            marker += 1;
        }

        if (marker + 1 >= text.Length || text[marker] is not ('-' or '*') || text[marker + 1] != ' ') {
            end = 0;
            return false;
        }

        end = marker + 2;
        return true;
    }

    private static bool IsStrongMarker(string text, int start, char boldChar) {
        if (start + 1 >= text.Length || text[start] is not ('*' or '_') || text[start] != text[start + 1]) {
            return false;
        }

        if (boldChar != '\0') {
            return text[start] == boldChar && start > 0 && !char.IsWhiteSpace(text[start - 1]);
        }

        return start + 2 < text.Length &&
               !char.IsWhiteSpace(text[start + 2]) &&
               text.AsSpan(start + 2).Contains(text.AsSpan(start, 2), StringComparison.Ordinal);
    }
}