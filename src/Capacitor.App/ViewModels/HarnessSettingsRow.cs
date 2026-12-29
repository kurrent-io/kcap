using System.Globalization;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Setup;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One coding tool as Settings shows it. What kcap set up for it is the computer's, not a profile's:
/// the hooks it installs carry no profile, and each session picks one when it starts.
public sealed class HarnessSettingsRow : ReactiveObject {
    bool _untrusted;
    int _importLookup;

    readonly Dictionary<HarnessId, bool?> _wired;
    readonly Dictionary<HarnessId, bool> _tools;

    internal HarnessSettingsRow(HarnessIdentity identity, DetectedAgent detected, bool? wired, bool tools, bool setupUnverified = false,
            bool untrusted = false)
        : this(identity.Label, [(identity.Id, detected, wired, tools)], setupUnverified, untrusted) { }

    /// One row for the detected members of an entry; its switches apply to every one of them.
    internal HarnessSettingsRow(string label, IReadOnlyList<(HarnessId Id, DetectedAgent Detected, bool? Wired, bool Tools)> members,
            bool setupUnverified = false, bool untrusted = false) {
        _wired = members.ToDictionary(m => m.Id, m => m.Wired);
        _tools = members.Where(m => OffersToolsFor(m.Id)).ToDictionary(m => m.Id, m => m.Tools);
        SetupUnverified = setupUnverified;
        _untrusted = untrusted;
        Members = [.. members.Select(m => m.Id)];
        Label = label;
        Signal = members.Any(m => m.Detected.BinaryFound) ? "Installed on this computer"
            : members.Any(m => m.Detected.DesktopAppFound) ? "Its desktop app or its app data is on this computer"
            : "Its settings folder is on this computer";
        ConsentNote = Id == HarnessId.Codex
            ? "Also lets Codex's sandbox reach the servers of every kcap profile, so its skills can connect. Disconnecting Codex keeps this access."
            : null;
    }

    /// The first detected member, which decides the row's wording.
    public HarnessId Id => Members[0];
    internal IReadOnlyList<HarnessId> Members { get; }
    public string Label { get; }
    public string Signal { get; }
    public string? ConsentNote { get; }

    /// Claude Code and Codex install their tools with recording, so one choice covers both.
    public bool ToolsBundled => Members.All(HarnessInstallOptions.ToolsBundled);
    public bool OffersTools => Members.Any(OffersToolsFor);
    public bool RecordOnly => !ToolsBundled && !OffersTools;

    internal static bool OffersToolsFor(HarnessId id) => HarnessInstallOptions.OffersTools(id);

    /// Recording when every member records, unknown when any member could not be read.
    internal bool? Wired => _wired.Values.Any(w => w is null) ? null : _wired.Values.All(w => w == true);

    internal bool? WiredOf(HarnessId id) => _wired.GetValueOrDefault(id);
    public bool IsConfigured => Wired == true;
    public bool ConnectionUnknown => Wired is null;
    public bool SetupUnverified { get; private set; }
    /// Hooks in place that the tool refuses to run until the user trusts them, so nothing records.
    public bool AwaitingTrust => IsConfigured && !SetupUnverified && _untrusted;
    public bool NeedsAttention => ConnectionUnknown || SetupUnverified || AwaitingTrust;
    public bool ShowRecordingStatus => IsConfigured && !SetupUnverified && !AwaitingTrust;
    /// Some members record and others do not; the row's switch turns recording on for all of them.
    public bool PartlyRecording => !SetupUnverified && Wired == false && _wired.Values.Any(w => w == true);
    /// Tools installed for a tool kcap does not record.
    public bool ToolsOnly => !SetupUnverified && Wired == false && !PartlyRecording && _tools.Values.Any(tools => tools);
    public bool HasStatus => IsConfigured || NeedsAttention || PartlyRecording || ToolsOnly;

    /// Whether kcap's tools are installed, as far as Settings last set them.
    public bool Tools => ToolsBundled ? IsConfigured : _tools.Count > 0 && _tools.Values.All(tools => tools);
    internal bool ToolsOf(HarnessId id) => _tools.GetValueOrDefault(id);
    public bool? ToolsSelection => SetupUnverified ? null : Tools;

