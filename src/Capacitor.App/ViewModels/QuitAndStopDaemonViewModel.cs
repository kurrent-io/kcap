using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// <summary>The one window of "Quit and stop daemon…": it asks, shows the stop while it runs, and stays open with the
/// reason when the daemon could not be stopped.</summary>
public sealed class QuitAndStopDaemonViewModel : ReactiveObject, IDisposable {
    internal const string FailedMessage =
        "kcap couldn't confirm that the daemon stopped, so the app is still open. Try again, or choose Quit in the menu to close only the app.";
    internal const string StoppingMessage = "Stopping the daemon and its agents. This can take a couple of minutes.";
    const string Afterwards =
        "Agents can't start on this computer until the daemon runs again. It starts when you open kcap, and may start when you next sign in.";

    readonly CompositeDisposable _disposables = new();
    readonly Subject<Unit> _closeRequested = new();
    string _question;

    /// <param name="resumesAgents">Whether the attached daemon keeps stopped agents for its next start.</param>
    /// <param name="stop">Stops the daemon; true only once it is confirmed gone.</param>
    public QuitAndStopDaemonViewModel(
            IObservable<DaemonActivity?> activity, Func<bool> resumesAgents, Func<Task<bool>> stop, Action quit) {
        _question = Question(null, resumes: false);
        activity.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(latest => {
            _question = Question(latest?.ActiveAgents, resumesAgents());
            this.RaisePropertyChanged(nameof(Message));
        }).DisposeWith(_disposables);

        var idle = this.WhenAnyValue(x => x.IsStopping).Select(stopping => !stopping);
        StopCommand = ReactiveCommand.CreateFromTask(async () => {
            HasFailed = false;
            IsStopping = true;
            if (await stop()) {
                // Still shown as stopping: the app closes this window as it exits.
                quit();
                return;
            }
            HasFailed = true;
            IsStopping = false;
        }, idle).DisposeWith(_disposables);
        CancelCommand = ReactiveCommand.Create(() => _closeRequested.OnNext(Unit.Default), idle).DisposeWith(_disposables);
    }

    public ReactiveCommand<Unit, Unit> StopCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }
    public IObservable<Unit> CloseRequested => _closeRequested;

    public bool IsStopping {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseText();
        }
    }

    public bool HasFailed {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseText();
        }
    }

    public string Title => HasFailed ? "The daemon may still be running" : "Quit kcap and stop the daemon?";
    public string Message => IsStopping ? StoppingMessage : HasFailed ? FailedMessage : _question;
    public string StopText => HasFailed ? "Try again" : "Stop and quit";
    public string CancelText => HasFailed ? "Close" : "Cancel";

    void RaiseText() {
        this.RaisePropertyChanged(nameof(Title));
        this.RaisePropertyChanged(nameof(Message));
        this.RaisePropertyChanged(nameof(StopText));
        this.RaisePropertyChanged(nameof(CancelText));
    }

    /// <param name="agents">Null while no daemon is attached, so what it runs is unknown.</param>
    internal static string Question(int? agents, bool resumes) {
        var stopped = agents switch {
            null => "Any agents the daemon is running are stopped, even mid-turn.",
            0    => "No agents are running.",
            1    => "1 running agent is stopped, even mid-turn.",
            _    => $"{agents} running agents are stopped, even mid-turn.",
        };
        var later = agents is null or 0 ? ""
            : resumes ? " Eligible agents resume when the daemon runs again, if auto-resume is on. Any that don't stop in time won't."
            : " This daemon can't resume them, and uncommitted work in their worktrees is lost.";
        return $"{stopped}{later}\n\n{Afterwards}";
    }

    public void Dispose() {
        _disposables.Dispose();
        _closeRequested.Dispose();
    }
}
