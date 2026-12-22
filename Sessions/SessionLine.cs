using System.Text.Json.Serialization;
using Kite.Agent;

namespace Kite.Sessions;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HeaderLine), "session")]
[JsonDerivedType(typeof(StateLine), "state")]
[JsonDerivedType(typeof(MessagesLine), "messages")]
internal abstract record SessionLine;

internal sealed record HeaderLine(string Id, string Workspace, DateTimeOffset CreatedAt) : SessionLine;

internal sealed record StateLine(
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    decimal Cost,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int PromptTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int CompletionTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int CachedTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int LastPromptTokens) : SessionLine;

internal sealed record MessagesLine(DateTimeOffset UpdatedAt, List<ConversationMessage> Messages) : SessionLine;