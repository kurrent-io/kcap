using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.Services;
using Capacitor.App.ViewModels;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.ViewModels;

public partial class ChatTabViewModelTests {
    /// <summary>The label comes from the catalog of the daemon the session runs on, which can arrive after
    /// the session does.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_model_label_follows_its_machine_catalog_when_it_arrives_after_the_session() {
        await RunOnUiAsync(async () => {
            using var feeds = new SessionModelFeeds();
            var row = AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "a1", SessionId = "s1", Status = "running", DaemonName = "work-mac", OwnerUserId = "u1", Vendor = "cursor",
                Model = "composer-2.5[fast=true]", RegisteredAt = DateTime.UtcNow,
            });
            using var session = new BehaviorSubject<ChatSessionInfo>(ChatSessionInfo.FromRemote(row, ended: false));
            var time = new FakeTimeProvider();
            var chat = new ChatTabViewModel("a1", AgentOrigin.Remote, session, Observable.Return<string[]?>(null),
                new AcceptingChatInput(), new NoAttachmentUploader(), null, new RecordingOpener(), time,
                new FakePermissionService(), new SessionRuns(time), models: feeds.Catalog);
            try {
                await Assert.That(chat.ModelLabel).IsEqualTo("composer-2.5[fast=true]");

                feeds.Registry.OnNext([SessionModelFeeds.Daemon("work-mac", "u1", "cursor", ("composer-2.5", "Composer 2.5"))]);
                await Assert.That(chat.ModelLabel).IsEqualTo("Composer 2.5 (fast=true)");

                session.OnNext(ChatSessionInfo.FromRemote(row with { Model = "gpt-7" }, ended: false));
                await Assert.That(chat.ModelLabel).IsEqualTo("gpt-7");
            } finally { await chat.TeardownAsync(); }
        });
    }
}
