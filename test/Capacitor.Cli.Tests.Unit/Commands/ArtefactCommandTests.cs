using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Tests.Unit.Commands;

[NotInParallel]
public class ArtefactCommandTests {
    [TempDir] public required TempDir Tmp { get; init; }

    string Page() => Tmp.CreateFile("plan.html", "<h1>plan</h1>");

    [Test]
    public async Task An_update_without_an_id_is_a_usage_error_not_a_new_artefact() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["artefact", "publish", Page(), "--update"]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEmpty();
        await Assert.That(console.GetCapturedError()).Contains("--update needs a value");
    }

    [Test]
    public async Task An_update_with_an_id_publishes_a_version_of_that_artefact() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["artefact", "publish", Page(), "--update", "a1", "--session", "01234567-89ab-cdef-0123-456789abcdef"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(api.Calls).IsEquivalentTo(new[] { "version:a1" });
        await Assert.That(console.GetCapturedOutput().ReplaceLineEndings("\n").Trim()).IsEqualTo("Plan published (v1)\nhttps://kcap.test/artefacts/a1");
        await Assert.That(console.GetCapturedError().Trim()).IsEqualTo("Object key: page:a1");
        await Assert.That(api.VersionSources).IsEquivalentTo(new[] { "0123456789abcdef0123456789abcdef" });
    }

    [Test]
    public async Task A_publish_carries_its_kind_and_every_work_item_and_names_those_not_linked() {
        var api = new RecordingArtefactsApi { NotLinked = ["PROJ-9"] };

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "publish", Page(), "--kind", "adr", "--work-item", "PROJ-1", "--work-item", "PROJ-9"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(api.Published!.Kind).IsEqualTo("adr");
        await Assert.That(api.Published.WorkItems).IsEquivalentTo(["PROJ-1", "PROJ-9"]);
        await Assert.That(console.GetCapturedError()).Contains("Not linked (no such work item you can see, or more than one): PROJ-9");
    }

    [Test]
    public async Task An_update_changes_the_kind_but_links_no_work_items() {
        var api = new RecordingArtefactsApi();

        using (ConsoleOutput.StartFullCapture()) {
            await Assert.That(await new ArtefactCommand(api).HandleAsync(["page", "publish", Page(), "--update", "a1", "--kind", "report"])).IsEqualTo(0);
            await Assert.That(api.VersionKind).IsEqualTo("report");
        }

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "publish", Page(), "--update", "a1", "--work-item", "PROJ-1"]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEquivalentTo(["version:a1"]);
        await Assert.That(console.GetCapturedError()).Contains("--update cannot link work items");
    }

    [Test]
    [Arguments(new[] { "--description", "Final" }, "Final")]
    [Arguments(new string[0], null)]
    public async Task An_update_carries_only_the_description_it_names(string[] flags, string? expected) {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "publish", Page(), "--update", "a1", .. flags]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(api.Calls).IsEquivalentTo(["version:a1"]);
        await Assert.That(api.VersionDescription).IsEqualTo(expected);
    }

    [Test]
    public async Task An_update_naming_a_title_is_refused_and_says_what_it_may_change() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "publish", Page(), "--update", "a1", "--title", "New"]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEmpty();
        await Assert.That(console.GetCapturedError()).Contains("may change --description, --kind and --session");
    }

    [Test]
    [Arguments("--visibility", "org")]
    [Arguments("--to", "team:platform")]
    public async Task A_publish_naming_an_audience_is_refused_and_says_where_sharing_went(string flag, string value) {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "publish", Page(), flag, value]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEmpty();
        await Assert.That(console.GetCapturedError()).Contains(ArtefactCommand.ShareSeparatelyMessage);
    }

    [Test]
    public async Task Page_share_points_at_the_sharing_commands_and_changes_nothing() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "share", "a1", "--visibility", "org"]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEmpty();
        await Assert.That(console.GetCapturedError()).Contains(ArtefactCommand.ShareSeparatelyMessage);
    }

    static readonly SharingAudienceDto Ada  = new("user:7", "Ada", "user", null, null, false);
    static readonly SharingRelationDto View = new("viewer", "Can view");

    static ArtefactDto Listed(string id, bool mine, List<SharedGrantDto>? shared, string visibility = "see shared_with", string? key = "") =>
        new(id, "Plan", "u1", visibility, 1, new DateTimeOffset(2026, 9, 16, 10, 0, 0, TimeSpan.Zero), mine,
            key == "" ? "page:" + id : key, shared, $"https://kcap.test/pages/{id}");

    [Test]
    public async Task The_listing_shows_who_each_page_is_shared_with() {
        var lines = ArtefactCommand.ListLines([
            Listed("p1", mine: true, [new(Ada, View)]),
            Listed("p2", mine: true, [new(Ada, View), new(new("team:platform", "Platform", "team", null, null, false), View)]),
            Listed("p3", mine: false, null, visibility: "org", key: null)
        ]).ToList();

        await Assert.That(lines[0]).IsEqualTo("PAGE  VERSION UPDATED     SHARED WITH                          OBJECT KEY  TITLE");
        await Assert.That(lines[1]).IsEqualTo("p1    v1      2026-09-16  Ada (Can view)                       page:p1     Plan");
        await Assert.That(lines[2]).IsEqualTo("p2    v1      2026-09-16  Ada (Can view), Platform (Can view)  page:p2     Plan");
        await Assert.That(lines[3]).IsEqualTo("p3    v1      2026-09-16  org                                  -           Plan");
    }

    [Test]
    public async Task A_flag_the_command_does_not_read_is_a_usage_error() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["artefact", "delete", "a1", "--title", "New"]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEmpty();
        await Assert.That(console.GetCapturedError()).Contains("--title is not a flag of this command");
    }

    [Test]
    public async Task Get_prints_a_shared_pages_text_to_stdout_and_says_whose_words_they_are() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "get", "https://kcap.test/pages/a1"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(api.Calls).IsEquivalentTo(new[] { "read:a1@latest" });
        await Assert.That(console.GetCapturedOutput().Trim()).IsEqualTo("Shared plan");
        await Assert.That(console.GetCapturedError()).Contains("Written by u2");
    }

    [Test]
    public async Task Html_ahead_of_the_id_is_a_switch_and_leaves_the_id_alone() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "get", "--html", "a1", "--version", "3"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(api.Calls).IsEquivalentTo(new[] { "read:a1@3" });
        await Assert.That(console.GetCapturedOutput().Trim()).IsEqualTo(RecordingArtefactsApi.SharedHtml);
    }

    [Test]
    public async Task Get_of_a_page_the_profile_may_not_open_fails() {
        var api = new RecordingArtefactsApi();

        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "get", "hidden"]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(console.GetCapturedOutput()).IsEmpty();
        await Assert.That(console.GetCapturedError()).Contains("not visible to this profile");
    }

    [Test]
    public async Task A_terminal_is_shown_a_pages_control_characters_rather_than_sent_them() =>
        await Assert.That(ArtefactCommand.ForTerminal("ok\e[2Jcleared\r\nnext\tcell"))
                    .IsEqualTo("ok\\u001b[2Jcleared\\u000d\nnext\tcell");

    static PageSearchHitDto Hit(string id, string title, string excerpt = "", string? name = "Ada Lovelace",
                                bool mine = false) =>
        new(id, title, "github:42", name, "org", 2, new DateTimeOffset(2026, 9, 16, 10, 0, 0, TimeSpan.Zero),
            mine, $"https://kcap.test/pages/{id}", excerpt, "page:" + id, "body");

    static async Task<(int Exit, string Out, string Err)> SearchAsync(RecordingArtefactsApi api, params string[] args) {
        using var console = ConsoleOutput.StartFullCapture();
        var exit = await new ArtefactCommand(api).HandleAsync(["page", "search", .. args]);

        return (exit, console.GetCapturedOutput(), console.GetCapturedError());
    }

    [Test]
    public async Task Search_prints_the_list_table_with_an_author_column_and_excerpt_lines() {
        var api = new RecordingArtefactsApi {
            SearchResult = new ArtefactSearchResult.Found([
                Hit("p1", "Ferry timetable", excerpt: "harbour departures", mine: true),
                Hit("p2", "Harbour schedule", name: "Grace Hopper"),
                Hit("p3", "Untitled", name: null)
            ])
        };

        var (exit, output, _) = await SearchAsync(api, "ferry");

        var lines = output.TrimEnd().Split(Environment.NewLine);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(lines).Count().IsEqualTo(5);
        await Assert.That(lines[0]).IsEqualTo("PAGE  VERSION UPDATED     AUTHOR        OBJECT KEY  TITLE");
        await Assert.That(lines[1]).IsEqualTo("p1    v2      2026-09-16  you           page:p1     Ferry timetable");
        await Assert.That(lines[2]).IsEqualTo("    harbour departures");
        await Assert.That(lines[3]).IsEqualTo("p2    v2      2026-09-16  Grace Hopper  page:p2     Harbour schedule");
        await Assert.That(lines[4]).IsEqualTo("p3    v2      2026-09-16  github:42     page:p3     Untitled");
    }

    /// <summary>Titles and excerpts of another person's page reach stdout as they are, so stderr carries
    /// the same warning `page get` gives for a page the caller does not own.</summary>
    [Test]
    public async Task Search_warns_on_stderr_only_when_a_hit_is_someone_elses() {
        var mine   = new RecordingArtefactsApi { SearchResult = new ArtefactSearchResult.Found([Hit("p1", "Mine", mine: true)]) };
        var shared = new RecordingArtefactsApi {
            SearchResult = new ArtefactSearchResult.Found([Hit("p1", "Mine", mine: true), Hit("p2", "Theirs")])
        };

        var (_, _, quiet) = await SearchAsync(mine, "ferry");
        var (_, output, warned) = await SearchAsync(shared, "ferry");

        await Assert.That(quiet).IsEmpty();
        await Assert.That(warned.Trim()).IsEqualTo(ArtefactCommand.SearchUntrustedNotice);
        await Assert.That(output).DoesNotContain(ArtefactCommand.SearchUntrustedNotice);
    }

    [Test]
    public async Task Search_neutralises_control_characters_in_author_text() {
        var api = new RecordingArtefactsApi {
            SearchResult = new ArtefactSearchResult.Found([Hit("p1", "Q3\e[31m", excerpt: "a\nb", name: "Eve\r\nRoot")])
        };

        var (_, output, _) = await SearchAsync(api, "q3");

        await Assert.That(output).DoesNotContain("\e");
        await Assert.That(output).Contains("a b");
        await Assert.That(output).Contains("Eve Root");
        await Assert.That(output.TrimEnd().Split(Environment.NewLine)).Count().IsEqualTo(3);
    }

    [Test]
    public async Task Search_joins_positionals_takes_option_like_words_after_a_double_dash_and_passes_the_limit() {
        var api = new RecordingArtefactsApi();

        await SearchAsync(api, "ferry", "timetable", "--limit", "5");
        await SearchAsync(api, "ferry");
        await SearchAsync(api, "--limit", "3", "--", "--force", "push");

        await Assert.That(api.Calls).IsEquivalentTo(new[] { "search:ferry timetable:5", "search:ferry:20", "search:--force push:3" });
    }

    [Test]
    public async Task Search_with_no_hits_says_so_and_exits_0() {
        var (exit, output, _) = await SearchAsync(new RecordingArtefactsApi(), "ferry");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output.Trim()).IsEqualTo("No pages match \"ferry\".");
    }

    [Test]
    public async Task Search_against_an_older_server_exits_1() {
        var api = new RecordingArtefactsApi { SearchResult = new ArtefactSearchResult.ServerTooOld() };

        var (exit, output, error) = await SearchAsync(api, "ferry");

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(output).IsEmpty();
        await Assert.That(error.Trim()).IsEqualTo("This server does not support page search yet; it needs a newer kcap server.");
    }

    [Test]
    [Arguments("")]
    [Arguments("--limit 5")]
    [Arguments("ferry --limit many")]
    public async Task Search_without_a_query_or_with_a_bad_limit_is_a_usage_error(string args) {
        var api = new RecordingArtefactsApi();

        var (exit, _, error) = await SearchAsync(api, args.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(api.Calls).IsEmpty();
        await Assert.That(error).Contains("kcap page search");
    }

    sealed class RecordingArtefactsApi : IArtefactsApi {
        public const string SharedHtml = "<h1>Shared plan</h1><script>steal()</script>";

        public List<string> Calls { get; } = [];

        public List<string>? NotLinked { get; init; }

        ArtefactWriteResult Written(string id) =>
            new ArtefactWriteResult.Written(new(
                new(id, "Plan", "u1", "none", 1, DateTimeOffset.UnixEpoch, true, "page:" + id, null, $"https://kcap.test/artefacts/{id}"), NotLinked));

        public PublishArtefactBody? Published { get; private set; }

        public Task<ArtefactWriteResult> PublishAsync(PublishArtefactBody body, CancellationToken ct = default) {
            Calls.Add("publish");
            Published = body;
            return Task.FromResult(Written("new"));
        }

        public List<string>? VersionSources { get; private set; }
        public string?       VersionKind    { get; private set; }

        public string? VersionDescription { get; private set; }

        public Task<ArtefactWriteResult> PublishVersionAsync(string artefactId, string html, List<string>? sources, string? kind = null,
                                                             string? description = null, CancellationToken ct = default) {
            Calls.Add($"version:{artefactId}");
            VersionSources = sources;
            VersionKind    = kind;

            VersionDescription = description;
            return Task.FromResult(Written(artefactId));
        }

        public Task<ArtefactWriteResult> DeleteAsync(string artefactId, CancellationToken ct = default) {
            Calls.Add($"delete:{artefactId}");
            return Task.FromResult<ArtefactWriteResult>(new ArtefactWriteResult.Gone());
        }

        public Task<List<ArtefactDto>> ListAsync(CancellationToken ct = default) {
            Calls.Add("list");
            return Task.FromResult(new List<ArtefactDto>());
        }

        public ArtefactSearchResult SearchResult { get; init; } = new ArtefactSearchResult.Found([]);

        public Task<ArtefactSearchResult> SearchAsync(string query, int limit, CancellationToken ct = default) {
            Calls.Add($"search:{query}:{limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            return Task.FromResult(SearchResult);
        }

        public Task<ArtefactReadResult> ReadAsync(string artefactId, int? version, CancellationToken ct = default) {
            Calls.Add($"read:{artefactId}@{(version is { } v ? v.ToString(System.Globalization.CultureInfo.InvariantCulture) : "latest")}");

            return Task.FromResult<ArtefactReadResult>(artefactId == "hidden"
                ? new ArtefactReadResult.NotFound()
                : new ArtefactReadResult.Read(
                    new(artefactId, "Plan", "u2", "org", 3, DateTimeOffset.UnixEpoch, false, null, null, $"https://kcap.test/pages/{artefactId}"),
                    version ?? 3, SharedHtml));
        }
    }
}
