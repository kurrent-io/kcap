using Capacitor.App.Services;

namespace Capacitor.App.Tests.Unit.Services;

public class AppLinkRouterTests {
    const string Server = "https://acme.kcap.ai";
    const string ServerParam = "server=https%3A%2F%2Facme.kcap.ai";
    const string SessionGuid = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const string SessionId = "0f8fad5bd9cb469fa16570867728950e";

    sealed class Rig {
        public RecordingOpener Browser { get; } = new();
        public List<string> Opened { get; } = [];
        public string? ProfileServer { get; set; } = Server;
        public HashSet<string> HeldSessions { get; } = [];
        public HashSet<string> ServerSessions { get; } = [];
        public HashSet<string> Agents { get; } = [];

        public AppLinkRouter Router => new(Browser, () => ProfileServer,
            id => Record(HeldSessions, $"held:{id}"),
            id => Record(ServerSessions, $"server:{id}"),
            id => Record(Agents, $"agent:{id}"));

        bool Record(HashSet<string> known, string what) {
            var id = what[(what.IndexOf(':') + 1)..];
            if (!known.Contains(id)) return false;
            Opened.Add(what);
            return true;
        }
    }

    [Test]
    public async Task A_link_parses_into_its_kind_id_and_server() {
        var link = AppLink.Parse($"kcap://sessions/{SessionGuid}?{ServerParam}");

        await Assert.That(link).IsNotNull();
        await Assert.That(link!.Kind).IsEqualTo(AppLink.Sessions);
        await Assert.That(link.Id).IsEqualTo(SessionGuid);
        await Assert.That(link.Server.AbsoluteUri).IsEqualTo("https://acme.kcap.ai/");
        await Assert.That(AppLink.Parse($"kcap://work-items/w%201?server=https%3A%2F%2Fhost%2Fbase")!.Id).IsEqualTo("w 1");
    }

    [Test]
    public async Task Anything_but_a_well_formed_link_does_not_parse() {
        foreach (var url in new[] {
                     $"https://acme.kcap.ai/sessions/{SessionId}", $"kcap://teams/t1?{ServerParam}", $"kcap://sessions/?{ServerParam}",
                     $"kcap://sessions/a/b?{ServerParam}", "kcap://sessions/s1",
                     "kcap://sessions/s1?server=file%3A%2F%2F%2Fetc", "kcap://sessions/s1?server=https%3A%2F%2Fhost%2F%3Fx%3D1", "kcap://sessions/s1?server=https%3A%2F%2Fhost%2F%23f", "kcap://sessions/s1?server=not-a-url", "kcap://open", "not a url",
                 })
            await Assert.That(AppLink.Parse(url)).IsNull().Because(url);
    }

    [Test]
    public async Task A_session_the_app_holds_opens_in_the_app() {
        var rig = new Rig();
        rig.HeldSessions.Add(SessionId);

        await Assert.That(rig.Router.Open($"kcap://sessions/{SessionGuid}?{ServerParam}")).IsTrue();

        await Assert.That(rig.Opened).IsEquivalentTo([$"held:{SessionId}"]);
        await Assert.That(rig.Browser.Opened).IsEmpty();
    }

    [Test]
    public async Task A_session_id_the_rails_do_not_hold_opens_from_the_server() {
        var rig = new Rig();
        rig.ServerSessions.Add(SessionId);

        rig.Router.Open($"kcap://sessions/{SessionId}?{ServerParam}");

        await Assert.That(rig.Opened).IsEquivalentTo([$"server:{SessionId}"]);
    }

    /// A slug is never asked of the server as an id: only the web resolves it.
    [Test]
    public async Task A_session_slug_goes_back_to_the_web() {
        var rig = new Rig();
        rig.ServerSessions.Add("happy-blue-otter");

        rig.Router.Open($"kcap://sessions/happy-blue-otter?{ServerParam}");

        await Assert.That(rig.Opened).IsEmpty();
        await Assert.That(rig.Browser.Opened).IsEquivalentTo(["https://acme.kcap.ai/sessions/happy-blue-otter?open=web"]);
    }

    [Test]
    public async Task An_agent_the_app_holds_opens_in_the_app_and_any_other_goes_back_to_the_web() {
        var rig = new Rig();
        rig.Agents.Add("a1");

        rig.Router.Open($"kcap://agents/a1?{ServerParam}");
        rig.Router.Open($"kcap://agents/a2?{ServerParam}");

        await Assert.That(rig.Opened).IsEquivalentTo(["agent:a1"]);
        await Assert.That(rig.Browser.Opened).IsEquivalentTo(["https://acme.kcap.ai/agents/a2?open=web"]);
    }

    [Test]
    public async Task Pages_and_work_items_go_back_to_the_web_with_their_id_as_carried() {
        var rig = new Rig();

        rig.Router.Open("kcap://pages/p%201?server=https%3A%2F%2Fhost%2Fbase");
        rig.Router.Open($"kcap://work-items/w1?{ServerParam}");
        rig.Router.Open($"kcap://agents/a%2Fb?{ServerParam}");

        await Assert.That(rig.Browser.Opened).IsEquivalentTo([
            "https://host/base/pages/p%201?open=web", "https://acme.kcap.ai/work-items/w1?open=web", "https://acme.kcap.ai/agents/a%2Fb?open=web",
        ]);
    }

    [Test]
    public async Task A_link_for_another_server_or_with_no_profile_goes_back_to_the_web() {
        foreach (var profile in new[] { "https://other.kcap.ai", "http://acme.kcap.ai", "https://acme.kcap.ai:8443", "https://acme.kcap.ai/team-b", null }) {
            var rig = new Rig { ProfileServer = profile };
            rig.HeldSessions.Add(SessionId);

            rig.Router.Open($"kcap://sessions/{SessionId}?{ServerParam}");

            await Assert.That(rig.Opened).IsEmpty().Because(profile ?? "no profile");
            await Assert.That(rig.Browser.Opened).IsEquivalentTo([$"https://acme.kcap.ai/sessions/{SessionId}?open=web"]);
        }
    }

    [Test]
    public async Task A_server_under_a_path_matches_its_own_profile() {
        var rig = new Rig { ProfileServer = "https://host/team-a/" };
        rig.HeldSessions.Add(SessionId);

        rig.Router.Open($"kcap://sessions/{SessionId}?server=https%3A%2F%2Fhost%2Fteam-a");

        await Assert.That(rig.Opened).IsEquivalentTo([$"held:{SessionId}"]);
    }

    [Test]
    public async Task A_url_that_is_not_a_link_opens_nothing() {
        var rig = new Rig();

        await Assert.That(rig.Router.Open("kcap://teams/t1")).IsFalse();
        await Assert.That(rig.Browser.Opened).IsEmpty();
    }
}
