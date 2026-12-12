using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Setup.Intelligence;
using Capacitor.Cli.LocalEdition;
using Spectre.Console;

namespace Capacitor.Cli.Commands;

/// <summary><c>kcap local intelligence</c>: tells the local server who runs its background model calls — titles,
/// outcomes, evals — whether imported sessions get outcomes and how many older sessions a day the work takes, or with
/// <c>status</c> reads all three back. The local server authenticates nobody, so it goes over the loopback lane with
/// no credential.</summary>
sealed class LocalIntelligenceCommand(ICapacitorHttpClient http, LocalRoot root, ConfigRoot config, ILocalInstallerFactory installers) {
    public const int Applied = 0;

    /// <summary>The server could not be asked, or may not have taken the answer.</summary>
    public const int Failed = 1;

    /// <summary>Nothing was stored: the arguments or the server refused the answer.</summary>
    public const int Refused = 2;

    /// <summary>The answer was stored, but search by meaning still embeds through Cohere, which it left.</summary>
    public const int SearchNotReset = 3;

    internal Func<LocalInstallation?> Installation { get; init; } = () => LocalEndpoints.Read(root).Active;

    internal Func<string, string?> Variable { get; init; } = Environment.GetEnvironmentVariable;

    internal Func<IProgress<LocalInstallEvent>, CancellationToken, Task<CohereSearchResetOutcome>> ResetSearch { get; init; } =
        (progress, ct) => new CohereSearchReset(installers, root).RunAsync(progress, ct);

    public async Task<int> HandleAsync(string[] args) {
        var json = args.Contains(LocalIntelligenceArgs.JsonFlag);
        var (parsed, error) = LocalIntelligenceArgs.Parse(args[2..]);

        if (parsed is null) return Report(json, Refused, error!);

        if (Installation() is not { } installation)
            return Report(json, Failed, "There is no local installation to configure. Run kcap setup --local first.");

        if (parsed.Status)
            return Settled(json, await IntelligenceSettingsClient.ReadAsync(http.Loopback(), installation.ServerUrl, CancellationToken.None));

        // The record follows the mode, which preferences alone never change.
        if (parsed.Answer is not { } answer)
            return Settled(json, await IntelligenceSettingsClient.UpdateAsync(http.Loopback(), installation.ServerUrl,
                new(parsed.ImportOutcomes, parsed.DailyLimit), CancellationToken.None));

        string? key = null;

        if (answer.Vendor is { } vendor) {
            var prompt = !json && AnsiConsole.Profile.Capabilities.Interactive ? () => AskKey(vendor) : (Func<string?>?)null;
            (key, var keyError) = IntelligenceKey.Resolve(vendor, Variable, prompt, onPremises: parsed.BaseUrl is not null);

            if (keyError is not null) return Report(json, Refused, keyError);
        }

        var outcome = await IntelligenceSetupClient.ApplyAsync(
            http.Loopback(), installation.ServerUrl, answer.Request(parsed.Model, key, parsed.ImportOutcomes, parsed.BaseUrl), CancellationToken.None);

        if (outcome is IntelligenceSetupOutcome.Applied { Response: var applied } && !Record(config, installation.Id, applied))
            Console.Error.WriteLine($"  ! {RecordNotSavedLine}");

        return outcome switch {
            IntelligenceSetupOutcome.Applied { Response: var r } => await PrintAsync(json, r, parsed.BaseUrl, installation.Version),
            IntelligenceSetupOutcome.Refused { Error: var code } => Report(json, Refused, json ? code : IntelligenceRefusals.Describe(code)),
            IntelligenceSetupOutcome.Failed { Problem: var problem } => Report(json, Failed, $"Could not reach the local server: {problem}"),
            _ => Failed,
        };
    }

    internal const string SearchBuiltinLine = "Search by meaning used Cohere, so it now uses the built-in model.";

    internal const string SearchKeywordLine =
        "Search by meaning used Cohere, and this version of kcap local offers no built-in model, so search now works by keyword.";

    internal const string RecordNotSavedLine =
        "Could not save this answer, so kcap makes no model calls of its own for this installation's sessions. Run kcap local intelligence again.";

    /// <summary>False only when a mode that runs a model went unsaved: an unsaved none reads the same as a saved one.</summary>
    internal static bool Record(ConfigRoot config, string installationId, IntelligenceSetupResponse applied) {
        var record = new LocalIntelligenceRecord(installationId, applied.Mode);

        return record.Save(config) || !record.RunsModels;
    }

    internal static string AskKey(IntelligenceVendor vendor) =>
        AnsiConsole.Prompt(new TextPrompt<string>($"{Markup.Escape(vendor.Label)} API key:").Secret().AllowEmpty());

