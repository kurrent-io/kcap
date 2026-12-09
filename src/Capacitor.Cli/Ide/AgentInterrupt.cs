using System.Text.Json.Nodes;

namespace Capacitor.Cli.Ide;

/// <summary>A permission request or question an agent is waiting on.</summary>
/// <param name="Id">What <c>interrupts/answer</c> names it by, with the agent's id.</param>
/// <param name="Lane"><c>local</c> when this machine's daemon asked, <c>server</c> otherwise. An answer goes back the way the
/// request came.</param>
/// <param name="Kind">Which answers it takes: <c>permission</c> (allow, allow_always, deny), <c>question</c> (answer, deny),
/// <c>acp_question</c> (answer) or <c>acp_permission</c> (choose).</param>
/// <param name="ToolInput">Absent when the daemon left it out for size; <c>ToolInputOmitted</c> says so.</param>
/// <param name="CanAllowOnce">On a <c>permission</c>: whether <c>allow</c> is offered.</param>
/// <param name="CanAllowAlways">On a <c>permission</c>: whether <c>allow_always</c> is offered.</param>
/// <param name="Questions">On a <c>question</c>: each answer names one of these by its text.</param>
/// <param name="Prompt">On an <c>acp_question</c>.</param>
/// <param name="Options">On an <c>acp_question</c> or <c>acp_permission</c>: chosen by <c>option_id</c>. An
/// <c>acp_question</c> without options takes free text.</param>
/// <param name="MultiSelect">On an <c>acp_question</c>: whether several options may be chosen, between
/// <c>MinSelections</c> and <c>MaxSelections</c> of them.</param>
internal sealed record AgentInterrupt(
    string Id,
    string Lane,
    string Kind,
    DateTimeOffset RequestedAt,
    string? ToolName,
    JsonNode? ToolInput,
    bool? ToolInputOmitted,
    bool? CanAllowOnce,
    bool? CanAllowAlways,
    AgentQuestion[]? Questions,
    string? Prompt,
    AgentInterruptOption[]? Options,
    bool? MultiSelect,
    int? MinSelections,
    int? MaxSelections);

internal sealed record AgentQuestion(string Question, string? Header, bool MultiSelect, AgentQuestionOption[] Options);

internal sealed record AgentQuestionOption(string Label, string? Description);

internal sealed record AgentInterruptOption(string OptionId, string Label, string? Description, string? Kind);