    public string? ConnectionLabel => SetupUnverified ? "Setup unverified" : AwaitingTrust ? $"Needs approval in {Label}" : Wired switch {
        true => "Recording", null => "Could not check",
        _ => PartlyRecording ? $"Recording {Names(true)} only" : ToolsOnly ? "Tools only" : null,
    };
    public string? ConnectionTip => SetupUnverified
        ? "The last change could not be verified. Agent tools may be missing. Try the change again."
        : AwaitingTrust
        ? $"{Label} runs kcap's hooks only once you trust them, so nothing is recorded yet. Run codex once in a terminal and approve them, "
          + "or use Settings → Hooks in the Codex app. codex exec never asks."
        : Wired switch {
        true => "kcap records this tool's sessions. Each one goes to the profile set for its repository",
        null => "kcap could not read this tool's settings to tell whether it records",
        _ => PartlyRecording ? $"kcap records {Names(true)}'s sessions but not {Names(false)}'s. Turn on Session recording to record both."
            : ToolsOnly ? "The agent has kcap's tools, but its sessions are not recorded" : null,
    };

    string Names(bool recording) =>
        string.Join(" and ", Members.Where(id => (WiredOf(id) == true) == recording).Select(HarnessRegistry.NameOf));

    public string RecordLabel => ToolsBundled ? "Session recording and agent tools" : "Session recording";
    public string RecordName => $"Session recording for {Label}";
    public string RecordTip => ToolsBundled
        ? $"kcap records {Label}'s sessions and gives it kcap's agent tools. {Label} installs the two together. The tools let the agent search your recorded sessions and use kcap from its chat."
        : $"kcap records each {Label} session through hooks in its settings.";
    public string ToolsName => $"Agent tools for {Label}";

    public const string ToolsTip =
        "kcap's MCP servers and skills. They let the agent search your recorded sessions and use kcap from its chat.";

    internal void SetWired(bool? wired) {
        foreach (var id in Members) _wired[id] = wired;
        Raise();
    }

    internal void SetWired(HarnessId id, bool? wired) {
        _wired[id] = wired;
        Raise();
    }

    internal void Refresh() => Raise();

    internal void SetTools(IReadOnlyDictionary<HarnessId, bool> tools) {
        foreach (var (id, value) in tools) _tools[id] = value;
        Raise();
    }

    internal void SetSetupUnverified(bool unverified) {
        SetupUnverified = unverified;
        Raise();
    }

    internal void SetUntrusted(bool untrusted) {
        _untrusted = untrusted;
        Raise();
    }

    void Raise() {
        this.RaisePropertyChanged(nameof(IsConfigured));
        this.RaisePropertyChanged(nameof(ConnectionUnknown));
        this.RaisePropertyChanged(nameof(SetupUnverified));
        this.RaisePropertyChanged(nameof(AwaitingTrust));
        this.RaisePropertyChanged(nameof(NeedsAttention));
        this.RaisePropertyChanged(nameof(ShowRecordingStatus));
        this.RaisePropertyChanged(nameof(PartlyRecording));
        this.RaisePropertyChanged(nameof(ToolsOnly));
        this.RaisePropertyChanged(nameof(HasStatus));
        this.RaisePropertyChanged(nameof(Tools));
        this.RaisePropertyChanged(nameof(ToolsSelection));
        this.RaisePropertyChanged(nameof(ConnectionLabel));
        this.RaisePropertyChanged(nameof(ConnectionTip));
    }

    public string? Message { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Set when Message reports a failure, which then reads as that failure's detail.
    public string? ErrorTitle { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// The command line's own output, kept behind Show details: it names files and errors a reader rarely needs.
    public string? Details { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// The callout reports a change that finished with warnings rather than one that failed.
    public bool IsWarning { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// Sessions this tool wrote before recording was turned on, which the row offers to import; null when it offers none.
    public int? EarlierChats {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(OffersImport));
            this.RaisePropertyChanged(nameof(ImportOffer));
        }
    }
    public bool OffersImport => EarlierChats is > 0;
    public string? ImportOffer => EarlierChats switch {
        1          => "Import 1 earlier chat?",
        { } count  => $"Import {count.ToString("N0", CultureInfo.CurrentCulture)} earlier chats?",
        null       => null,
    };

    internal void OfferImport(int? earlierChats) => EarlierChats = earlierChats is > 0 ? earlierChats : null;

    /// Each change to the row starts a new look for earlier chats, so an answer to an older one is dropped.
    internal int StartImportLookup() => ++_importLookup;
    internal bool IsCurrentImportLookup(int lookup) => lookup == _importLookup;

    internal void Report(string? message, string? errorTitle = null, string? details = null, bool warning = false) {
        Message = message;
        ErrorTitle = errorTitle;
        Details = string.IsNullOrWhiteSpace(details) ? null : details.Trim();
        IsWarning = warning;
    }
}
