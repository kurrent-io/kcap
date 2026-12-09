using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Core.Telemetry.Catalog;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public sealed class CaptureSettingsViewModel : ReactiveObject, IDisposable {
    readonly SettingsProfileStore _store;
    readonly CancellationTokenSource _lifetime;
    readonly Func<CancellationToken, Task<VisibilityOptionsRead?>>? _visibilityOptions;
    readonly DesktopUsage _usage;
    string _storedVisibility;
    // What the page last selected on its own; a selection differing from it is the user's unsaved choice.
    string? _shownVisibility;
    string? _visibility;
    string _allowedRepos;
    string _excludedRepos;
    string _allowedPaths;
    string _excludedPaths;
    // The four lists as the profile holds them, normalised the way a save writes them.
    string[][] _savedLists;
    // The page as typed when the last save went through; any edit from it clears that save's confirmation.
    (string?, string, string, string, string) _typedAtSave;
    // The page is changing the selection itself, which is no edit of the user's.
    bool _pageSelects;
    static readonly string[] CaptureKeys = ["default_visibility", "allowed_repos", "excluded_repos", "allowed_paths", "excluded_paths"];
    // The fields shown as managed when the page opened; a save never writes what they display.
    readonly FrozenSet<string> _locked;

    public CaptureSettingsViewModel(SettingsProfileStore store, CancellationToken appLifetime = default,
            bool isLocal = false, Func<CancellationToken, Task<VisibilityOptionsRead?>>? visibilityOptions = null,
            DesktopUsage? usage = null) {
        _store = store;
        _usage = usage ?? DesktopUsage.Off;
        VisibilityVisible = !isLocal;
        _visibilityOptions = visibilityOptions;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(appLifetime);
        var profile = store.LoadProfile();
        _storedVisibility = NormalizeVisibility(profile.DefaultVisibility);
        _visibility = _shownVisibility = _storedVisibility;
        _allowedRepos = string.Join('\n', profile.AllowedRepos);
        _excludedRepos = string.Join('\n', profile.ExcludedRepos);
        _allowedPaths = string.Join('\n', profile.AllowedPaths);
        _excludedPaths = string.Join('\n', profile.ExcludedPaths);
        _savedLists = EditedLists();
        _locked = CaptureKeys.Where(profile.ManagedKeys.Contains).ToFrozenSet();
        VisibilityManaged    = _locked.Contains("default_visibility");
        AllowedReposManaged  = _locked.Contains("allowed_repos");
        ExcludedReposManaged = _locked.Contains("excluded_repos");
        AllowedPathsManaged  = _locked.Contains("allowed_paths");
        ExcludedPathsManaged = _locked.Contains("excluded_paths");
        this.WhenAnyValue(x => x.Visibility, x => x.AllowedRepos, x => x.ExcludedRepos, x => x.AllowedPaths, x => x.ExcludedPaths,
                x => x.VisibilityEditable, (_, _, _, _, _, _) => Unit.Default)
            .Subscribe(_ => Restate());
        SaveCommand = ReactiveCommand.CreateFromTask(SaveAsync,
            this.WhenAnyValue(x => x.Busy, x => x.Loading, x => x.HasChanges, (busy, loading, changed) => !busy && !loading && changed));
    }

    public string ProfileName => _store.ProfileName;
    public static string ManagedNote => PrivacySettingsViewModel.ManagedByOrganization;
    public bool VisibilityManaged { get; }
    public bool AllowedReposManaged { get; }
    public bool ExcludedReposManaged { get; }
    public bool AllowedPathsManaged { get; }
    public bool ExcludedPathsManaged { get; }
    public bool RepositoriesManaged => AllowedReposManaged || ExcludedReposManaged;
    public bool FoldersManaged => AllowedPathsManaged || ExcludedPathsManaged;
    public bool VisibilityChangeable => VisibilityEditable && !VisibilityManaged;
    public bool VisibilityVisible { get; }
    public IReadOnlyList<VisibilityOption> VisibilityOptions { get; private set; } = HarnessesStepViewModel.AllVisibilityOptions;
    public string? Visibility { get => _visibility; set => this.RaiseAndSetIfChanged(ref _visibility, value); }
    /// Why the selection is not the saved audience as written: this server does not offer it.
    public string? VisibilityNote { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string AllowedRepos { get => _allowedRepos; set => this.RaiseAndSetIfChanged(ref _allowedRepos, value); }
    public string ExcludedRepos { get => _excludedRepos; set => this.RaiseAndSetIfChanged(ref _excludedRepos, value); }
    public string AllowedPaths { get => _allowedPaths; set => this.RaiseAndSetIfChanged(ref _allowedPaths, value); }
    public string ExcludedPaths { get => _excludedPaths; set => this.RaiseAndSetIfChanged(ref _excludedPaths, value); }
    public string? Message {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            Saved = false;
        }
    }
    /// The page holds something a save would write that the profile does not.
    public bool HasChanges { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// The save went through; the message then adds what it did not change.
    public bool Saved { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// A save in progress: the one Capture operation closing Settings must wait for.
    public bool Busy { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Reading the server's sharing options: read-only, so closing may abandon it.
    public bool Loading { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// False when the server's options could not be read; the stored choice is then kept as it is.
    public bool VisibilityEditable {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(VisibilityChangeable));
        }
    } = true;
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }

    public async Task RefreshVisibilityOptionsAsync() {
        if (!VisibilityVisible || _visibilityOptions is null || Busy || Loading) return;
        Loading = true;
        try {
            var read = await _visibilityOptions(_lifetime.Token);
            // Only a server that does not serve the route means "every stop"; a failed read says nothing
            // about this tenant, so it must not offer audiences the server may not honour.
            if (read is not { Problem: null } answered) {
                VisibilityEditable = false;
                return;
            }
            VisibilityEditable = true;
            var unsaved = Visibility != _shownVisibility ? Visibility : null;
            PageSelects(() => {
                VisibilityOptions = answered.Offer is { } offer
                    ? [.. offer.Options.Select(o => new VisibilityOption(o.Key!, o.Label!, o.Detail ?? ""))]
                    : HarnessesStepViewModel.AllVisibilityOptions;
                this.RaisePropertyChanged(nameof(VisibilityOptions));
                // Replacing the items clears the view's two-way selection before it can select the new item.
                SelectSaved();
                if (unsaved is not null && VisibilityOptions.Any(o => o.Value == unsaved)) Visibility = unsaved;
            });
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
        } catch (Exception ex) {
            VisibilityEditable = false;
            Console.Error.WriteLine($"kcap: settings visibility options read failed: {ex.Message}");
        } finally { Loading = false; }
    }

    /// Picks up an audience saved outside this page, such as a <c>kcap config set</c>, unless the selection holds an
    /// unsaved choice.
    public async Task ReloadSavedVisibilityAsync() {
        if (!VisibilityVisible || Busy || Loading) return;
        string stored;
        try {
            stored = NormalizeVisibility((await Task.Run(_store.LoadProfile, _lifetime.Token)).DefaultVisibility);
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: settings profile reload failed: {ex.Message}");
            return;
        }
        if (stored == _storedVisibility || Busy || Loading) return;
        var unsaved = Visibility != _shownVisibility;
        _storedVisibility = stored;
        if (!unsaved) PageSelects(SelectSaved);
        Restate();
    }

    void PageSelects(Action select) {
        _pageSelects = true;
        try {
            select();
        } finally {
            _pageSelects = false;
        }
        if (Saved) _typedAtSave = Typed();
        Restate();
    }

    void Restate() {
        var visibilityChanged = VisibilityVisible && VisibilityChangeable && Visibility is not null && Visibility != _storedVisibility;
        HasChanges = visibilityChanged || !EditedLists().Zip(_savedLists).All(pair => pair.First.SequenceEqual(pair.Second));
        if (Saved && !_pageSelects && Typed() != _typedAtSave) Message = null;
    }

    (string?, string, string, string, string) Typed() => (Visibility, AllowedRepos, ExcludedRepos, AllowedPaths, ExcludedPaths);

    string[][] EditedLists() => [Lines(AllowedRepos), Lines(ExcludedRepos), Lines(AllowedPaths), Lines(ExcludedPaths)];

    /// Selects what the saved audience means on this server, which is the saved audience itself wherever it is offered.
    void SelectSaved() {
        var effective = Effective(_storedVisibility, VisibilityOptions);
        Visibility = _shownVisibility = effective;
        VisibilityNote = effective == _storedVisibility ? null
            : effective is null ? $"Your saved answer, “{Label(_storedVisibility)}”, is not offered by this server. Choose who can read new sessions."
            : $"Your saved answer, “{Label(_storedVisibility)}”, is not offered by this server. Here it reaches the same readers as the answer selected below, and Save stores that one.";
    }

    /// <c>org_public</c> on a server with no organization owner resolves through the project rule alone, and
    /// <c>project</c> on a server without projects through none, which leaves the owner. Null when nothing offered
    /// matches the saved audience.
    internal static string? Effective(string stored, IReadOnlyList<VisibilityOption> offered) {
        string[] candidates = stored switch {
            "org_public" => ["org_public", "project", "private"],
            "project"    => ["project", "private"],
            _            => [stored],
        };
        return candidates.FirstOrDefault(c => offered.Any(o => o.Value == c));
    }

    static string Label(string visibility) =>
        HarnessesStepViewModel.AllVisibilityOptions.FirstOrDefault(o => o.Value == visibility)?.Label ?? visibility;

    internal async Task SaveAsync() {
        if (Busy || Loading) return;
        // No choice on screen saves none: a local server shares every session with its one user.
        var keepVisibility = !VisibilityVisible || !VisibilityChangeable;
        var visibility = keepVisibility ? _storedVisibility : Visibility;
        if (visibility is null || (!keepVisibility && !VisibilityOptions.Any(o => o.Value == visibility))) {
            Message = "Choose who can read new sessions.";
            return;
        }
        var allowedRepos = Lines(AllowedRepos);
        var excludedRepos = Lines(ExcludedRepos);
        // A managed list is the organization's, and the save leaves it alone.
        if ((AllowedReposManaged ? [] : allowedRepos).Concat(ExcludedReposManaged ? [] : excludedRepos).Any(r => r.Split('/') is not [ { Length: > 0 }, { Length: > 0 } ] || r.Any(char.IsWhiteSpace))) {
            Message = "Enter repositories as owner/repo, one per line.";
            return;
        }
        var allowedPaths = Lines(AllowedPaths);
        var excludedPaths = Lines(ExcludedPaths);
        if ((AllowedPathsManaged ? [] : allowedPaths).Concat(ExcludedPathsManaged ? [] : excludedPaths).Any(p => !Path.IsPathFullyQualified(p) && !IsHomeRelative(p))) {
            Message = "Enter absolute folder paths or paths starting with ~/, one per line.";
            return;
        }
        Busy = true;
        try {
            await _store.SaveCaptureAsync(new Profile {
                DefaultVisibility = visibility, AllowedRepos = allowedRepos, ExcludedRepos = excludedRepos,
                AllowedPaths = allowedPaths, ExcludedPaths = excludedPaths,
            }, _lifetime.Token, keepVisibility, _locked);
            Report(keepVisibility ? null : visibility, [allowedRepos, excludedRepos, allowedPaths, excludedPaths]);
            if (!keepVisibility) {
                _storedVisibility = visibility;
                _shownVisibility = visibility;
                VisibilityNote = null;
            }
            _savedLists = [allowedRepos, excludedRepos, allowedPaths, excludedPaths];
            Restate();
            _typedAtSave = Typed();
            Message = "Sessions already on the server are unchanged.";
            Saved = true;
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not save capture settings: {ex.Message}");
            Message = SettingsProfileStore.SaveFailureText(ex, "Could not save capture settings. Try again.");
        } finally { Busy = false; }
    }

    /// What a save changed, against the profile as it stood before it.
    void Report(string? visibility, string[][] lists) {
        if (visibility is not null && visibility != _storedVisibility)
            _usage.SettingChanged(SettingId.DefaultVisibility, SettingValues.Visibility(visibility));
        if (!lists[0].SequenceEqual(_savedLists[0]) || !lists[1].SequenceEqual(_savedLists[1])) _usage.SettingChanged(SettingId.CaptureRepos);
        if (!lists[2].SequenceEqual(_savedLists[2]) || !lists[3].SequenceEqual(_savedLists[3])) _usage.SettingChanged(SettingId.CapturePaths);
    }

    // The forms the CLI's path normaliser expands: ~/ everywhere, and ~\ where that is the separator.
    static bool IsHomeRelative(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
                    || path.StartsWith("~" + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // The CLI reads a hand-edited or migrated value the same way, so a "Private" on disk is not a
    // choice the page fails to recognise.
    static string NormalizeVisibility(string? raw) =>
        raw?.ToLowerInvariant() is { } lower && AppConfig.ValidVisibilities.Contains(lower) ? lower : "org_public";

    static string[] Lines(string? text) => (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal).ToArray();

    public void Dispose() {
        _lifetime.Cancel();
        SaveCommand.Dispose();
        _lifetime.Dispose();
    }
}
