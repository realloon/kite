using System.Text;
using Kite.Agent;
using Kite.Config;
using Kite.Sessions;

namespace Kite.Tools;

internal static class FileTools {
    private const string ReadName = "read";
    private const string WriteName = "write";
    private const string PatchName = "patch";

    private const int MaxReadLines = 2_000;
    private const int MaxReadLineLength = 2_000;
    private const int MaxReadBytes = 50 * 1024;
    private const int MaxWriteBytes = 4 * 1024 * 1024;

    private static readonly Lock MutationGate = new();
    private static Encoding StrictUtf8 { get; } = new UTF8Encoding(false, true);

    private const string PatchDescription = """
                                            Apply a patch. The patch language:

                                            *** Begin Patch
                                            *** Add File: <path>        followed by one + line per line of the new file
                                            *** Update File: <path>     followed by one or more hunks
                                            @@ [anchor]                 starts a hunk; optional anchor edits the first block found after this line
                                             <context line>             an unchanged line
                                            -<removed line>
                                            +<added line>
                                            *** Delete File: <path>
                                            *** End Patch

                                            `@@` searches forward for its anchor and is not itself part of the change. Lines are matched exactly, including indentation and blank lines. `*** End of File` on a hunk asserts that hunk ends at the end of the file. Every added line starts with `+`, including the first. There is no rename hunk; add and delete instead. The whole patch is validated before anything is written, and a path may appear only once.
                                            """;

    public static IReadOnlyList<ToolDefinition> Definitions { get; } = [
        new(
            ReadName,
            "Read a file.",
            ToolArgs.Schema("""
                            {
                              "type": "object",
                              "properties": {
                                "path": { "type": "string", "description": "File path." },
                                "offset": { "type": "integer", "minimum": 1, "description": "1-based first line to return. Defaults to 1." },
                                "limit": { "type": "integer", "minimum": 1, "maximum": 2000, "description": "Maximum number of lines to return. Defaults to 2000." }
                              },
                              "required": ["path"],
                              "additionalProperties": false
                            }
                            """)),
        new(
            WriteName,
            "Write a file.",
            ToolArgs.Schema("""
                            {
                              "type": "object",
                              "properties": {
                                "path": { "type": "string", "description": "File path." },
                                "content": { "type": "string", "description": "The complete file content." }
                              },
                              "required": ["path", "content"],
                              "additionalProperties": false
                            }
                            """)),
        new(
            PatchName,
            PatchDescription,
            ToolArgs.Schema("""
                            {
                              "type": "object",
                              "properties": {
                                "patchText": { "type": "string", "description": "A patch containing add, update, or delete file operations." }
                              },
                              "required": ["patchText"],
                              "additionalProperties": false
                            }
                            """))
    ];

    public static string Execute(ToolCall call, string workspace, TurnSnapshot snapshot, CancellationToken ct) =>
        call.Name switch {
            ReadName => Read(call.Arguments, workspace, ct),
            WriteName => Write(call.Arguments, workspace, snapshot, ct),
            PatchName => ApplyPatch(call.Arguments, workspace, snapshot, ct),
            _ => throw new InvalidOperationException($"Unknown tool: {call.Name}")
        };

    private static string Read(string arguments, string workspace, CancellationToken ct) {
        using var document = ToolArgs.ParseObject(arguments, ReadName);
        var root = document.RootElement;
        ToolArgs.RejectUnknownProperties(root, ReadName, "path", "offset", "limit");
        var pathText = ToolArgs.RequiredString(root, ReadName, "path");
        var offset = ToolArgs.OptionalPositiveInteger(root, ReadName, "offset", 1);
        var limit = ToolArgs.OptionalPositiveInteger(root, ReadName, "limit", MaxReadLines, MaxReadLines);
        var path = ResolvePath(pathText, workspace, ReadName);
        EnsureRegularFile(path, ReadName);
        ct.ThrowIfCancellationRequested();

        var output = new StringBuilder();
        var outputBytes = 0;
        using var lines = File.ReadLines(path, StrictUtf8).GetEnumerator();
        var lineNumber = 0;
        while (lineNumber < offset - 1) {
            if (!lines.MoveNext()) {
                throw new InvalidOperationException($"offset is beyond the end of file: {offset}");
            }

            if (IsBinaryText(lines.Current)) {
                throw new InvalidOperationException($"{ReadName} cannot read binary file: {path}");
            }

            lineNumber += 1;
        }

        var selected = 0;
        var nextOffset = 0;
        while (selected < limit && lines.MoveNext()) {
            ct.ThrowIfCancellationRequested();
            lineNumber += 1;
            if (IsBinaryText(lines.Current)) {
                throw new InvalidOperationException($"{ReadName} cannot read binary file: {path}");
            }

            var rendered = $"{lineNumber}: {FormatLine(lines.Current)}";
            var byteCount = Encoding.UTF8.GetByteCount(rendered);
            var separatorBytes = selected == 0 ? 0 : 1;
            if (outputBytes + separatorBytes + byteCount > MaxReadBytes) {
                nextOffset = lineNumber;
                break;
            }

            if (output.Length > 0) {
                output.Append('\n');
            }

            output.Append(rendered);
            outputBytes += separatorBytes + byteCount;
            selected += 1;
        }

        if (nextOffset == 0 && selected == limit && lines.MoveNext()) {
            nextOffset = lineNumber + 1;
        }

        var result = output.Length == 0 ? "[empty file]" : output.ToString();
        return nextOffset == 0 ? result : $"{result}\n[truncated; next offset: {nextOffset}]";
    }

