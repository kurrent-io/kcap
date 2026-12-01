using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Inbox;

/// <summary>One notification type's Web, App and Slack switches, the same ones the web app's dialog shows. Flipping one
/// writes all three, as the server replaces them. <see cref="AppOffered"/> is false against a server that predates the
/// App switch, and then the App switch is neither shown nor sent.</summary>
public sealed class InboxTypeRowViewModel : ReactiveObject {
    readonly Func<InboxTypeRowViewModel, bool, bool?, bool, Task> _write;
    bool _applying;

    public string Type         { get; }
    public string DisplayName  { get; }
    public string Description  { get; }
    public bool   SlackCapable { get; }
    public bool   Retired      { get; }
    public bool   SlackUsable  { get; }
    public bool   AppOffered   { get; }
    public string WebName      => $"Web: {DisplayName}";
    public string AppName      => $"App: {DisplayName}";
    public string SlackName    => SlackCapable ? $"Slack: {DisplayName}" : $"Slack: not available for {DisplayName} (in-app only)";

    public bool Enabled {
        get;
        set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!_applying) _ = _write(this, value, App, SlackEnabled);
        }
    }

    public bool AppEnabled {
        get;
        set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!_applying) _ = _write(this, Enabled, value, SlackEnabled);
        }
    }

    public bool SlackEnabled {
        get;
        set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!_applying) _ = _write(this, Enabled, App, value);
        }
    }

    bool? App => AppOffered ? AppEnabled : null;

    public InboxTypeRowViewModel(NotificationTypePrefDto dto, bool slackConnected, Func<InboxTypeRowViewModel, bool, bool?, bool, Task> write) {
        _write       = write;
        Type         = dto.Type;
        DisplayName  = dto.DisplayName;
        Description  = dto.Description;
        SlackCapable = dto.SlackCapable;
        Retired      = dto.Retired;
        SlackUsable  = dto.SlackCapable && slackConnected;
        AppOffered   = dto.AppEnabled is not null;
        Apply(dto);
    }

    /// <summary>Takes the server's values without writing them back.</summary>
    public void Apply(NotificationTypePrefDto dto) {
        _applying = true;
        try {
            Enabled      = dto.Enabled;
            AppEnabled   = dto.AppEnabled ?? false;
            SlackEnabled = dto.SlackEnabled;
        } finally {
            _applying = false;
        }
    }
}
