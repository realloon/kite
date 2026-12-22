using System.Text.Json;
using System.Text.Json.Serialization;
using Kite.Config;

namespace Kite.Agent;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(UserMessage), "user")]
[JsonDerivedType(typeof(AssistantMessage), "assistant")]
[JsonDerivedType(typeof(FunctionCallMessage), "function_call")]
[JsonDerivedType(typeof(FunctionCallOutputMessage), "function_call_output")]
[JsonDerivedType(typeof(SummaryMessage), "summary")]
internal abstract record ConversationMessage {
    public static UserMessage User(string text) => new(text);
    public static AssistantMessage Assistant(string text) => new(text);

    public static FunctionCallMessage FunctionCall(ToolCall call) =>
        new(call.Id, call.Name, call.Arguments, call.ThoughtSignature);

    public static FunctionCallOutputMessage FunctionCallOutput(ToolCall call, string output) =>
        new(call.Id, call.Name, output);

    public static SummaryMessage Summary(string summary) => new(summary);
}

internal sealed record UserMessage(string Content) : ConversationMessage;

internal sealed record AssistantMessage(string Content) : ConversationMessage;

internal sealed record FunctionCallMessage(
    string CallId,
    string Name,
    string Arguments,
    string? ThoughtSignature = null) : ConversationMessage;

internal sealed record FunctionCallOutputMessage(string CallId, string Name, string Output) : ConversationMessage;

internal sealed record SummaryMessage(string Content) : ConversationMessage {
    public string ToPromptText() =>
        $"The conversation history before this point was compacted into the following summary:\n\n<summary>\n{Content}\n</summary>";
}

internal enum AgentEventKind {
    TextDelta,
    ReasoningDelta
}

internal readonly record struct AgentEvent(AgentEventKind Kind, string Text) {
    public static AgentEvent TextDelta(string text) => new(AgentEventKind.TextDelta, text);
    public static AgentEvent ReasoningDelta(string text) => new(AgentEventKind.ReasoningDelta, text);
}

internal sealed record AgentReply(int PromptTokens, int CompletionTokens, int CachedTokens = 0, int ContextTokens = 0) {
    public static readonly AgentReply Empty = new(0, 0);
}

internal sealed record ToolCall(
    string Id,
    string Name,
    string Arguments,
    string? ThoughtSignature = null) {
    private static readonly string[] PatchMarkers = ["*** Update File:", "*** Add File:", "*** Delete File:"];

    public string FormatPreview(string workspace) => FormatPreview(Name, Arguments, workspace);

    public static string FormatPreview(string name, string arguments, string workspace) {
        var preview = ExtractDetail(name, arguments, workspace)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

        return preview.Length == 0
            ? $"• {name}"
            : $"• {name} {preview}";
    }

    private static string ExtractDetail(string name, string arguments, string workspace) {
        try {
            using var document = JsonDocument.Parse(arguments);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                return arguments;
            }

            switch (name) {
                case "patch" when
                    root.TryGetProperty("patchText", out var patchText) &&
                    patchText.ValueKind == JsonValueKind.String &&
                    patchText.GetString() is { } rawPatch &&
                    ExtractPatchPaths(rawPatch, workspace) is { Length: > 0 } paths:
                    return paths;
                case "read" or "write" when
                    root.TryGetProperty("path", out var path) &&
                    path.ValueKind == JsonValueKind.String &&
                    path.GetString() is { } pathValue:
                    return Paths.Display(pathValue, workspace);
            }

            string? singleValue = null;
            var count = 0;
            foreach (var property in root.EnumerateObject()) {
                count += 1;
                if (count > 1 || property.Value.ValueKind != JsonValueKind.String) {
                    return arguments;
                }

                singleValue = property.Value.GetString();
            }

            return count == 0 ? string.Empty : singleValue ?? arguments;
        } catch (JsonException) {
            return arguments;
        }
    }

    private static string ExtractPatchPaths(string patchText, string workspace) {
        var paths = new List<string>();
        foreach (var rawLine in patchText.Split('\n')) {
            var line = rawLine.AsSpan().TrimEnd('\r');
            foreach (var marker in PatchMarkers) {
                if (!line.StartsWith(marker, StringComparison.Ordinal)) continue;

                var path = line[marker.Length..].Trim();
                if (!path.IsEmpty) {
                    paths.Add(Paths.Display(path.ToString(), workspace));
                }

                break;
            }
        }

        return string.Join(", ", paths);
    }
}

internal sealed record ToolDefinition(string Name, string Description, JsonElement Parameters) {
    public string Type { get; } = "function";
}