using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Commands;

/// <summary>
/// <c>kcap harness</c> — inspect and control the new-harness setup nudges. <c>list</c> shows each
/// vendor's detected / kcap-wired / dismissed state; <c>dismiss</c> permanently silences a vendor's
/// nudge; <c>reset</c> undoes a dismissal. All three run their own detection pass and neither read
/// nor claim the shared 6-hour evaluation throttle (the nudge surfaces' concern, not the commands').
/// </summary>
public sealed class HarnessCommand(
        ConfigRoot config, HarnessRegistry harnesses, TimeProvider time, AccountStore accounts, UserHome home) {
    public async Task<int> HandleAsync(string[] args) {
        if (args.Length < 2) { PrintUsage(); return 1; }

        var store = new HarnessOfferStore(config, time);

        // Refused rather than ignored: a caller expecting JSON would get a line of prose back from a
        // subcommand that has already written to the ledger.
        if (args.Contains("--json") && args[1] != "list") {
            Console.Error.WriteLine("--json only applies to `kcap harness list`.");
            return 1;
        }

        return args[1] switch {
            "list"                    => await ListAsync(args, store),
            "dismiss"                 => Dismiss(args, harnesses, store),
            "reset"                   => Reset(args, store),
            "--help" or "-h" or "help" => Help(),
            _                         => Unknown(args[1]),
        };
    }

    async Task<int> ListAsync(string[] args, HarnessOfferStore store) {
        var ledger     = store.Load();
        var codexTrust = await CodexTrustAsync();

        if (args.Contains("--json")) {
            Console.WriteLine(HarnessListRender.Render(harnesses, ledger, codexTrust));
            return 0;
        }

        // A hooks file Codex refuses runs nothing, as kcap status reports it.
        var codexRefused = StatusCommand.CodexRefusedHooks(harnesses);

        Console.WriteLine($"  {"Harness",-14}{"Installed",-11}{"kcap wired",-13}Dismissed");
        foreach (var h in harnesses) {
            var isDismissed = ledger.Entry(h.Id) is { Declined: true };
            var wired       = StatusCommand.HooksRun(h.Id, harnesses.IsWired(h.Id), codexRefused);
            Console.WriteLine(
                $"  {h.Label,-14}{YesNo(harnesses.Detected(h.Id)),-11}{HarnessListRender.WiredCell(h.Id, wired, codexTrust),-13}{YesNo(isDismissed)}");
        }

        if (codexRefused is not null) {
            Console.WriteLine();
            Console.WriteLine($"  {StatusGlyphs.ForConsole(StatusCommand.CodexHooksDetailLine(codexRefused))}");
        } else if (codexTrust == CodexHooksTrust.Untrusted) {
            Console.WriteLine();
            Console.WriteLine($"  {StatusGlyphs.ForConsole(StatusCommand.CodexUntrustedLine())}");
        }

        return 0;
    }

    Task<CodexHooksTrust> CodexTrustAsync() =>
        harnesses.ById(HarnessId.Codex) is CodexHarness { Signals.IsWired: true } codex
     && !CodexHooksInstaller.StartsWithByteOrderMark(codex.Paths.UserHooksJson)
            ? CodexHooksTrustCheck.ReadAsync(accounts.TryLoad(), codex.Paths, new CodexHookTrustProbe(harnesses, home, time), CancellationToken.None)
            : Task.FromResult(CodexHooksTrust.Unknown);

    int Dismiss(string[] args, HarnessRegistry harnesses, HarnessOfferStore store) {
        var rest = args.Skip(2).ToArray();
        List<IHarness> targets;

        if (rest.Contains("--all")) {
            // Exactly the currently detected-and-unwired set — deliberately NOT all nine: a harness
            // installed after this dismiss is a new event and nudges once. The "never ask about any
            // harness" switch is the `disable_harness_nudge` profile setting, not `--all`.
            targets = harnesses
                .Where(h => harnesses.Detected(h.Id) && !harnesses.IsWired(h.Id))
                .ToList();
            if (targets.Count == 0) {
                Console.WriteLine("No detected-but-unconfigured harnesses to dismiss.");
                return 0;
            }
        } else {
            var ids = rest.Where(a => !a.StartsWith('-')).ToArray();
            if (ids.Length == 0) {
                Console.Error.WriteLine("kcap harness dismiss requires a vendor id (e.g. antigravity) or --all.");
                return 1;
            }
            targets = [];
            foreach (var id in ids) {
                if (HarnessId.From(id) is { } known && harnesses.ById(known) is { } h) targets.Add(h);
                else { Console.Error.WriteLine(UnknownVendor(id)); return 1; }
            }
        }

        var now = time.GetUtcNow();
        if (!store.Update(l => l.WithDismissed(targets.Select(t => t.Id), now))) {
            Console.Error.WriteLine("kcap: could not persist the dismissal (failed to write the offer ledger).");
            return 1;
        }
        Console.WriteLine($"Dismissed: {string.Join(", ", targets.Select(t => t.Label))}. Re-enable with `kcap harness reset <vendor>`.");
        return 0;
    }

    static int Reset(string[] args, HarnessOfferStore store) {
        var rest = args.Skip(2).ToArray();
        var ledger = store.Load();

        List<string> ids;
        if (rest.Contains("--all")) {
            ids = ledger.Vendors.Keys.ToList();
        } else {
            ids = rest.Where(a => !a.StartsWith('-')).ToList();
            if (ids.Count == 0) {
                Console.Error.WriteLine("kcap harness reset requires a vendor id (e.g. antigravity) or --all.");
                return 1;
            }
            foreach (var id in ids)
                if (HarnessId.From(id) is null) { Console.Error.WriteLine(UnknownVendor(id)); return 1; }
        }

        // Removing the entry clears both the dismissal and the last-offered stamp, so the vendor is
        // treated as freshly seen and nudges again on the next eligible evaluation.
        if (!store.Update(l => l.Without(ids))) {
            Console.Error.WriteLine("kcap: could not persist the reset (failed to write the offer ledger).");
            return 1;
        }
        Console.WriteLine($"Reset: {string.Join(", ", ids)}. These will be offered again.");
        return 0;
    }

    static int Help() {
        PrintUsage();
        return 0;
    }

    static int Unknown(string sub) {
        Console.Error.WriteLine($"Unknown harness subcommand: {sub}");
        PrintUsage();
        return 1;
    }

    static string YesNo(bool b) => b ? "yes" : "no";

    static string UnknownVendor(string id) =>
        $"Unknown harness: {id}. Known: {HarnessId.KnownIds}.";

    static void PrintUsage() {
        Console.Error.WriteLine("Usage: kcap harness <list|dismiss|reset>");
        Console.Error.WriteLine("  list [--json]            show detected / kcap-wired / dismissed state per harness");
        Console.Error.WriteLine("  dismiss <vendor…>|--all  stop nudging to set kcap up for a harness");
        Console.Error.WriteLine("  reset <vendor…>|--all    offer a previously-dismissed harness again");
    }
}
