namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>A tab of a session open in the desktop app.</summary>
public enum SessionTab { Chat, Terminal, PullRequest, Artefacts }

public static class SessionTabs {
    public static string Wire(this SessionTab tab) => tab switch {
        SessionTab.Chat        => "chat",
        SessionTab.Terminal    => "terminal",
        SessionTab.PullRequest => "pull_request",
        _                      => "artefacts",
    };
}
