using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class DesktopEventPayloadTests {
    /// Every value of every enum, so an undeclared value cannot slip through as <c>other</c>.
    static IEnumerable<ITelemetryEvent> DesktopEvents() => [
        .. Enum.GetValues<AppOpenEntry>().Select(e => new AppOpenedEvent(true, e)),
        .. Enum.GetValues<SessionTab>().SelectMany(t => Enum.GetValues<AgentOpenOrigin>().Select(o => new TabViewedEvent(t, o))),
        .. Enum.GetValues<AgentVendor>().SelectMany(v => Enum.GetValues<AgentEntry>().Select(e =>
            new AgentAttachedEvent(AgentOpenOrigin.Server, true, false, v, e))),
        new TranscriptToolUsedEvent(TranscriptTool.Find, ActionVia.Keyboard, EventResult.Success),
        new TranscriptToolUsedEvent(TranscriptTool.Find, ActionVia.Keyboard, EventResult.Empty),
        new TranscriptToolUsedEvent(TranscriptTool.Bookmark, ActionVia.Button, null),
        new TranscriptToolUsedEvent(TranscriptTool.Bookmark, ActionVia.Menu, null),
        .. Enum.GetValues<SettingId>().Select(s => new SettingsChangedEvent(s, null)),
        .. Enum.GetValues<SettingValue>().Select(v => new SettingsChangedEvent(SettingId.ColorScheme, v)),
        .. Enum.GetValues<TrayActionKind>().Select(a => new TrayActionEvent(a)),
        .. Enum.GetValues<UsageDataState>().SelectMany(s => Enum.GetValues<UsageDataVia>().Select(v => new UsageDataSwitchedEvent(s, v))),
    ];

    [Test]
    public async Task Every_desktop_event_reaches_the_payload_whole() {
        var sent = DesktopEvents().Select(e => new TelemetryEvent(e.Name, e.Properties(), DateTimeOffset.UnixEpoch)).ToList();

        var batch = JsonNode.Parse(PostHogPayload.Build(sent, "phc_test", "device-1", TelemetryCatalog.Current)!)!["batch"]!.AsArray();

        await Assert.That(batch.Count).IsEqualTo(sent.Count);
        var lost = sent.Zip(batch).SelectMany(pair => pair.First.Properties
                .Where(p => pair.Second!["properties"]![p.Key]?.ToJsonString() != p.Value!.ToJsonString())
                .Select(p => $"{pair.First.Name}.{p.Key}={p.Value}"));
        await Assert.That(lost).IsEmpty();
    }
}
