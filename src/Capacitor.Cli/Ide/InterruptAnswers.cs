using Capacitor.Cli.Core;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

/// <summary>Turns an <c>interrupts/answer</c> into the call its interrupt's kind takes. An action the kind does not take, or
/// an answer the request cannot carry, is refused before anything is sent.</summary>
internal static class InterruptAnswers {
    public static async Task<PermissionResolveOutcome> SendAsync(
            IPermissionService permissions, PendingPermissionRequest target, AnswerInterruptParams request, CancellationToken ct) {
        var kind = AgentInterruptMapping.KindOf(target);
        try {
            return await ((request.Action, kind) switch {
                ("allow", AgentInterruptMapping.Permission) when target.CanAllowOnce =>
                    permissions.ResolveAsync(target, PermissionAnswer.Allow, ct),
                ("allow_always", AgentInterruptMapping.Permission) when target.CanAllowAlways =>
                    permissions.ResolveAsync(target, PermissionAnswer.AllowAlways, ct),
                ("deny", AgentInterruptMapping.Permission or AgentInterruptMapping.Question) =>
                    permissions.ResolveAsync(target, PermissionAnswer.Deny, ct),
                ("answer", AgentInterruptMapping.Question) =>
                    permissions.AnswerAsync(target, Answers(request), ct),
                ("answer", AgentInterruptMapping.AcpQuestion) =>
                    permissions.AnswerAcpAsync(target, new AcpAnswer(request.OptionIds ?? [], request.FreeText), ct),
                ("choose", AgentInterruptMapping.AcpPermission) when request.OptionId is not null =>
                    permissions.PickOptionAsync(target, request.OptionId, ct),
                _ => throw IdeHost.InvalidParams($"a {kind} interrupt does not take {request.Action}"),
            });
        } catch (ArgumentException ex) {
            throw IdeHost.InvalidParams(ex.Message);
        }
    }

    static ElicitationAnswer[] Answers(AnswerInterruptParams request) {
        if (request.Answers is not { Length: > 0 } answers || answers.Any(answer => answer is null || string.IsNullOrEmpty(answer.Question)))
            throw IdeHost.InvalidParams("answers must name each question");

        return [.. answers.Select(answer => new ElicitationAnswer(answer.Question!, answer.Selected ?? [], answer.Other))];
    }
}
