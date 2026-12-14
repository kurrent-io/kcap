using System.Text.Json.Serialization;

namespace Capacitor.Cli.Ide;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(UtcTimestampConverter)])]
[JsonSerializable(typeof(InitializeParams))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(UnsupportedProtocolData))]
[JsonSerializable(typeof(ConnectionChanged))]
[JsonSerializable(typeof(SubscribeParams))]
[JsonSerializable(typeof(UnsubscribeParams))]
[JsonSerializable(typeof(SetScopeParams))]
[JsonSerializable(typeof(ScopeChanged))]
[JsonSerializable(typeof(SessionsSnapshot))]
[JsonSerializable(typeof(SessionsChanged))]
[JsonSerializable(typeof(AgentEntry))]
[JsonSerializable(typeof(AgentsSnapshot))]
[JsonSerializable(typeof(AgentsChanged))]
[JsonSerializable(typeof(AnswerInterruptParams))]
[JsonSerializable(typeof(AnswerInterruptResult))]
[JsonSerializable(typeof(AnswerFailure))]
[JsonSerializable(typeof(PrepareStartResult))]
[JsonSerializable(typeof(StartAgentParams))]
[JsonSerializable(typeof(PrepareResumeParams))]
[JsonSerializable(typeof(PrepareResumeResult))]
[JsonSerializable(typeof(PrepareNextWorkParams))]
[JsonSerializable(typeof(PrepareNextWorkResult))]
[JsonSerializable(typeof(NextWorkListResult))]
[JsonSerializable(typeof(PrepareHandoffParams))]
[JsonSerializable(typeof(PrepareHandoffResult))]
[JsonSerializable(typeof(StartAgentResult))]
[JsonSerializable(typeof(StartRefusal))]
[JsonSerializable(typeof(ContextSubscribeParams))]
[JsonSerializable(typeof(ContextRefParams))]
[JsonSerializable(typeof(ContextSnapshot))]
[JsonSerializable(typeof(ContextChanged))]
internal partial class IdeJsonContext : JsonSerializerContext;
