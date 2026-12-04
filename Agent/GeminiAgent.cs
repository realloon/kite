using System.Text;
using System.Text.Json;
using Kite.Config;

namespace Kite.Agent;

internal sealed class GeminiAgent : AgentClient {
    private static readonly JsonElement EmptyArgs = ParseArgs("{}");

    private readonly ContentDto _systemInstruction;
    private readonly List<JsonElement> _tools;
    private readonly ToolConfigDto? _toolConfig;
    private readonly GenerationConfigDto _generationConfig;

    public GeminiAgent(
        string apiKey,
        ModelPreset model,
        string? variant,
        string instructions,
        IReadOnlyList<ToolDefinition> localTools)
        : base(
            apiKey,
            model,
            $"/models/{Uri.EscapeDataString(model.Id)}:streamGenerateContent?alt=sse",
            variant,
            instructions) {
        _systemInstruction = new ContentDto { Parts = [new PartDto { Text = Instructions }] };
        // Advertised on every request (including compaction) to preserve prefix cache.
        _tools = [
            .. model.Tools,
            JsonSerializer.SerializeToElement(
                new GeminiToolDto {
                    FunctionDeclarations = [
                        .. localTools.Select(tool => new FunctionDeclarationDto {
                            Name = tool.Name,
                            Description = tool.Description,
                            ParametersJsonSchema = tool.Parameters
                        })
                    ]
                },
                AgentJsonContext.Default.GeminiToolDto)
        ];
        _toolConfig = model.Tools.Count > 0
            ? new ToolConfigDto { IncludeServerSideToolInvocations = true }
            : null;
        _generationConfig = new GenerationConfigDto {
            MaxOutputTokens = model.Limit.Output,
            ThinkingConfig = ReasoningEffort is null
                ? null
                : new ThinkingConfigDto {
                    ThinkingLevel = ReasoningEffort.ToUpperInvariant(),
                    IncludeThoughts = true
                }
        };
    }

    public override Task<AgentReply> StreamReplyAsync(
        IReadOnlyList<ConversationMessage> conversation,
        string sessionId,
        Func<AgentEvent, Task> onEvent,
        Func<IReadOnlyList<ToolCall>, CancellationToken, Task<IReadOnlyList<string>>>? executeToolCalls,
        CancellationToken ct) =>
        RunToolLoopAsync(
            BuildContents(conversation),
            contents => StreamRoundAsync(contents, sessionId, onEvent, ct),
            AppendToolRound,
            executeToolCalls,
            ct);

    protected override void Authenticate(HttpRequestMessage request, string key) =>
        request.Headers.TryAddWithoutValidation("x-goog-api-key", key);

    private static void AppendToolRound(List<ContentDto> contents, RoundResult round, IReadOnlyList<string> outputs) {
        if (round.Text.Length > 0) {
            AppendPart(contents, "model", new PartDto { Text = round.Text });
        }

        foreach (var call in round.Calls) {
            AppendPart(contents, "model", ToFunctionCallPart(call.Id, call.Name, call.Arguments, call.ThoughtSignature));
        }

        for (var i = 0; i < round.Calls.Count; i++) {
            var call = round.Calls[i];
            AppendPart(contents, "user", ToFunctionResponsePart(call.Id, call.Name, outputs[i]));
        }
    }

