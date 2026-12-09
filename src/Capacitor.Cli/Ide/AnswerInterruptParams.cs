namespace Capacitor.Cli.Ide;

/// <param name="Action"><c>allow</c>, <c>allow_always</c>, <c>deny</c>, <c>answer</c> or <c>choose</c>, as the interrupt's kind
/// takes.</param>
/// <param name="Answers">For <c>answer</c> on a <c>question</c>: one per question.</param>
/// <param name="OptionIds">For <c>answer</c> on an <c>acp_question</c>; empty or absent with only <c>FreeText</c>.</param>
/// <param name="OptionId">For <c>choose</c>.</param>
internal sealed record AnswerInterruptParams(
    string? AgentId,
    string? InterruptId,
    string? Action,
    AnswerQuestionParams[]? Answers,
    string[]? OptionIds,
    string? OptionId,
    string? FreeText);

/// <param name="Question">The question's text, as the interrupt gave it.</param>
/// <param name="Selected">Option labels.</param>
/// <param name="Other">Text in place of, or beside, the options.</param>
internal sealed record AnswerQuestionParams(string? Question, string[]? Selected, string? Other);

/// <param name="Outcome"><c>applied</c>, or <c>already_decided</c> when it was answered elsewhere first.</param>
internal sealed record AnswerInterruptResult(string Outcome);

/// <summary>The data of an <c>answer_failed</c> error: nothing was applied, and the interrupt is still pending.</summary>
/// <param name="Reason">The daemon's or the server's reason, or <c>not_signed_in</c> or <c>server_unreachable</c>.</param>
internal sealed record AnswerFailure(string Reason);
