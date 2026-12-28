using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

internal static class AgentInterruptMapping {
    public const string Permission = "permission";
    public const string Question = "question";
    public const string AcpQuestion = "acp_question";
    public const string AcpPermission = "acp_permission";

    public static string KindOf(PendingPermissionRequest request) =>
        request.AcpQuestion is not null ? AcpQuestion
        : request.Questions is not null ? Question
        : request.Options is not null ? AcpPermission
        : Permission;

    public static AgentInterrupt From(PendingPermissionRequest request) {
        var kind = KindOf(request);
        var acp = request.AcpQuestion;
        var options = acp?.Options ?? request.Options;
        var tool = kind is Permission or AcpPermission;

        return new(
            Id: request.RequestId,
            Lane: request.Lane == PermissionLane.Local ? "local" : "server",
            Kind: kind,
            RequestedAt: request.RequestedAt.ToUniversalTime(),
            ToolName: tool ? request.ToolName : null,
            ToolInput: tool ? Parse(request.ToolInputJson) : null,
            ToolInputOmitted: kind == Permission && request.ToolInputOmitted ? true : null,
            CanAllowOnce: kind == Permission ? request.CanAllowOnce : null,
            CanAllowAlways: kind == Permission ? request.CanAllowAlways : null,
            Questions: request.Questions is { } parsed
                ? [.. parsed.Questions.Select(q => new AgentQuestion(q.Question, q.Header, q.MultiSelect,
                    [.. q.Options.Select(o => new AgentQuestionOption(o.Label, o.Description))]))]
                : null,
            Prompt: acp?.Prompt,
            Options: options is null ? null : [.. options.Select(o => new AgentInterruptOption(o.OptionId, o.Label, o.Description, o.Kind))],
            MultiSelect: acp?.IsMultiSelect,
            MinSelections: acp?.MinSelections,
            MaxSelections: acp?.MaxSelections);
    }

    static JsonNode? Parse(string? json) {
        if (string.IsNullOrEmpty(json)) return null;

        try {
            return JsonNode.Parse(json);
        } catch (JsonException) {
            return null;
        }
    }
}