    async Task<int> PrintAsync(bool json, IntelligenceSetupResponse r, string? baseUrl, string version) {
        var resetting = CohereSearchReset.IsNeeded(LocalEmbeddingFile.Read(root), r);

        // The reset replaces the server's unit, so an interrupt waits for it, and for its result line, as setup's does.
        using var deferral = resetting ? InteractiveLifetime.Defer() : null;

        if (json) {
            var reset = resetting ? await ResetSearch(new SyncProgress<LocalInstallEvent>(_ => { }), deferral!.Token) : null;

            Write(IntelligenceCliLine.From(r) with {
                Search      = reset switch { CohereSearchResetOutcome.Builtin => "builtin", CohereSearchResetOutcome.Keyword => "keyword", _ => null },
                SearchError = (reset as CohereSearchResetOutcome.Failed)?.Message,
                SearchErrorKind = (reset as CohereSearchResetOutcome.Failed)?.Kind.Wire(),
            });

            return reset is CohereSearchResetOutcome.Failed ? SearchNotReset : Applied;
        }

        foreach (var line in Summary(r, baseUrl)) Console.Out.WriteLine($"  {line}");

        if (!resetting) return Applied;

        var outcome = await ResetSearch(new SyncProgress<LocalInstallEvent>(e => {
            if (LocalSetupTerminal.Line(e, version) is { } line) Console.Out.WriteLine($"  {line}");
        }), deferral!.Token);

        switch (outcome) {
            case CohereSearchResetOutcome.Builtin: Console.Out.WriteLine($"  {SearchBuiltinLine}"); break;
            case CohereSearchResetOutcome.Keyword: Console.Out.WriteLine($"  {SearchKeywordLine}"); break;
            case CohereSearchResetOutcome.Failed { Kind: SearchResetFailure.Unfinished, Message: var message }:
                Console.Error.WriteLine($"  ! The search setting changed, but setup did not finish: {message} Run kcap setup --local again.");
                return SearchNotReset;
            case CohereSearchResetOutcome.Failed { Message: var message }:
                Console.Error.WriteLine($"  ! Search by meaning still uses Cohere, so search works by keyword only: {message} "
                                      + "Run kcap setup --local --builtin-embeddings to search by meaning again.");
                return SearchNotReset;
        }

        return Applied;
    }

    /// <summary>What the server now does, in the words setup uses too.</summary>
    /// <param name="baseUrl">The on-premises endpoint the answer named, or null for the provider's hosted API.</param>
    internal static IEnumerable<string> Summary(IntelligenceSetupResponse r, string? baseUrl = null) {
        yield return r.Mode switch {
            IntelligenceModes.LocalAgent => $"Background intelligence: your local agent, {r.Harness}.",
            IntelligenceModes.Provider when baseUrl is not null => $"Background intelligence: {r.Vendor}, at {baseUrl}.",
            IntelligenceModes.Provider   => $"Background intelligence: {r.Vendor}, with your API key.",
            _                            => $"Background intelligence: not set up. {LocalIntelligenceStep.Later}",
        };

        if (r.Mode == IntelligenceModes.None) yield break;

        yield return r.Resolving.Count == 0 ? "Nothing resolves a model yet." : $"Runs: {string.Join(", ", r.Resolving)}.";
        yield return r.ImportOutcomes ? "Imported sessions get an outcome." : "Imported sessions get no outcome.";
    }

    static int Settled(bool json, IntelligenceSettingsOutcome outcome) {
        switch (outcome) {
            case IntelligenceSettingsOutcome.Read { Settings: var settings }:
                if (json) Write(IntelligenceCliLine.From(settings));
                else foreach (var line in Summary(settings)) Console.Out.WriteLine($"  {line}");

                return Applied;
            case IntelligenceSettingsOutcome.Refused { Error: var code }:
                return Report(json, Refused, json ? code : IntelligenceRefusals.Describe(code));
            case IntelligenceSettingsOutcome.Failed { Problem: var problem }:
                return Report(json, Failed, $"Could not reach the local server: {problem}");
            default:
                return Failed;
        }
    }

    const string PinnedNote = " The server's service environment sets this.";

    internal static IEnumerable<string> Summary(IntelligenceSettings s) {
        yield return s.Mode switch {
            IntelligenceModes.LocalAgent => $"Background intelligence: your local agent, {s.Harness}.",
            IntelligenceModes.Provider   => $"Background intelligence: {s.Vendor}{(s.Model is null ? "" : $" ({s.Model})")}, "
                                          + (s.BaseUrl is null ? "with your API key." : $"at {s.BaseUrl}."),
            IntelligenceModes.Custom     => "Background intelligence: set up in the server's web settings.",
            _                            => "Background intelligence: not set up.",
        };
        yield return s.Resolving.Count == 0 ? "Nothing resolves a model yet." : $"Runs: {string.Join(", ", s.Resolving)}.";
        yield return (s.ImportOutcomes ? "Imported sessions get an outcome." : "Imported sessions get no outcome.")
                   + (s.ImportOutcomesPinned ? PinnedNote : "");
        yield return $"Daily limit: {s.BacklogSessionTouchesPerDay} older sessions a day." + (s.BacklogLimitPinned ? PinnedNote : "");
    }

    static int Report(bool json, int exit, string message) {
        if (json) Write(new IntelligenceCliLine(false, Error: message));
        else Console.Error.WriteLine($"  Error: {message}");

        return exit;
    }

    static void Write(IntelligenceCliLine line) {
        Console.Out.WriteLine(JsonSerializer.Serialize(line, IntelligenceCliJsonContext.Default.IntelligenceCliLine));
        Console.Out.Flush();
    }
}
