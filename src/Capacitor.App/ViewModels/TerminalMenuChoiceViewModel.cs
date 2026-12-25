using System.Reactive;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One choice on a terminal menu the chat answers.
public sealed class TerminalMenuChoiceViewModel {
    public TerminalMenuChoiceViewModel(string label, ReactiveCommand<Unit, Unit> choose) {
        Label  = label;
        Choose = choose;
    }

    public string Label { get; }
    public ReactiveCommand<Unit, Unit> Choose { get; }
}
