using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// <summary>The one window of "Quit and stop daemon…": it asks, shows the stop while it runs, and stays open with the
/// reason when the daemon could not be stopped, or with the agents that will not resume when it was.</summary>
public sealed class QuitAndStopDaemonViewModel : ReactiveObject, IDisposable {
    internal const string FailedMessage =
        "kcap couldn't confirm that the daemon stopped, so the app is still open. Try again, or choose Quit in the menu to close only the app.";
    internal const string StoppingMessage = "Stopping the daemon and its agents. This can take a couple of minutes.";
    const string Afterwards =
        "Agents can't start on this computer until the daemon runs again. It starts when you open kcap, and may start when you next sign in.";

    readonly CompositeDisposable _disposables = new();
    readonly Subject<Unit> _closeRequested = new();
    readonly Action _quit;
    string _question;

    /// <param name="resumesAgents">Whether the attached daemon keeps stopped agents for its next start.</param>
    public QuitAndStopDaemonViewModel(
            IObservable<DaemonActivity?> activity, Func<bool> resumesAgents, Func<Task<QuitStopResult>> stop, Action quit) {
        _quit = quit;
        _question = Question(null, resumes: false);
        activity.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(latest => {
            _question = Question(latest?.ActiveAgents, resumesAgents());
            this.RaisePropertyChanged(nameof(Message));
        }).DisposeWith(_disposables);

        var idle = this.WhenAnyValue(x => x.IsStopping).Select(stopping => !stopping);
        StopCommand = ReactiveCommand.CreateFromTask(async () => {
            if (NotResuming is not null) {
                quit();
                return;
            }
            HasFailed = false;
            IsStopping = true;
            var result = await stop();
            if (result is { Stopped: true, NotResuming.IsNone: false }) {
                NotResuming = result.NotResuming;
                IsStopping = false;
                return;
            }
            if (result.Stopped) {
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
            this.RaisePropertyChanged(nameof(IsDestructive));
            RaiseText();
        }
    }

    /// <summary>Set once the daemon has stopped without keeping every agent: all that is left is to read it and quit.</summary>
    public AgentsNotResuming? NotResuming {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanCancel));
            this.RaisePropertyChanged(nameof(IsDestructive));
            RaiseText();
        }
    }

    public bool CanCancel => NotResuming is null;
    public bool IsDestructive => !HasFailed && NotResuming is null;

    /// <summary>With the daemon already stopped, closing the window can only finish the quit.</summary>
    public void QuitAfterStop() => _quit();

    public string Title => NotResuming is { } lost ? NotResumingTitle(lost) : HasFailed ? "The daemon may still be running" : "Quit kcap and stop the daemon?";
    public string Message => NotResuming is { } lost ? NotResumingMessage(lost) : IsStopping ? StoppingMessage : HasFailed ? FailedMessage : _question;
    public string StopText => NotResuming is not null ? "Quit kcap" : HasFailed ? "Try again" : "Stop and quit";
    public string CancelText => HasFailed ? "Close" : "Cancel";

    void RaiseText() {
        this.RaisePropertyChanged(nameof(Title));
        this.RaisePropertyChanged(nameof(Message));
        this.RaisePropertyChanged(nameof(StopText));
        this.RaisePropertyChanged(nameof(CancelText));
    }

    static string NotResumingTitle(AgentsNotResuming lost) {
        if (lost.Names.Count == 0) return "The daemon stopped, but some agents may not resume";
        var agents = lost.Names.Count == 1 ? "1 agent" : $"{lost.Names.Count} agents";
        return $"The daemon stopped, but {agents} {(lost.Certain ? "won't" : "may not")} resume";
    }

    const int MaxNamed = 5;

    static string NotResumingMessage(AgentsNotResuming lost) {
        if (lost.Names.Count == 0)
            return "kcap couldn't read the daemon's records, so it can't tell which agents were saved.\n\nAfter you reopen kcap, check any sessions you left running.";
        var shown = lost.Names.Count > MaxNamed + 1 ? lost.Names.Take(MaxNamed).Append($"{lost.Names.Count - MaxNamed} more") : lost.Names;
        var one = lost.Names.Count == 1;
        return $"{(lost.Certain ? "" : "kcap couldn't confirm that every agent was saved. ")}"
             + $"{(one ? "This agent" : "These agents")} {(lost.Certain ? "won't" : "may not")} start again when the daemon does:\n\n"
             + string.Join("\n", shown.Select(name => $"• {name}"))
             + $"\n\nAfter you reopen kcap, open {(one ? "its session" : "their sessions")} to see where {(one ? "it" : "they")} stopped.";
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
            : resumes ? " Eligible agents resume when the daemon runs again, if auto-resume is on."
            : " This daemon can't resume them, and uncommitted work in their worktrees is lost.";
        return $"{stopped}{later}\n\n{Afterwards}";
    }

    public void Dispose() {
        _disposables.Dispose();
        _closeRequested.Dispose();
    }
}
