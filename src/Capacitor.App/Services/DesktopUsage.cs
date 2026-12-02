using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.App.Services;

/// The desktop app's usage events, one method each. Every event is flushed as it is captured, since the app
/// otherwise ships only at shutdown, and no method throws.
public sealed class DesktopUsage(CliTelemetry telemetry) {
    /// Sends nothing: for a caller built without the app's facade.
    public static DesktopUsage Off { get; } = new(CliTelemetry.Disabled(TimeProvider.System));

    public void AppOpened(bool isColdStart, AppOpenEntry entry) => Send(() => new AppOpenedEvent(isColdStart, entry));

    public void TabViewed(SessionTab tab, AgentOpenOrigin origin) => Send(() => new TabViewedEvent(tab, origin));

    /// <paramref name="row"/> is read inside the guard, so a failed lookup costs the event and nothing else.
    public void AgentAttached(AgentOrigin lane, Func<AgentRow?> row, AgentEntry entry) => Send(() => {
        var listed = row();
        return new AgentAttachedEvent(OriginOf(lane), listed?.OwnerIsViewer, listed?.IsEndedSession != true,
            AgentVendorIds.FromId(listed?.Vendor), entry);
    });

    public void FindClosed(bool matched) =>
        Send(() => new TranscriptToolUsedEvent(TranscriptTool.Find, ActionVia.Keyboard, matched ? EventResult.Success : EventResult.Empty));

    public void BookmarkAdded(ActionVia via) => Send(() => new TranscriptToolUsedEvent(TranscriptTool.Bookmark, via, null));

    public void SettingChanged(SettingId setting, SettingValue? value = null) => Send(() => new SettingsChangedEvent(setting, value));

    public void SettingChanged(SettingId setting, bool on) => SettingChanged(setting, SettingValues.Of(on));

    public void TrayAction(TrayActionKind action) => Send(() => new TrayActionEvent(action));

    /// A pending agent is a local one still starting.
    public static AgentOpenOrigin OriginOf(AgentOrigin lane) => lane switch {
        AgentOrigin.Remote => AgentOpenOrigin.OtherMachine,
        AgentOrigin.Server => AgentOpenOrigin.Server,
        _                  => AgentOpenOrigin.ThisMachine,
    };

    void Send(Func<ITelemetryEvent?> build) {
        try {
            if (build() is { } e) telemetry.CaptureNow(e);
        } catch { /* ignored */ }
    }
}