    private async Task<RoundResult> StreamRoundAsync(
        List<ContentDto> contents,
        string sessionId,
        Func<AgentEvent, Task> onEvent,
        CancellationToken ct) {
        var request = new GenerateContentRequest {
            SystemInstruction = _systemInstruction,
            Contents = contents,
            Tools = _tools,
            ToolConfig = _toolConfig,
            GenerationConfig = _generationConfig
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(request, AgentJsonContext.Default.GenerateContentRequest);
        using var httpRequest = CreateRequest(json, sessionId);
        using var response = await SendAsync(httpRequest, ct);

        var text = new StringBuilder();
        var calls = new List<ToolCall>();
        var promptTokens = 0;
        var completionTokens = 0;
        var cachedTokens = 0;
        string? finishReason = null;
        string? blockReason = null;
        string? failure = null;

        var (_, interrupted) = await ReadSseAsync(response, "Gemini", async root => {
            if (ReadErrorMessage(root) is { Length: > 0 } error) {
                failure = error;
                return true;
            }

            if (root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object) {
                promptTokens = ReadInt(usage, "promptTokenCount") + ReadInt(usage, "toolUsePromptTokenCount");
                completionTokens = ReadInt(usage, "candidatesTokenCount") + ReadInt(usage, "thoughtsTokenCount");
                cachedTokens = ReadInt(usage, "cachedContentTokenCount");
            }

            if (root.TryGetProperty("candidates", out var candidates) &&
                candidates.ValueKind == JsonValueKind.Array &&
                candidates.GetArrayLength() > 0 &&
                candidates[0] is { ValueKind: JsonValueKind.Object } candidate) {
                if (candidate.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.Object &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array) {
                    foreach (var part in parts.EnumerateArray()) {
                        if (part.ValueKind != JsonValueKind.Object) continue;

                        if (ReadString(part, "text") is { Length: > 0 } delta) {
                            if (part.TryGetProperty("thought", out var thought) &&
                                thought.ValueKind == JsonValueKind.True) {
                                await onEvent(AgentEvent.ReasoningDelta(delta));
                            } else {
                                text.Append(delta);
                                await onEvent(AgentEvent.TextDelta(delta));
                            }
                        } else if (part.TryGetProperty("functionCall", out var fnCall) &&
                                   fnCall.ValueKind == JsonValueKind.Object) {
                            var args = fnCall.TryGetProperty("args", out var argsElement) &&
                                       argsElement.ValueKind == JsonValueKind.Object
                                ? argsElement.GetRawText()
                                : "{}";
                            calls.Add(new ToolCall(
                                ReadString(fnCall, "id") ?? string.Empty,
                                ReadString(fnCall, "name") ?? string.Empty,
                                args,
                                ReadString(part, "thoughtSignature")));
                        }
                    }
                }

                if (ReadString(candidate, "finishReason") is { Length: > 0 } reason) {
                    finishReason = reason;
                }
            }

            if (root.TryGetProperty("promptFeedback", out var feedback) &&
                feedback.ValueKind == JsonValueKind.Object &&
                ReadString(feedback, "blockReason") is { Length: > 0 } blocked) {
                blockReason = blocked;
            }

            // Gemini SSE ends on stream close rather than [DONE], and usageMetadata can arrive on the final chunk.
            return false;
        }, ct);

        if (failure is not null) {
            throw new InvalidOperationException(failure);
        }

        if (!interrupted) {
            if (blockReason is not null) {
                throw new InvalidOperationException($"Gemini blocked the prompt: {blockReason}");
            }

            if (finishReason is null) {
                throw new InvalidOperationException("Gemini stream ended before finishReason");
            }

            if (finishReason is not ("STOP" or "MAX_TOKENS")) {
                throw new InvalidOperationException($"Gemini generation stopped: {finishReason}");
            }
        }

        return new RoundResult(text.ToString(), calls, promptTokens, completionTokens, cachedTokens, interrupted);
    }

    private static List<ContentDto> BuildContents(IReadOnlyList<ConversationMessage> conversation) {
        var contents = new List<ContentDto>();

        foreach (var message in conversation) {
            switch (message) {
                case UserMessage user:
                    AppendPart(contents, "user", new PartDto { Text = user.Content });
                    break;
                case SummaryMessage summary:
                    AppendPart(contents, "user", new PartDto { Text = summary.ToPromptText() });
                    break;
                case AssistantMessage assistant:
                    AppendPart(contents, "model", new PartDto { Text = assistant.Content });
                    break;
                case FunctionCallMessage call:
                    AppendPart(contents, "model",
                        ToFunctionCallPart(call.CallId, call.Name, call.Arguments, call.ThoughtSignature));
                    break;
                case FunctionCallOutputMessage output:
                    AppendPart(contents, "user", ToFunctionResponsePart(output.CallId, output.Name, output.Output));
                    break;
                default:
                    throw new InvalidOperationException($"Unknown conversation message: {message.GetType().Name}");
            }
        }

        return contents;
    }

    private static void AppendPart(List<ContentDto> contents, string role, PartDto part) {
        if (contents.Count > 0 && contents[^1].Role == role) {
            contents[^1].Parts.Add(part);
            return;
        }

        contents.Add(new ContentDto { Role = role, Parts = [part] });
    }

    private static PartDto ToFunctionCallPart(string id, string name, string arguments, string? thoughtSignature) =>
        new() {
            FunctionCall = new FunctionCallDto {
                Id = id.Length > 0 ? id : null,
                Name = name,
                Args = ParseArgs(arguments)
            },
            ThoughtSignature = thoughtSignature
        };

    private static PartDto ToFunctionResponsePart(string id, string name, string output) => new() {
        FunctionResponse = new FunctionResponseDto {
            Id = id.Length > 0 ? id : null,
            Name = name,
            Response = new FunctionResponsePayload(output)
        }
    };

    private static JsonElement ParseArgs(string arguments) {
        try {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : EmptyArgs;
        } catch (JsonException) {
            return EmptyArgs;
        }
    }

    internal sealed class GenerateContentRequest {
        public required ContentDto SystemInstruction { get; init; }
        public required List<ContentDto> Contents { get; init; }
        public required List<JsonElement> Tools { get; init; }
        public ToolConfigDto? ToolConfig { get; init; }
        public required GenerationConfigDto GenerationConfig { get; init; }
    }

    internal sealed class ToolConfigDto {
        public bool IncludeServerSideToolInvocations { get; init; }
    }

    internal sealed class ContentDto {
        public string? Role { get; init; }
        public required List<PartDto> Parts { get; init; }
    }

    internal sealed class PartDto {
        public string? Text { get; init; }
        public FunctionCallDto? FunctionCall { get; init; }
        public FunctionResponseDto? FunctionResponse { get; init; }
        public string? ThoughtSignature { get; init; }
    }

    internal sealed class FunctionCallDto {
        public string? Id { get; init; }
        public required string Name { get; init; }
        public required JsonElement Args { get; init; }
    }

    internal sealed class FunctionResponseDto {
        public string? Id { get; init; }
        public required string Name { get; init; }
        public required FunctionResponsePayload Response { get; init; }
    }

    internal sealed record FunctionResponsePayload(string Output);

    internal sealed class GenerationConfigDto {
        public int MaxOutputTokens { get; init; }
        public ThinkingConfigDto? ThinkingConfig { get; init; }
    }

    internal sealed class ThinkingConfigDto {
        public required string ThinkingLevel { get; init; }
        public bool IncludeThoughts { get; init; }
    }

    internal sealed class GeminiToolDto {
        public required List<FunctionDeclarationDto> FunctionDeclarations { get; init; }
    }

    internal sealed class FunctionDeclarationDto {
        public required string Name { get; init; }
        public required string Description { get; init; }
        public required JsonElement ParametersJsonSchema { get; init; }
    }
}