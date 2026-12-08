using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup.Intelligence;

namespace Capacitor.Cli.Commands;

/// <summary>
/// <c>kcap setup --local</c>'s background intelligence question. A flag answers it; otherwise a person is asked until
/// the server takes an answer or they choose not now, and a run that can do neither posts nothing. Not now stores
/// nothing either, so a re-run never clears what an earlier one chose. A refused or unreachable answer never fails
/// setup: it says how to answer later. An applied answer is recorded for <paramref name="installationId"/>, since
/// whether this CLI may call a model for the installation's sessions depends on it.
/// </summary>
/// <param name="questions">Null when nobody can be asked.</param>
/// <param name="say">One line for the person, unformatted.</param>
sealed class LocalIntelligenceStep(
        Func<IntelligenceSetupRequest, Task<IntelligenceSetupOutcome>> apply,
        Func<Task<string[]>> harnesses,
        Func<string, string?> variable,
        IIntelligenceQuestions? questions,
        Action<string> say,
        ConfigRoot config,
        string installationId) {
    public const string ProviderChoice = "provider";

    /// <summary>The command that sets it up, with every answer that turns it on.</summary>
    public static string Later { get; } =
        $"To set it up later, run kcap local intelligence with one of: {string.Join(", ", IntelligenceAnswer.Tokens.Where(t => t != IntelligenceAnswer.NoneToken))}.";

    /// <param name="existing">The installation was there before this run, so the server may already hold an answer.</param>
    /// <returns>The answer as the server applied it, or null when none was.</returns>
    public async Task<IntelligenceSetupResponse?> RunAsync(LocalSetupArgs args, bool existing = false) {
        if (args.Intelligence is { } given) {
            if (given == IntelligenceAnswer.None) return NotNow();

            var (key, error) = given.Vendor is { } vendor
                ? IntelligenceKey.Resolve(vendor, variable, questions is null ? null : () => questions.Key(vendor), onPremises: args.IntelligenceBaseUrl is not null)
                : (null, null);

            if (error is not null) return Unset(error);

            return await ApplyAsync(given.Request(args.IntelligenceModel, key, args.ImportOutcomes, args.IntelligenceBaseUrl)) switch {
                IntelligenceSetupOutcome.Applied { Response: var applied } => Applied(applied, args.IntelligenceBaseUrl),
                IntelligenceSetupOutcome.Refused { Error: var code }       => Unset(IntelligenceRefusals.Describe(code)),
                IntelligenceSetupOutcome.Failed { Problem: var problem }   => Unset($"Could not reach the local server: {problem}"),
                _                                                          => null,
            };
        }

        // Nothing is posted either way, so a reuse keeps whatever the server already runs.
        if (questions is null)
            return Unset(existing
                ? "Background intelligence: left as it was."
                : "Background intelligence: off, so nothing runs and nothing leaves this machine for it.");

        var offered = await harnesses();

        while (true) {
            var choice = questions.Choose(offered);

            if (choice == IntelligenceAnswer.NoneToken) return NotNow();

            IntelligenceAnswer answer;
            string? model = null, key = null, baseUrl = null;

            if (choice == ProviderChoice) {
                var vendor = questions.Vendor();
                model   = questions.Model(vendor);
                baseUrl = vendor.OnPremises ? questions.BaseUrl(vendor) : null;
                (key, var error) = IntelligenceKey.Resolve(vendor, variable, () => questions.Key(vendor), onPremises: baseUrl is not null);

                if (error is not null) {
                    say(error);

                    continue;
                }

                answer = IntelligenceAnswer.Provider(vendor);
            } else {
                answer = IntelligenceAnswer.LocalAgent(choice);
            }

            var outcomes = args.ImportOutcomes ?? questions.ImportOutcomes();

            switch (await ApplyAsync(answer.Request(model, key, outcomes, baseUrl))) {
                case IntelligenceSetupOutcome.Applied { Response: var applied }:
                    return Applied(applied, baseUrl);
                case IntelligenceSetupOutcome.Refused { Error: var code }:
                    say(IntelligenceRefusals.Describe(code));

                    continue;
                case IntelligenceSetupOutcome.Failed { Problem: var problem }:
                    return Unset($"Could not reach the local server: {problem}");
            }
        }
    }

    Task<IntelligenceSetupOutcome> ApplyAsync(IntelligenceSetupRequest request) => apply(request);

    IntelligenceSetupResponse Applied(IntelligenceSetupResponse applied, string? baseUrl) {
        foreach (var line in LocalIntelligenceCommand.Summary(applied, baseUrl)) say(line);

        if (!LocalIntelligenceCommand.Record(config, installationId, applied)) say(LocalIntelligenceCommand.RecordNotSavedLine);

        return applied;
    }

    IntelligenceSetupResponse? NotNow() {
        say($"Background intelligence: not set up. {Later}");

        return null;
    }

    IntelligenceSetupResponse? Unset(string why) {
        say($"{why} {Later}");

        return null;
    }
}
