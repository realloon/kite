using System.Text;
using System.Text.Json;
using Kite.Agent;
using Kite.Config;

namespace Kite.Sessions;

internal sealed class SessionStore(string workspace) {
    // Fixed-width state line for in-place updates; padded with trailing spaces.
    private const int StateRecordBytes = 256;
    private const int TitleLength = 48;

    // ponytail: one process-wide lock; use per-session locks if append throughput matters.
    private static readonly Lock FileGate = new();
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly string _directory = Paths.Sessions;

    public string Workspace { get; } = Path.GetFullPath(workspace);

    public IReadOnlyList<Session> List() {
        if (!Directory.Exists(_directory)) {
            return [];
        }

        return [
            .. Directory.EnumerateFiles(_directory, "*.jsonl", SearchOption.TopDirectoryOnly)
                .Select(Load)
                .Where(session => session.Workspace.Equals(Workspace, Paths.Comparison))
                .OrderByDescending(session => session.UpdatedAt)
        ];
    }

    public Session Create() {
        var now = DateTimeOffset.UtcNow;
        var session = new Session {
            Id = Guid.NewGuid().ToString("N"),
            Workspace = Workspace,
            CreatedAt = now,
            UpdatedAt = now
        };
        Paths.EnsurePrivateDirectory(Paths.DataDirectory);
        Paths.EnsurePrivateDirectory(_directory);
        var path = SessionPath(session.Id);
        WriteNewFile(path, FileMode.CreateNew, session);
        Paths.SetPrivateFileMode(path);
        return session;
    }