    private static string Write(string arguments, string workspace, TurnSnapshot snapshot, CancellationToken ct) {
        using var document = ToolArgs.ParseObject(arguments, WriteName);
        var root = document.RootElement;
        ToolArgs.RejectUnknownProperties(root, WriteName, "path", "content");
        var pathText = ToolArgs.RequiredString(root, WriteName, "path");
        var content = ToolArgs.RequiredString(root, WriteName, "content");
        var path = ResolvePath(pathText, workspace, WriteName);

        lock (MutationGate) {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(path)) {
                throw new InvalidOperationException($"path is a directory: {pathText}");
            }

            snapshot.Capture(path);

            var existed = File.Exists(path);
            var bom = existed && HasUtf8Bom(path);
            WriteTextAtomic(path, content, bom);
            return $"{(existed ? "Updated" : "Created")} {Paths.Display(path, workspace)}";
        }
    }

    private static string ApplyPatch(string arguments, string workspace, TurnSnapshot snapshot, CancellationToken ct) {
        using var document = ToolArgs.ParseObject(arguments, PatchName);
        var root = document.RootElement;
        ToolArgs.RejectUnknownProperties(root, PatchName, "patchText");
        var operations = ParsePatch(ToolArgs.RequiredString(root, PatchName, "patchText"));

        lock (MutationGate) {
            var changes = new List<PendingChange>(operations.Count);
            var paths = new HashSet<string>(Paths.Comparer);
            foreach (var operation in operations) {
                ct.ThrowIfCancellationRequested();
                var path = ResolvePath(operation.Path, workspace, PatchName);
                if (!paths.Add(path)) {
                    throw new InvalidOperationException(
                        $"patch contains the same path more than once: {operation.Path}");
                }

                switch (operation) {
                    case AddFileOp add:
                        if (File.Exists(path) || Directory.Exists(path)) {
                            throw new InvalidOperationException($"cannot add an existing path: {add.Path}");
                        }

                        ValidateTextSize(add.Content);
                        changes.Add(new WriteChange(path, add.Content, false));
                        break;
                    case DeleteFileOp:
                        EnsureRegularFile(path, PatchName);
                        changes.Add(new DeleteChange(path));
                        break;
                    case UpdateFileOp update:
                        EnsureRegularFile(path, PatchName);
                        var source = ReadText(path);
                        var content = ApplyUpdate(source, update.Hunks, update.Path);
                        ValidateTextSize(content);
                        changes.Add(new WriteChange(path, content, source.Bom));
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown patch operation: {operation.GetType().Name}");
                }
            }

            foreach (var change in changes) {
                ct.ThrowIfCancellationRequested();
                snapshot.Capture(change.Path);
                switch (change) {
                    case DeleteChange:
                        File.Delete(change.Path);
                        break;
                    case WriteChange write:
                        WriteTextAtomic(write.Path, write.Content, write.Bom);
                        break;
                }
            }

            return changes.Count == 1
                ? $"Applied patch to {Paths.Display(changes[0].Path, workspace)}"
                : $"Applied patch to {changes.Count} files";
        }
    }

    private static List<PatchOperation> ParsePatch(string patchText) {
        var lines = NormalizeLineEndings(patchText).Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) {
            lines.RemoveAt(lines.Count - 1);
        }

        if (lines.Count < 2 || lines[0] != "*** Begin Patch" || lines[^1] != "*** End Patch") {
            throw new InvalidOperationException("patch must start with '*** Begin Patch' and end with '*** End Patch'");
        }

        var operations = new List<PatchOperation>();
        var end = lines.Count - 1;
        var index = 1;
        while (index < end) {
            var line = lines[index];
            if (line.StartsWith("*** Add File:", StringComparison.Ordinal)) {
                var path = PatchPath(line, "*** Add File:");
                index += 1;
                var content = new List<string>();
                while (index < end && !lines[index].StartsWith("***", StringComparison.Ordinal)) {
                    if (!lines[index].StartsWith('+')) {
                        throw new InvalidOperationException($"invalid add line for {path}: {lines[index]}");
                    }

                    content.Add(lines[index][1..]);
                    index += 1;
                }

                if (content.Count == 0) {
                    throw new InvalidOperationException($"add operation has no content: {path}");
                }

                operations.Add(new AddFileOp(path, string.Join('\n', content) + '\n'));
                continue;
            }

            if (line.StartsWith("*** Delete File:", StringComparison.Ordinal)) {
                operations.Add(new DeleteFileOp(PatchPath(line, "*** Delete File:")));
                index += 1;
                continue;
            }

            if (!line.StartsWith("*** Update File:", StringComparison.Ordinal)) {
                throw new InvalidOperationException($"invalid patch line: {line}");
            }

            var updatePath = PatchPath(line, "*** Update File:");
            index += 1;
            var hunks = new List<PatchHunk>();
            while (index < end && lines[index].StartsWith("@@", StringComparison.Ordinal)) {
                var trimmed = lines[index][2..].Trim();
                var context = trimmed.Length == 0 ? null : trimmed;
                index += 1;
                var oldLines = new List<string>();
                var newLines = new List<string>();
                var endOfFile = false;
                while (index < end) {
                    line = lines[index];
                    if (line.StartsWith("@@", StringComparison.Ordinal)) break;
                    if (line == "*** End of File") {
                        endOfFile = true;
                        index += 1;
                        break;
                    }

                    if (line.StartsWith("***", StringComparison.Ordinal)) break;

                    if (line.Length == 0 || line[0] == ' ') {
                        var value = line.Length == 0 ? string.Empty : line[1..];
                        oldLines.Add(value);
                        newLines.Add(value);
                    } else if (line[0] == '-') {
                        oldLines.Add(line[1..]);
                    } else if (line[0] == '+') {
                        newLines.Add(line[1..]);
                    } else {
                        throw new InvalidOperationException($"invalid update line for {updatePath}: {line}");
                    }

                    index += 1;
                }

                if (oldLines.Count == 0 && newLines.Count == 0) {
                    throw new InvalidOperationException($"update hunk is empty: {updatePath}");
                }

                hunks.Add(new PatchHunk(context, oldLines, newLines, endOfFile));
            }

            if (hunks.Count == 0) {
                throw new InvalidOperationException($"update operation has no hunks: {updatePath}");
            }

            operations.Add(new UpdateFileOp(updatePath, hunks));
        }

        return operations;
    }

    private static string ApplyUpdate(TextFile source, IReadOnlyList<PatchHunk> hunks, string displayPath) {
        var lines = SplitLines(source.Text);
        var cursor = 0;
        foreach (var hunk in hunks) {
            if (hunk.Context is not null) {
                var contextIndex = FindContext(lines, hunk.Context, cursor);
                if (contextIndex < 0) {
                    throw new InvalidOperationException($"failed to find context '{hunk.Context}' in {displayPath}");
                }

                cursor = contextIndex + 1;
            }

            var start = hunk.OldLines.Count == 0
                ? hunk.Context is null ? lines.Count : cursor
                : FindSequence(lines, hunk.OldLines, cursor);
            if (start < 0) {
                throw new InvalidOperationException(
                    $"failed to find expected lines in {displayPath}:\n{string.Join('\n', hunk.OldLines)}");
            }

            if (hunk.EndOfFile && start + hunk.OldLines.Count != lines.Count) {
                throw new InvalidOperationException($"expected the patch hunk to end at the end of {displayPath}");
            }

            lines.RemoveRange(start, hunk.OldLines.Count);
            lines.InsertRange(start, hunk.NewLines);
            cursor = start + hunk.NewLines.Count;
        }

        var content = string.Join('\n', lines);
        if (source.Text.EndsWith('\n') && lines.Count > 0) {
            content += '\n';
        }

        return content.Replace("\n", source.Newline, StringComparison.Ordinal);
    }

    private static List<string> SplitLines(string text) {
        if (text.Length == 0) {
            return [];
        }

        var lines = NormalizeLineEndings(text).Split('\n').ToList();
        if (lines[^1].Length == 0) {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static int FindContext(List<string> lines, string context, int start) {
        for (var index = Math.Max(0, start); index < lines.Count; index++) {
            if (lines[index].AsSpan().Trim().Equals(context, StringComparison.Ordinal)) {
                return index;
            }
        }

        return -1;
    }

    private static int FindSequence(List<string> lines, IReadOnlyList<string> sequence, int start) {
        if (sequence.Count == 0) {
            return -1;
        }

        for (var index = Math.Max(0, start); index + sequence.Count <= lines.Count; index++) {
            var matches = true;
            for (var offset = 0; offset < sequence.Count; offset++) {
                if (lines[index + offset].Equals(sequence[offset], StringComparison.Ordinal)) continue;

                matches = false;
                break;
            }

            if (matches) {
                return index;
            }
        }

        return -1;
    }

    private static string PatchPath(string line, string marker) {
        var path = line[marker.Length..].Trim();
        return path.Length == 0 ? throw new InvalidOperationException($"patch path is empty after '{marker}'") : path;
    }

    private static string FormatLine(string line) {
        if (line.Length <= MaxReadLineLength) {
            return line;
        }

        var length = MaxReadLineLength;
        if (char.IsHighSurrogate(line[length - 1])) {
            length -= 1;
        }

        return $"{line[..length]}... [line truncated]";
    }

    private static void EnsureRegularFile(string path, string toolName) {
        if (Directory.Exists(path)) {
            throw new InvalidOperationException($"{toolName} path is a directory: {path}");
        }

        if (!File.Exists(path)) {
            throw new FileNotFoundException($"{toolName} file does not exist: {path}");
        }
    }

    private static string ResolvePath(string path, string workingDirectory, string toolName) {
        if (string.IsNullOrWhiteSpace(path)) {
            throw new InvalidOperationException($"{toolName} path must not be empty");
        }

        var root = Path.GetFullPath(workingDirectory);
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
    }

    private static bool IsBinaryText(ReadOnlySpan<char> text) => text.Contains('\0');

    private static TextFile ReadText(string path) {
        var bytes = File.ReadAllBytes(path);
        var bom = bytes is [0xEF, 0xBB, 0xBF, ..];
        var text = StrictUtf8.GetString(bytes.AsSpan(bom ? 3 : 0));
        if (IsBinaryText(text)) {
            throw new InvalidOperationException($"file is binary: {path}");
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return new TextFile(text, bom, newline);
    }

    private static bool HasUtf8Bom(string path) {
        using var stream = File.OpenRead(path);
        Span<byte> prefix = stackalloc byte[3];
        return stream.Read(prefix) == 3 && prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF;
    }

    private static void WriteTextAtomic(string path, string content, bool preserveBom) {
        ValidateTextSize(content);

        var output = preserveBom && !content.StartsWith('\uFEFF') ? $"\uFEFF{content}" : content;
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporaryPath, output, StrictUtf8);
            File.Move(temporaryPath, path, overwrite: true);
        } finally {
            if (File.Exists(temporaryPath)) {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void ValidateTextSize(string content) {
        if (StrictUtf8.GetByteCount(content) <= MaxWriteBytes) return;

        throw new InvalidOperationException($"content exceeds the {MaxWriteBytes / 1024 / 1024} MiB limit");
    }

    private static string NormalizeLineEndings(string text) => text
        .Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n');

    private abstract record PatchOperation(string Path);

    private sealed record AddFileOp(string Path, string Content) : PatchOperation(Path);

    private sealed record DeleteFileOp(string Path) : PatchOperation(Path);

    private sealed record UpdateFileOp(string Path, IReadOnlyList<PatchHunk> Hunks) : PatchOperation(Path);

    private sealed record PatchHunk(
        string? Context,
        IReadOnlyList<string> OldLines,
        IReadOnlyList<string> NewLines,
        bool EndOfFile);

    private abstract record PendingChange(string Path);

    private sealed record DeleteChange(string Path) : PendingChange(Path);

    private sealed record WriteChange(string Path, string Content, bool Bom) : PendingChange(Path);

    private sealed record TextFile(string Text, bool Bom, string Newline);
}