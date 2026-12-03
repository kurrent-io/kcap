using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// A session header's title and its in-place rename. A renamable title is the rename control: a click
/// opens the field, and so do Enter, Space or F2 once Tab reaches it; leaving the field hands focus back to
/// the title. The title and the field mark their presses handled so a header that drags the window on a
/// blank press never starts a drag from inside them; a title that can't be renamed still drags.
public partial class SessionTitleEditor : UserControl {
    internal const string RenameHelp = "Press Enter to rename";

    SessionTitleEditorViewModel? _model;

    public SessionTitleEditor() {
        InitializeComponent();
        TitleInput.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        TitleInput.AddHandler(PointerPressedEvent, (_, e) => e.Handled = true, RoutingStrategies.Bubble, handledEventsToo: true);
        TitleText.PointerPressed += OnTitlePressed;
        TitleText.KeyDown += OnTitleKeyDown;
        DataContextChanged += (_, _) => {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as SessionTitleEditorViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            SyncRenameHelp();
        };
    }

    void SyncRenameHelp() => AutomationProperties.SetHelpText(TitleText, _model is { CanBeginRename: true } ? RenameHelp : null);

    // Entering edit mode selects the whole title; a failed save hands the field back as it was; leaving
    // it from inside returns focus to the title, so a keyboard rename ends where it began.
    void OnModelChanged(object? sender, PropertyChangedEventArgs e) {
        if (sender is not SessionTitleEditorViewModel model) return;
        switch (e.PropertyName) {
            case nameof(SessionTitleEditorViewModel.CanBeginRename):
                SyncRenameHelp();
                break;
            case nameof(SessionTitleEditorViewModel.IsEditing) when model.IsEditing:
                _endedByKey = false;
                FocusInput(model, selectAll: true);
                break;
            case nameof(SessionTitleEditorViewModel.IsEditing) when EditHoldsFocus():
                var method = _endedByKey ? NavigationMethod.Tab : NavigationMethod.Unspecified;
                Dispatcher.UIThread.Post(() => {
                    if (ReferenceEquals(model, _model) && TitleText.Focusable) TitleText.Focus(method);
                }, DispatcherPriority.Loaded);
                break;
            case nameof(SessionTitleEditorViewModel.IsSaving) when model is { IsEditing: true, IsSaving: false }:
                FocusInput(model, selectAll: false);
                break;
        }
    }

    void FocusInput(SessionTitleEditorViewModel model, bool selectAll) =>
        Dispatcher.UIThread.Post(() => {
            if (!ReferenceEquals(model, _model) || !model.IsInputEnabled) return;
            TitleInput.Focus();
            if (selectAll) TitleInput.SelectAll();
        }, DispatcherPriority.Loaded);

    // Set when Enter or Escape ends the edit, so the title it returns to shows keyboard focus.
    bool _endedByKey;

    // A save disables the field, which drops its focus to nothing; focus somewhere else was the user's choice.
    bool EditHoldsFocus() =>
        TitleEditing.IsKeyboardFocusWithin || TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() is null or TopLevel;

    void OnTitlePressed(object? sender, PointerPressedEventArgs e) {
        if (_model is not { CanBeginRename: true }) return;
        if (e.GetCurrentPoint(TitleText).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        e.Handled = true;
        Run(_model.BeginEditCommand);
    }

    void OnTitleKeyDown(object? sender, KeyEventArgs e) {
        if (_model is not { CanBeginRename: true } || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key is not (Key.Enter or Key.Space or Key.F2)) return;
        e.Handled = true;
        Run(_model.BeginEditCommand);
    }

    void OnInputKeyDown(object? sender, KeyEventArgs e) {
        if (_model is null) return;
        ICommand? command = e.Key switch {
            Key.Enter => _model.SaveCommand,
            Key.Escape => _model.CancelCommand,
            _ => null,
        };
        if (command is null) return;
        e.Handled = true;
        _endedByKey = true;
        Run(command);
    }

    static void Run(ICommand command) {
        if (command.CanExecute(null)) command.Execute(null);
    }
}
