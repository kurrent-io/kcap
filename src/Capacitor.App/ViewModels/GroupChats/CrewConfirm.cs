using System.Windows.Input;

namespace Capacitor.App.ViewModels.GroupChats;

/// A choice the crew bar asks the owner to confirm before it acts.
public sealed record CrewConfirm(string Title, string Body, string ConfirmLabel, ICommand Confirm, bool IsDanger = false);