    public void Append(Session session, IReadOnlyList<ConversationMessage> messages) {
        if (messages.Count == 0) {
            throw new ArgumentException("At least one message is required.", nameof(messages));
        }

        ValidateIdentity(session, checkWorkspace: true);
        lock (FileGate) {
            var path = RequireExistingPath(session.Id);
            var updatedAt = DateTimeOffset.UtcNow;
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) {
                WriteLine(stream, new MessagesLine(updatedAt, [.. messages]));
            }

            session.Messages.AddRange(messages);
            session.UpdatedAt = updatedAt;
        }
    }

    public void Delete(Session session) {
        ValidateIdentity(session, checkWorkspace: true);
        lock (FileGate) {
            File.Delete(RequireExistingPath(session.Id));
        }
    }

    // ponytail: in-place overwriting beats appending a superseded snapshot every turn. The counters
    // live only here, so a checksum could detect a torn write but never repair one.
    public void SaveCost(Session session) {
        ValidateIdentity(session, checkWorkspace: true);
        lock (FileGate) {
            var path = RequireExistingPath(session.Id);
            var header = File.ReadLines(path).FirstOrDefault()
                         ?? throw new InvalidOperationException($"Session file is empty: {path}");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            stream.Seek(Utf8.GetByteCount(header) + 1, SeekOrigin.Begin);
            stream.Write(StateRecord(session));
        }
    }

    public void Truncate(Session session, int targetMessageCount) {
        ValidateIdentity(session, checkWorkspace: true);
        if (targetMessageCount < 0 || targetMessageCount > session.Messages.Count) {
            throw new ArgumentOutOfRangeException(nameof(targetMessageCount));
        }

        if (targetMessageCount == session.Messages.Count) return;

        lock (FileGate) {
            var path = RequireExistingPath(session.Id);
            session.Messages.RemoveRange(targetMessageCount, session.Messages.Count - targetMessageCount);
            session.UpdatedAt = DateTimeOffset.UtcNow;
            WriteNewFile(path, FileMode.Create, session);
        }
    }

    public void RewriteMessages(Session session, IReadOnlyList<ConversationMessage> messages) {
        if (messages.Count == 0) {
            throw new ArgumentException("At least one message is required.", nameof(messages));
        }

        ValidateIdentity(session, checkWorkspace: true);
        lock (FileGate) {
            var path = RequireExistingPath(session.Id);
            session.Messages.Clear();
            session.Messages.AddRange(messages);
            session.UpdatedAt = DateTimeOffset.UtcNow;
            WriteNewFile(path, FileMode.Create, session);
        }
    }

    public static string Label(Session session, bool active) {
        string title;
        if (session.Messages is [SummaryMessage summary, ..]) {
            title = CompactionService.ExtractGoalTitle(summary.Content);
        } else if (session.Messages.OfType<UserMessage>().FirstOrDefault() is { } firstUser) {
            title = new string(firstUser.Content.Where(character => !char.IsControl(character)).ToArray()).Trim();
        } else {
            title = string.Empty;
        }

        if (title.Length == 0) {
            title = "New session";
        }

        if (title.Length > TitleLength) {
            var cut = TitleLength - 1;
            if (char.IsHighSurrogate(title[cut - 1])) {
                cut -= 1;
            }

            title = $"{title[..cut]}…";
        }

        return $"{(active ? "* " : "  ")}{title}\t{session.Id[..8]}";
    }

    // ponytail: any unreadable line fails the whole load, and List() loads every session, so one
    // damaged file blocks them all. A half-written final line is left unhandled until observed.
    private Session Load(string path) {
        Session? session = null;
        var lineNumber = 0;
        foreach (var text in File.ReadLines(path)) {
            lineNumber += 1;
            if (string.IsNullOrWhiteSpace(text)) {
                throw new InvalidOperationException($"Session file contains an empty line: {path}:{lineNumber}");
            }

            switch (ParseLine(text, path, lineNumber)) {
                case HeaderLine header:
                    if (session is not null || lineNumber != 1) {
                        throw new InvalidOperationException(
                            $"Session file has multiple session headers: {path}:{lineNumber}");
                    }

                    session = new Session {
                        Id = header.Id,
                        Workspace = header.Workspace,
                        CreatedAt = header.CreatedAt
                    };
                    break;
                case StateLine state:
                    if (session is null) {
                        throw new InvalidOperationException(
                            $"Session state appears before the header: {path}:{lineNumber}");
                    }

                    session.UpdatedAt = state.UpdatedAt;
                    session.Cost = state.Cost;
                    session.PromptTokens = state.PromptTokens;
                    session.CompletionTokens = state.CompletionTokens;
                    session.CachedTokens = state.CachedTokens;
                    session.LastPromptTokens = state.LastPromptTokens;
                    break;
                case MessagesLine batch:
                    if (session is null) {
                        throw new InvalidOperationException(
                            $"Session messages appear before the header: {path}:{lineNumber}");
                    }

                    if (batch.Messages.Count == 0) {
                        throw new InvalidOperationException($"Session message batch is empty: {path}:{lineNumber}");
                    }

                    session.UpdatedAt = batch.UpdatedAt;
                    session.Messages.AddRange(batch.Messages);
                    break;
            }
        }

        if (session is null) {
            throw new InvalidOperationException($"Session file has no header: {path}");
        }

        var fileId = Path.GetFileNameWithoutExtension(path);
        if (!session.Id.Equals(fileId, StringComparison.Ordinal)) {
            throw new InvalidOperationException($"Session file name does not match its id: {path}");
        }

        ValidateIdentity(session, checkWorkspace: false);
        return session;
    }

    private static SessionLine ParseLine(string text, string path, int lineNumber) {
        try {
            return JsonSerializer.Deserialize(text, SessionJsonContext.Default.SessionLine)
                   ?? throw new InvalidOperationException($"Session line is empty: {path}:{lineNumber}");
        } catch (JsonException ex) {
            throw new InvalidOperationException($"Session line is invalid: {path}:{lineNumber}: {ex.Message}", ex);
        }
    }

    private void ValidateIdentity(Session session, bool checkWorkspace) {
        if (!Guid.TryParseExact(session.Id, "N", out _)) {
            throw new InvalidOperationException($"Session has an invalid id: {session.Id}");
        }

        if (string.IsNullOrWhiteSpace(session.Workspace)) {
            throw new InvalidOperationException($"Session '{session.Id}' has no workspace");
        }

        if (checkWorkspace && !session.Workspace.Equals(Workspace, Paths.Comparison)) {
            throw new InvalidOperationException($"Session '{session.Id}' belongs to another workspace");
        }

        if (session.CreatedAt == default || session.UpdatedAt == default || session.UpdatedAt < session.CreatedAt) {
            throw new InvalidOperationException($"Session '{session.Id}' has invalid timestamps");
        }
    }

    private string SessionPath(string id) => Path.Combine(_directory, $"{id}.jsonl");

    private string RequireExistingPath(string id) {
        var path = SessionPath(id);
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException($"Session file does not exist: {path}");
    }

    private static byte[] StateRecord(Session session) {
        var state = new StateLine(session.UpdatedAt, session.Cost, session.PromptTokens, session.CompletionTokens,
            session.CachedTokens, session.LastPromptTokens);
        var json = JsonSerializer.Serialize<SessionLine>(state, SessionJsonContext.Default.SessionLine);
        var content = Utf8.GetByteCount(json);
        if (content + 1 > StateRecordBytes) {
            throw new InvalidOperationException(
                $"Session state needs {content + 1} bytes but only {StateRecordBytes} are reserved");
        }

        var record = new byte[StateRecordBytes];
        record.AsSpan().Fill((byte)' ');
        Utf8.GetBytes(json, record);
        record[^1] = (byte)'\n';
        return record;
    }

    private static void WriteNewFile(string path, FileMode mode, Session session) {
        using var stream = new FileStream(path, mode, FileAccess.Write, FileShare.Read);
        WriteLine(stream, new HeaderLine(session.Id, session.Workspace, session.CreatedAt));
        stream.Write(StateRecord(session));
        if (session.Messages.Count > 0) {
            WriteLine(stream, new MessagesLine(session.UpdatedAt, session.Messages));
        }
    }

    private static void WriteLine(Stream stream, SessionLine line) {
        stream.Write(Utf8.GetBytes(JsonSerializer.Serialize(line, SessionJsonContext.Default.SessionLine)));
        stream.WriteByte((byte)'\n');
    }
}