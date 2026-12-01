using RxUnit = System.Reactive.Unit;
using System.Reactive.Linq;
using Capacitor.App.Services.Inbox;
using Capacitor.App.ViewModels.Inbox;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.ViewModels.Inbox;

[NotInParallel("AvaloniaSession")]
public class InboxSettingsViewModelTests {
    static NotificationTypePrefDto Type(string type, bool slackCapable = true, bool slack = false, bool? app = true) =>
        new() { Type = type, DisplayName = type, Description = "d", Enabled = true, AppEnabled = app, SlackEnabled = slack, SlackCapable = slackCapable };

    static InboxRead<NotificationPrefsDto> Prefs(string delivery, bool configured = true, params NotificationTypePrefDto[] types) =>
        new(InboxReadKind.Ready, new() { Types = types, Slack = new() { TenantConfigured = configured, Delivery = delivery } });

    [Test]
    [Arguments("connected", true, "Enabled types arrive as Slack direct messages", false)]
    [Arguments("needs_reconnect", true, "Slack delivery stopped. Reconnect Slack in Chat accounts on the kcap web app to resume", true)]
    [Arguments("not_connected", true, "Connect Slack in Chat accounts on the kcap web app to receive these in Slack", true)]
    [Arguments("not_connected", false, "Ask your admin to set up the Slack notifications app to receive these in Slack.", false)]
    public async Task The_slack_section_says_what_the_server_reports(string delivery, bool configured, string note, bool chatAccounts) =>
        await AvaloniaSession.RunOnUiAsync(async () => {
            var api = new FakeInboxApi { Prefs = Prefs(delivery, configured, Type("pass_received")) };
            using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });

