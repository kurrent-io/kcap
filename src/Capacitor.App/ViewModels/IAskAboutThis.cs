namespace Capacitor.App.ViewModels;

/// A chat that can point the next ask at one of its messages.
public interface IAskAboutThis {
    bool CanAskAbout(ChatItemViewModel item);

    void AskAbout(ChatItemViewModel item);
}
