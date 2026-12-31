namespace Capacitor.Cli.Core.Config;

public static class ExperimentalFeatures {
    public static ExperimentalFeature CodexAppServer { get; } = new(
        "codex-app-server",
        "Codex app-server",
        "Run Codex reviewers and interactive Codex agents over codex app-server instead of the terminal. Needs Codex 0.146.0 or later.",
        AppliesLive: true,
        OnByDefault: true);

    public static ExperimentalFeature CodexMxc { get; } = new(
        "codex-mxc",
        "Use MXC for Codex on Windows",
        "Run new sandboxed Codex chats in separate Microsoft Execution Containers to avoid proxy conflicts. Applies to this profile's app-server sessions only.",
        AppliesLive: true);

    public static ExperimentalFeature LauncherNextWork { get; } = new(
        "launcher-next-work",
        "What to do next in the launcher",
        "Show the server's next-work suggestions under the desktop launcher, as the web dashboard does, and start a session from one. Needs a server with next work turned on.",
        AppliesLive: true,
        DesktopAppOnly: true,
        OnByDefault: false);

    public static ExperimentalFeature ChatMarks { get; } = new(
        "chat-marks",
        "Chat topics and bookmarks",
        "Split a desktop chat into topics and bookmark its messages and text, listed beside the chat. Applies to chats opened after the change.",
        AppliesLive: true,
        DesktopAppOnly: true,
        OnByDefault: false);

    public static ExperimentalFeature SimplifiedSidebar { get; } = new(
        "simplified-sidebar",
        "Simplified session sidebar",
        "Consolidate the session sidebar's top bar and filters into a compact toolbar and view menu, with quieter group headers and session rows.",
        AppliesLive: true,
        DesktopAppOnly: true,
        OnByDefault: false);

    public static ExperimentalFeature UnifiedPullRequestReader { get; } = new(
        "unified-pull-request-reader",
        "Unified pull request reader",
        "Read a pull request's description, reviews, discussions and checks on one page instead of tabs. Turn this off for the tabbed view.",
        AppliesLive: true,
        DesktopAppOnly: true,
        OnByDefault: true);

    public static IReadOnlyList<ExperimentalFeature> All { get; } = [
        CodexAppServer,
        .. OperatingSystem.IsWindows() ? new[] { CodexMxc } : [],
        LauncherNextWork, ChatMarks, SimplifiedSidebar, UnifiedPullRequestReader,
    ];

    /// <summary>Ids are matched exactly, case included.</summary>
    public static ExperimentalFeature? Find(string id) =>
        All.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.Ordinal));
}