            await Assert.That(settings.SlackNote).IsEqualTo(note);
            await Assert.That(settings.CanOpenChatAccounts).IsEqualTo(chatAccounts);
            await Assert.That(settings.Types.Single().SlackUsable).IsEqualTo(delivery == "connected");
        });

    [Test]
    public async Task Flipping_a_switch_writes_all_three_and_rereads_and_in_app_only_types_never_offer_slack() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received"), Type("cli_update_available", slackCapable: false)) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });
        var reads = api.PrefsReads;

        settings.Types[0].SlackEnabled = true;

        await Assert.That(api.Calls).Contains("pref pass_received True True True");
        await Assert.That(api.PrefsReads).IsEqualTo(reads + 1);
        await Assert.That(settings.Types[1].SlackUsable).IsFalse();
        await Assert.That(settings.Types[1].SlackName).IsEqualTo("Slack: not available for cli_update_available (in-app only)");
    });

    /// <summary>Each switch flips its own channel and sends the other two as they are, as the web app's dialog does.</summary>
    [Test]
    [Arguments("web", "pref pass_received False True False")]
    [Arguments("app", "pref pass_received True False False")]
    [Arguments("slack", "pref pass_received True True True")]
    public async Task Each_switch_writes_only_its_own_channel(string column, string call) => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });
        var row = settings.Types[0];

        switch (column) {
            case "web": row.Enabled = false; break;
            case "app": row.AppEnabled = false; break;
            default:    row.SlackEnabled = true; break;
        }

        await Assert.That(settings.AppOffered).IsTrue();
        await Assert.That(api.Calls.Where(c => c.StartsWith("pref", StringComparison.Ordinal))).IsEquivalentTo([call]);
    });

    /// <summary>A server that predates the App switch sends none: the window offers only Web and Slack, and a write leaves
    /// the App switch out.</summary>
    [Test]
    public async Task A_server_without_the_App_switch_gets_no_App_column_and_no_App_value() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received", app: null)) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });

        settings.Types[0].Enabled = false;

        await Assert.That(settings.AppOffered).IsFalse();
        await Assert.That(settings.Types[0].AppOffered).IsFalse();
        await Assert.That(api.Calls).Contains("pref pass_received False - False");
    });

    [Test]
    public async Task Pass_controls_show_only_where_passes_are_offered_and_write_through() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi {
            Prefs = Prefs("connected", true, Type("pass_received")),
            Controls = new(InboxReadKind.Ready, new() { AgentOptedOut = false, MutedSenders = [new() { UserId = "u9", Name = "Jordan Lee" }] }),
        };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: true, () => { });

        await Assert.That(settings.TellAgent).IsTrue();
        await Assert.That(settings.MutedSenders.Single().Name).IsEqualTo("Jordan Lee");

        settings.TellAgent = false;
        settings.MutedSenders.Single().UnmuteCommand.Execute(null);

        await Assert.That(api.Calls).Contains("opt-out True");
        await Assert.That(api.Calls).Contains("unmute u9");
        await Assert.That(settings.HasMutedSenders).IsFalse();
    });

    [Test]
    public async Task Quick_flips_of_one_type_end_on_the_last_choice_in_order() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });
        var gate = new TaskCompletionSource();
        api.PutGate = gate;

        settings.Types[0].Enabled = false;
        settings.Types[0].SlackEnabled = true;
        settings.Types[0].SlackEnabled = false;
        settings.Types[0].SlackEnabled = true;
        api.PutGate = null;
        gate.SetResult();
        await Task.Yield();

        await Assert.That(api.Calls.Where(c => c.StartsWith("pref", StringComparison.Ordinal)))
            .IsEquivalentTo(["pref pass_received False True False", "pref pass_received False True True"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });

    [Test]
    public async Task A_read_begun_before_a_write_does_not_undo_it() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi {
            Prefs = Prefs("connected", true, Type("pass_received")),
            Controls = new(InboxReadKind.Ready, new() { AgentOptedOut = false }),
        };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: true, () => { });
        var gate = new TaskCompletionSource();
        api.PrefsGate = gate;
        settings.Reload();

        settings.TellAgent = false;
        api.PrefsGate = null;
        gate.SetResult();
        await Task.Yield();

        await Assert.That(settings.TellAgent).IsFalse();
    });

    [Test]
    public async Task Failed_pass_controls_show_an_error_not_defaults() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")), Controls = InboxRead<PassControlsDto>.Failed };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: true, () => { });

        await Assert.That(settings.IsLoaded).IsTrue();
        await Assert.That(settings.PassesLoaded).IsFalse();
        await Assert.That(settings.PassesError).IsEqualTo("Couldn't load your pass settings.");

        api.Controls = new(InboxReadKind.Ready, new() { AgentOptedOut = true });
        await settings.RetryCommand.Execute();
        await Assert.That(settings.PassesLoaded).IsTrue();
        await Assert.That(settings.TellAgent).IsFalse();
    });

    [Test]
    public async Task Quick_tell_agent_toggles_send_in_order_and_end_on_the_last_choice() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")), Controls = new(InboxReadKind.Ready, new() { AgentOptedOut = false }) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: true, () => { });
        var gate = new TaskCompletionSource();
        api.ControlsGate = gate;

        settings.TellAgent = false;
        settings.TellAgent = true;
        settings.TellAgent = false;
        api.ControlsGate = null;
        gate.SetResult();
        await Task.Yield();

        await Assert.That(api.Calls.Where(c => c.StartsWith("opt-out", StringComparison.Ordinal)))
            .IsEquivalentTo(["opt-out True", "opt-out True"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(settings.TellAgent).IsFalse();
    });

    [Test]
    public async Task Switches_keep_the_latest_choices_while_queued_writes_drain() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });
        var row = settings.Types.Single();
        var first = new TaskCompletionSource();
        api.PutGate = first;
        row.Enabled = false;
        row.SlackEnabled = true;

        var second = new TaskCompletionSource();
        api.PutGate = second;
        first.SetResult();
        await Task.Yield();

        await Assert.That(row.Enabled).IsFalse();
        await Assert.That(row.SlackEnabled).IsTrue();
        await Assert.That(api.PrefsReads).IsEqualTo(1);
        api.PutGate = null;
        second.SetResult();
    });

    [Test]
    public async Task An_older_pass_control_answer_landing_last_is_not_shown() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi {
            Prefs = Prefs("connected", true, Type("pass_received")),
            Controls = new(InboxReadKind.Ready, new() { AgentOptedOut = false, MutedSenders = [new() { UserId = "u9", Name = "Jordan Lee" }] }),
        };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: true, () => { });
        var unmuteGate = new TaskCompletionSource();
        api.ControlsGate = unmuteGate;
        settings.MutedSenders.Single().UnmuteCommand.Execute(null);

        var toggleGate = new TaskCompletionSource();
        api.ControlsGate = toggleGate;
        settings.TellAgent = false;
        api.ControlsGate = null;
        toggleGate.SetResult();
        await Task.Yield();
        // The reload after the writes fails, so only the answers decide what the switch shows.
        api.Prefs = InboxRead<NotificationPrefsDto>.Failed;
        unmuteGate.SetResult();
        await Task.Yield();

        await Assert.That(settings.TellAgent).IsFalse();
    });

    [Test]
    public async Task A_failed_re_read_keeps_what_was_shown_and_offers_a_retry() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });

        api.Prefs = InboxRead<NotificationPrefsDto>.Failed;
        settings.Reload();

        await Assert.That(settings.IsLoaded).IsTrue();
        await Assert.That(settings.Types.Single().Type).IsEqualTo("pass_received");
        await Assert.That(settings.RefreshError).IsNotNull();

        api.Prefs = Prefs("connected", true, Type("pass_received"));
        await settings.RetryCommand.Execute();
        await Assert.That(settings.RefreshError).IsNull();
    });

    [Test]
    public async Task A_failed_pass_control_refresh_after_load_offers_a_retry() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = Prefs("connected", true, Type("pass_received")), Controls = new(InboxReadKind.Ready, new() { AgentOptedOut = false }) };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: true, () => { });

        api.Controls = InboxRead<PassControlsDto>.Failed;
        settings.Reload();

        await Assert.That(settings.PassesLoaded).IsTrue();
        await Assert.That(settings.RefreshError).IsEqualTo("Couldn't refresh your pass settings. What's shown may be out of date.");
    });

    [Test]
    public async Task A_failed_first_load_offers_a_retry() => await AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Prefs = InboxRead<NotificationPrefsDto>.Failed };
        using var settings = new InboxSettingsViewModel(api, Observable.Never<RxUnit>(), passesOffered: false, () => { });
        await Assert.That(settings.LoadError).IsEqualTo("Couldn't load your notification preferences.");

        api.Prefs = Prefs("connected", true, Type("pass_received"));
        await settings.RetryCommand.Execute();
        await Assert.That(settings.LoadError).IsNull();
        await Assert.That(settings.IsLoaded).IsTrue();
    });
}
