using System.ComponentModel;
using System.Reactive;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Setup;
using Capacitor.Telemetry.Catalog;
using Capacitor.App.ViewModels.Onboarding;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public sealed class HarnessesSettingsViewModel : ReactiveObject, IDisposable {
    readonly SettingsProfileStore _store;
    readonly IKcapCli _cli;
    readonly Func<HarnessId, bool>? _isWired;
    readonly Func<HarnessId, bool, bool>? _isUntrusted;
    readonly Func<CancellationToken, Task<IReadOnlyDictionary<HarnessId, DetectedAgent>>> _detect;
    readonly Func<CancellationToken, Task<string?>>? _ensureTerminalCommand;
    readonly IAppStateStore? _toolsMemory;
    readonly Action<HistoryImportRun>? _showImport;
    readonly Action<Action> _post;
    readonly Func<bool>? _grokBotFound;
    readonly Func<bool>? _grokMcpEnabled;
    readonly DesktopUsage _usage;
    readonly CancellationTokenSource _lifetime;

    public HarnessesSettingsViewModel(SettingsProfileStore store, IKcapCli cli,
            Func<CancellationToken, Task<IReadOnlyDictionary<HarnessId, DetectedAgent>>> detect,
            CancellationToken appLifetime = default, Func<HarnessId, bool>? isWired = null,
            Func<CancellationToken, Task<string?>>? ensureTerminalCommand = null, IAppStateStore? toolsMemory = null,
            Func<HarnessId, bool, bool>? isUntrusted = null, Action<HistoryImportRun>? showImport = null,
            Func<bool>? grokBotFound = null,
            Action<Action>? post = null, Func<bool>? grokMcpEnabled = null, DesktopUsage? usage = null) {
        _store = store;
        _usage = usage ?? DesktopUsage.Off;
        _cli = cli;
        _isWired = isWired;
        _isUntrusted = isUntrusted;
        _detect = detect;
        _ensureTerminalCommand = ensureTerminalCommand;
        _toolsMemory = toolsMemory;
        _showImport = showImport;
        _post = post ?? (action => action());
        _grokBotFound = grokBotFound;
        _grokMcpEnabled = grokMcpEnabled;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(appLifetime);
        var idle = this.WhenAnyValue(x => x.Busy, x => x.Scanning, (busy, scanning) => !busy && !scanning);
        RescanCommand = ReactiveCommand.CreateFromTask(RescanAsync, idle);
        ConnectCommand = ReactiveCommand.CreateFromTask<HarnessSettingsRow>(ConnectAsync, idle);
        ToggleConnectionCommand = ReactiveCommand.CreateFromTask<HarnessSettingsRow>(ToggleConnectionAsync, idle);
        ToggleToolsCommand = ReactiveCommand.CreateFromTask<HarnessSettingsRow>(ToggleToolsAsync, idle);
        ImportEarlierCommand = ReactiveCommand.Create<HarnessSettingsRow>(ImportEarlier);
        DeclineImportCommand = ReactiveCommand.Create<HarnessSettingsRow>(row => row.OfferImport(null));
        ToggleGrokBotCommand = ReactiveCommand.CreateFromTask(ToggleGrokBotAsync, idle);
    }

    /// The Grok Bot desktop app was found on this computer. It is no coding tool and installs nothing, so it
    /// has a switch of its own: the attached profile's setting, which the daemon acts on.
    public bool GrokBotShown { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool GrokBotRecording { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool GrokBotManaged { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? GrokBotMessage { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public ReactiveCommand<Unit, Unit> ToggleGrokBotCommand { get; }

    public IReadOnlyList<HarnessSettingsRow> Rows {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(RescanPrompt));
        }
    } = [];
    /// Connecting or disconnecting a tool: the harness operation closing Settings must wait for.
    public bool Busy { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Looking for installed tools: read-only, so closing may abandon it.
    public bool Scanning { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? Message { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public string RescanPrompt => Rows.Count == 0
        ? "No coding tools found. Install one, then rescan."
        : "Missing a tool you use? Install it, then rescan.";
    public ReactiveCommand<Unit, Unit> RescanCommand { get; }
    public ReactiveCommand<HarnessSettingsRow, Unit> ConnectCommand { get; }
    public ReactiveCommand<HarnessSettingsRow, Unit> ToggleConnectionCommand { get; }
    public ReactiveCommand<HarnessSettingsRow, Unit> ToggleToolsCommand { get; }
    public ReactiveCommand<HarnessSettingsRow, Unit> ImportEarlierCommand { get; }
    public ReactiveCommand<HarnessSettingsRow, Unit> DeclineImportCommand { get; }

    /// The look for chats written before the last turn-on, which runs after the change has settled.
    internal Task ImportOfferLookup { get; private set; } = Task.CompletedTask;

    public async Task RescanAsync() {
        if (Busy || Scanning) return;
        Scanning = true;
        Message = "Looking for coding tools…";
        try {
            var state = _toolsMemory is null ? null : await _toolsMemory.LoadAsync();
            var remembered = state?.HarnessToolsByVendor;
            Rows = await Task.Run(async () => {
                var detected = await _detect(_lifetime.Token).ConfigureAwait(false);
                return HarnessRegistry.Entries
                    .Select(entry => (entry.Label, Found: entry.Members.Where(id => detected.TryGetValue(id, out var d) && d.Detected).ToList()))
                    .Where(e => e.Found.Count > 0)
                    .Select(e => {
                        var members = e.Found.Select(id => {
                            var wired = _isWired?.Invoke(id);
                            var tools = remembered?.TryGetValue(id.VendorId, out var t) == true ? t
                                : id == HarnessId.Grok && _grokMcpEnabled is { } enabled ? enabled()
                                : wired == true;
                            return (Id: id, Detected: detected[id], Wired: wired, Tools: tools);
                        }).ToList();
                        return new HarnessSettingsRow(e.Label, members,
                            setupUnverified: e.Found.Any(id => state?.UnverifiedHarnessSetups?.Contains(id.VendorId) == true),
                            untrusted: members.Any(m => Untrusted(m.Id, m.Wired)));
                    }).ToArray();
            }, _lifetime.Token);
            var (grokBotFound, grokBotRecording, grokBotManaged) = await Task.Run(ReadGrokBot, _lifetime.Token);
            // An unreadable setting leaves the switch as it was, shown or not and on or off: off would
            // read as a confirmed opt-out while the daemon, which keeps its last answer too, may still
            // be recording.
            GrokBotShown = grokBotFound || (grokBotRecording ?? GrokBotShown);
            if (grokBotRecording is { } recording) GrokBotRecording = recording;
            if (grokBotRecording is not null) GrokBotManaged = grokBotManaged;
            GrokBotMessage = GrokBotShown && grokBotRecording is null ? GrokBotUnread
                : GrokBotManaged ? PrivacySettingsViewModel.ManagedByOrganization : null;
            Message = null;
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not look for coding tools: {ex.Message}");
            Message = "Could not look for coding tools. Try scanning again.";
        } finally { Scanning = false; }
    }

    /// <summary>Whether the app is on this computer, and what the profile says: null when it cannot be read.
    /// A gateway records with no app on the computer, and the switch is where that is turned off, so a
    /// profile that is recording shows it either way.</summary>
    (bool Found, bool? Recording, bool Managed) ReadGrokBot() {
        if (_grokBotFound is null) return (false, false, false);

        var found = _grokBotFound();
        try {
            var profile = _store.LoadProfile();
            return (found, profile.GrokBot?.Record == true, profile.ManagedKeys.Contains("grok_bot.record"));
        } catch (InvalidOperationException) {
            return (found, null, false);
        }
    }

    internal const string GrokBotUnread = "Could not read this profile's setting, so the switch may not show what the daemon is doing. Rescan to try again.";

    // The switch is the daemon's setting only: a watcher started in a terminal never reads it.
    internal const string GrokBotOn  = "On. The daemon starts recording within half a minute.";
    internal const string GrokBotOff = "Off. The daemon stops recording within half a minute. A `kcap grok-bot watch` started in a terminal keeps recording until it is stopped.";

    internal async Task ToggleGrokBotAsync() {
        if (Busy || Scanning || !GrokBotShown) return;
        var record = !GrokBotRecording;
        Busy = true;
        try {
            // Asked again at the click, so a setting managed since the last scan is not written over.
            if (GrokBotManaged || await Task.Run(() => _store.Manages("grok_bot.record"), _lifetime.Token)) {
                if (!GrokBotManaged && (await Task.Run(ReadGrokBot, _lifetime.Token)).Recording is { } recording)
                    GrokBotRecording = recording;
                GrokBotManaged = true;
                GrokBotMessage = PrivacySettingsViewModel.ManagedByOrganization;
                return;
            }
            await _store.SaveGrokBotRecordAsync(record, _lifetime.Token);
            GrokBotRecording = record;
            _usage.SettingChanged(SettingId.GrokBot, record);
            GrokBotMessage = record ? GrokBotOn : GrokBotOff;
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not change Grok Bot recording: {ex.Message}");
            GrokBotMessage = SettingsProfileStore.SaveFailureText(ex, "Could not change Grok Bot recording. Try again.");
        } finally {
            // The click has already flipped the checkbox, and its one-way binding follows a notification only.
            this.RaisePropertyChanged(nameof(GrokBotRecording));
            Busy = false;
        }
    }

    internal const string PartlyInstalled = "Setup completed, but some parts were not installed. Check the details, then try again.";
    internal const string PartlyRemoved = "Disconnected, but some parts were left in place. Check the details.";
    internal const string PartlyKept = "Setup completed, but some parts were left in place. Check the details.";
    internal const string PartlyKeptAndInstalled =
        "Setup completed, but some parts were left in place and some were not installed. Check the details, then try again.";

    static string WarningsMessage(bool off, bool removalWarned, bool installWarned) =>
        off ? PartlyRemoved
        : removalWarned && installWarned ? PartlyKeptAndInstalled
        : removalWarned ? PartlyKept
        : PartlyInstalled;

    internal Task ToggleConnectionAsync(HarnessSettingsRow row) => ConfigureAsync(row, record: !row.IsConfigured);

    /// Each member keeps its own recording, and a member that takes no tools is left alone.
    internal Task ToggleToolsAsync(HarnessSettingsRow row) =>
        ConfigureAsync(row, record: row.IsConfigured, toolsChoice: !row.Tools);

    internal Task ConnectAsync(HarnessSettingsRow row) => ConfigureAsync(row, record: true, repair: true);

    async Task ConfigureAsync(HarnessSettingsRow row, bool record, bool repair = false, bool? toolsChoice = null) {
        if (Busy || Scanning || !Rows.Contains(row)) return;
        var toolsOnly = toolsChoice.HasValue;
        IReadOnlyList<HarnessId> members = toolsOnly ? [.. row.Members.Where(HarnessSettingsRow.OffersToolsFor)] : row.Members;
        var wanted = members.ToDictionary(m => m, m => toolsOnly ? row.WiredOf(m) == true : record);
        var wantedTools = members.Where(HarnessSettingsRow.OffersToolsFor).ToDictionary(m => m, m => toolsChoice ?? row.ToolsOf(m));
        var restoreTools = repair && row.SetupUnverified;
        bool RecordingOnly(HarnessId member) => !toolsOnly && member is (HarnessId.Cursor or HarnessId.Grok)
            && !(restoreTools && row.ToolsOf(member));
        var off = !members.Any(RecordingOnly) && !wantedTools.Values.Any(value => value)
            && !row.Members.Any(m => wanted.TryGetValue(m, out var keeps) ? keeps : row.WiredOf(m) == true);
        Busy = true;
        row.Report(off ? "Disconnecting…" : "Updating…");
        var failed = off ? $"Could not disconnect {row.Label}"
            : record && !row.IsConfigured ? $"Could not connect {row.Label}"
            : $"Could not update {row.Label}";
        var mutationStarted = false;
        var turnedOn = record && !row.IsConfigured;
        var lookup = row.StartImportLookup();
        row.OfferImport(null);
        try {
            await Task.Run(_store.LoadProfile, _lifetime.Token);
            // Hooks call the bare kcap command, so recording first puts kcap on the terminal PATH, as setup does.
            if (record && _ensureTerminalCommand is { } ensure && await ensure(_lifetime.Token) is { } problem) {
                row.Report(problem, failed);
                return;
            }
            mutationStarted = true;
            await RememberSetupAsync(row, unverified: true);
            var result = new ProcessResult(0, "", "", false);
            // Removal warnings mean something stayed; install warnings mean something did not land.
            var removed = "";
            var installed = "";
            foreach (var member in members) {
                var memberRecord = wanted[member];
                var memberTools = wantedTools.GetValueOrDefault(member, memberRecord);
                var (memberResult, memberRemoved, memberInstalled) =
                    await ConfigureMemberAsync(row, member, memberRecord, memberTools, repair, RecordingOnly(member));
                removed = Joined(removed, memberRemoved);
                installed = Joined(installed, memberInstalled);
                result = memberResult with { Stderr = Joined(result.Stderr, memberResult.Stderr) };
                if (result is not { ExitCode: 0, TimedOut: false }) break;
            }
            var untrusted = false;
            foreach (var member in row.Members) {
                bool? memberWired = _isWired is null ? null : await Task.Run(() => _isWired(member), _lifetime.Token);
                untrusted |= await Task.Run(() => Untrusted(member, memberWired, askTool: true), _lifetime.Token);
                row.SetWired(member, memberWired);
            }
            row.SetUntrusted(untrusted);
            var wired = row.Wired;
            if (result.TimedOut)
                row.Report("The change timed out. Rescan to check the connection before trying again.", failed);
            else if (result.ExitCode != 0)
                row.Report(string.IsNullOrWhiteSpace(result.Stderr)
                    ? $"kcap's command line stopped with an error (code {result.ExitCode}). Try again."
                    : $"kcap could not change some of {row.Label}'s files. The details name each one. Fix them, then try again.",
                    failed, result.Stderr);
            else if (wired is null)
                row.Report("The command finished, but the connection could not be verified. Rescan to check it.", "Could not verify the change");
            else if (members.Any(m => row.WiredOf(m) != wanted[m]))
                row.Report(record ? "Recording is not configured yet. Try connecting again." : "Some recording setup remains. Try disconnecting again.", failed);
            else {
                row.Report(off
                    ? $"Disconnected. Restart {row.Label} to unload kcap. Existing sessions are kept."
                    : !record && members.Any(RecordingOnly) ? $"Session recording turned off. Restart {row.Label} to load the change."
                    : Completed(row, record, wantedTools.Values.All(value => value)));
                if (!toolsOnly && _grokMcpEnabled is not null) wantedTools.Remove(HarnessId.Grok);
                await RememberSetupAsync(row, unverified: false, tools: wantedTools);
                if (turnedOn && _showImport is not null) ImportOfferLookup = OfferImportAsync(row, lookup);
            }
            // The command line keeps restart reminders on stdout, so anything on stderr is a part that did not land.
            if (result is { ExitCode: 0, TimedOut: false } && !string.IsNullOrWhiteSpace(result.Stderr))
                row.Report(row.ErrorTitle is null ? WarningsMessage(off, removed.Length > 0, installed.Length > 0) : row.Message,
                    row.ErrorTitle ?? "Finished with warnings", result.Stderr, warning: row.ErrorTitle is null);
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
            if (mutationStarted) row.SetWired(null);
        } catch (Exception ex) {
            if (mutationStarted) {
                foreach (var member in row.Members) {
                    try { row.SetWired(member, _isWired is null ? null : await Task.Run(() => _isWired(member))); }
                    catch { row.SetWired(member, null); }
                }
            }
            Console.Error.WriteLine($"kcap: could not change harness setup: {ex.Message}");
            row.Report(ex switch {
                Win32Exception => "kcap could not start its command line tool. Reinstall kcap, then try again.",
                InvalidOperationException { Message: SettingsProfileStore.ProfileChangedMessage } => SettingsProfileStore.ProfileChangedMessage,
                _ => "Could not change the connection. Rescan before trying again.",
            }, failed);
        } finally {
            row.Refresh();
            Busy = false;
        }
    }

    /// One member's part of a row's change, with what its removal kept and its install missed.
    async Task<(ProcessResult Result, string Removed, string Installed)> ConfigureMemberAsync(
            HarnessSettingsRow row, HarnessId member, bool record, bool tools, bool repair, bool recordingOnly) {
        var flag = member.PluginInstallFlag;
        if (recordingOnly) {
            var change = await _cli.PluginRecordingAsync(member.Flag, record, _lifetime.Token);
            return (change, record ? "" : change.Stderr.Trim(), record ? change.Stderr.Trim() : "");
        }
        if (!record && !tools) {
            var removal = await _cli.PluginRemoveAsync(flag, _lifetime.Token);
            return (removal, removal.Stderr.Trim(), "");
        }
        var offersTools = HarnessSettingsRow.OffersToolsFor(member);
        // Install only ever adds, so anything the new answer drops comes out first.
        var drops = !repair && ((row.WiredOf(member) == true && !record) || (offersTools && row.ToolsOf(member) && !tools));
        var result = drops ? await _cli.PluginRemoveAsync(flag, _lifetime.Token) : new ProcessResult(0, "", "", false);
        if (result is not { ExitCode: 0, TimedOut: false }) return (result, "", "");
        var removed = result.Stderr.Trim();
        result = await _cli.PluginInstallAsync(flag, _lifetime.Token, HarnessInstallOptions.For(member, record, offersTools ? tools : true));
        var installed = result.Stderr.Trim();
        // A removal's warnings (configuration it preserved) still apply once the install succeeds.
        if (removed.Length > 0) result = result with { Stderr = $"{removed}\n{installed}".TrimEnd() };
        return (result, removed, installed);
    }

    static string Joined(string first, string second) =>
        first.Length == 0 ? second : second.Length == 0 ? first : $"{first}\n{second}";

    /// VS Code runs new hooks at once; its kcap tools, and a Copilot CLI session in a terminal, load at startup.
    internal static string Completed(HarnessSettingsRow row, bool record, bool tools) => row.Id != HarnessId.Copilot
        ? $"Setup completed. Restart {row.Label} to load the changes."
        : (record, tools) switch {
            (true, true)  => "Setup completed. Chats in VS Code are stored now. Quit and reopen VS Code to give Copilot kcap's tools, "
                             + "and restart any Copilot CLI session running in a terminal.",
            (true, false) => "Setup completed. Chats in VS Code are stored now. Restart any Copilot CLI session running in a terminal.",
            _             => "Setup completed. Quit and reopen VS Code to give Copilot kcap's tools, "
                             + "and restart any Copilot CLI session running in a terminal.",
        };

    /// Discovery reads this machine's history without asking the server, so the count includes any chat already stored,
    /// which the import then skips.
    async Task OfferImportAsync(HarnessSettingsRow row, int lookup) {
        ImportDiscoveryReport? report;
        try {
            if (await Task.Run(ImportForbidden, _lifetime.Token)) return;
            report = await _cli.ImportDiscoverAsync([.. row.Members.Select(id => id.Flag)], _lifetime.Token);
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not look for {row.Label}'s earlier chats: {ex.Message}");
            return;
        }
        if (report is null || !Rows.Contains(row) || !row.IsConfigured || !row.IsCurrentImportLookup(lookup)) return;
        row.OfferImport(report.Repos.Sum(r => r.Sessions) + report.UnmatchedSessions);
    }

    /// Device management can turn importing past sessions off; a user's own false only stops setup asking.
    bool ImportForbidden() {
        var profile = _store.LoadProfile();
        return profile.ImportPastSessions == false && profile.ManagedKeys.Contains("import_past_sessions");
    }

    /// Everything the tool wrote, private to its owner and without generated titles: nothing in Settings asked who
    /// should read it or whether to send excerpts to a model provider.
    void ImportEarlier(HarnessSettingsRow row) {
        if (_showImport is null || row.EarlierChats is not { } expected) return;
        row.OfferImport(null);
        var run = new HistoryImportRun(expected, 0, "from your whole history", 1, _post);
        _showImport(run);
        run.Start(_cli, [new ImportRequest(ImportScopeChoice.Everything, null, [.. row.Members.Select(id => id.Flag)], Private: true, SkipTitle: true)]);
    }

    /// Asked only of a wired tool: there is nothing to trust before kcap's hooks are in. A change made here rewrote
    /// the hooks, so the answer stored for the old files no longer holds and the tool itself is asked.
    bool Untrusted(HarnessId id, bool? wired, bool askTool = false) => wired == true && _isUntrusted?.Invoke(id, askTool) == true;

    async Task RememberSetupAsync(HarnessSettingsRow row, bool unverified, IReadOnlyDictionary<HarnessId, bool>? tools = null) {
        row.SetSetupUnverified(unverified);
        if (tools is { } installed) row.SetTools(installed);
        if (_toolsMemory is null) return;
        var vendors = row.Members.Select(id => id.VendorId).ToList();
        await _toolsMemory.UpdateAsync(state => state with {
            UnverifiedHarnessSetups = unverified
                ? [.. (state.UnverifiedHarnessSetups ?? []).Where(v => !vendors.Contains(v)), .. vendors]
                : [.. (state.UnverifiedHarnessSetups ?? []).Where(v => !vendors.Contains(v))],
            HarnessToolsByVendor = tools is { Count: > 0 }
                ? WithTools(state.HarnessToolsByVendor, tools)
                : state.HarnessToolsByVendor,
        });
    }

    static Dictionary<string, bool> WithTools(IReadOnlyDictionary<string, bool>? remembered, IReadOnlyDictionary<HarnessId, bool> tools) {
        var updated = remembered is null ? new Dictionary<string, bool>() : new Dictionary<string, bool>(remembered);
        foreach (var (id, enabled) in tools) updated[id.VendorId] = enabled;
        return updated;
    }

    public void Dispose() {
        _lifetime.Cancel();
        RescanCommand.Dispose();
        ConnectCommand.Dispose();
        ToggleConnectionCommand.Dispose();
        ToggleToolsCommand.Dispose();
        ImportEarlierCommand.Dispose();
        DeclineImportCommand.Dispose();
        ToggleGrokBotCommand.Dispose();
        _lifetime.Dispose();
    }
}
