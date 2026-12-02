using System.Reactive;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Telemetry.Catalog;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// Settings' Appearance tab: the color scheme, the reading and accessibility preferences, and the UI
/// scale, which the main window's shortcuts can also change while the tab is open.
public sealed class AppearanceSettingsViewModel : ReactiveObject, IDisposable {
    readonly IDisposable _subscription;
    double _scale;

    public DesktopColorSchemeSettings? ColorScheme { get; }
    public DesktopAppearanceSettings? Reading { get; }

    public AppearanceSettingsViewModel(UiScaleSetting setting, DesktopColorSchemeSettings? colorScheme = null, DesktopAppearanceSettings? reading = null,
            DesktopUsage? usage = null) {
        ColorScheme = colorScheme;
        Reading = reading;
        _scale = setting.Current;
        var used = usage ?? DesktopUsage.Off;
        Task Set(double next) {
            if (UiScale.Normalize(next) != setting.Current) used.SettingChanged(SettingId.UiScale);
            return setting.SetAsync(next);
        }
        var scale = this.WhenAnyValue(x => x.Scale);
        SmallerCommand = ReactiveCommand.CreateFromTask(() => Set(UiScale.Smaller(Scale)), scale.Select(s => s > UiScale.Min));
        LargerCommand  = ReactiveCommand.CreateFromTask(() => Set(UiScale.Larger(Scale)), scale.Select(s => s < UiScale.Max));
        ResetCommand   = ReactiveCommand.CreateFromTask(() => Set(UiScale.Default), scale.Select(s => s != UiScale.Default));
        _subscription  = setting.Changes.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(s => Scale = s);
    }

    public double Scale {
        get => _scale;
        private set {
            this.RaiseAndSetIfChanged(ref _scale, value);
            this.RaisePropertyChanged(nameof(ScaleLabel));
        }
    }

    public string ScaleLabel => UiScale.Label(Scale);

    public string ShortcutHint { get; } = OperatingSystem.IsMacOS()
        ? "Scales text and layout together. ⌘+ and ⌘− also change it, and ⌘0 resets it."
        : "Scales text and layout together. Ctrl++ and Ctrl+− also change it, and Ctrl+0 resets it.";

    public ReactiveCommand<Unit, Unit> SmallerCommand { get; }
    public ReactiveCommand<Unit, Unit> LargerCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetCommand { get; }

    public void Dispose() {
        _subscription.Dispose();
        SmallerCommand.Dispose();
        LargerCommand.Dispose();
        ResetCommand.Dispose();
    }
}
