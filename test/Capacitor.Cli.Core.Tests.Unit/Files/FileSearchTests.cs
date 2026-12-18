using Capacitor.Cli.Core.Files;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.Files;

public class FileSearchTests {
    static readonly IProcessRunner Runner = new ProcessRunner(TimeProvider.System);

    [Test]
    public async Task Repo_files_rank_by_file_name_before_path_and_shorter_first() {
        string[] paths = ["src/deep/nested/Picker.cs", "src/Picker.cs", "docs/MyPicker.md", "picker/readme.md", "other.txt"];

        await Assert.That(FileSearch.RankRepo(paths, "picker")).IsEquivalentTo(
            ["src/Picker.cs", "src/deep/nested/Picker.cs", "docs/MyPicker.md", "picker/readme.md"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Folder_entries_hide_dotfiles_until_the_part_starts_with_a_dot() {
        string[] names = ["src/", ".git/", ".env", "readme.md"];

        await Assert.That(FileSearch.RankFolder(names, "./", "")).IsEquivalentTo(["./src/", "./readme.md"], CollectionOrdering.Matching);
        await Assert.That(FileSearch.RankFolder(names, "./", ".e")).IsEquivalentTo(["./.env"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_search_ranks_the_repositorys_files_and_leaves_out_ignored_ones() {
        using var repo = GitRepo.Create();
        File.WriteAllText(repo.PathTo(".gitignore"), "build/\n");
        Directory.CreateDirectory(repo.PathTo("src"));
        Directory.CreateDirectory(repo.PathTo("build"));
        File.WriteAllText(repo.PathTo("src", "Picker.cs"), "");
        File.WriteAllText(repo.PathTo("build", "Picker.dll"), "");
        using var home = new TempDir();

        var found = await new FileSearch(Runner, new UserHome(home.Path)).SearchAsync(repo.Path, "pick", outside: false, CancellationToken.None);

        await Assert.That(found).IsEqualTo(new FileSearchResult(["src/Picker.cs"], null));
    }

    [Test]
    [Arguments("~/")]
    [Arguments("/")]
    [Arguments("../")]
    [Arguments("./src/../../")]
    public async Task A_folder_outside_the_agents_is_listed_only_when_allowed(string query) {
        using var home = new TempDir();
        Directory.CreateDirectory(Path.Combine(home.Path, "work", "src"));
        File.WriteAllText(Path.Combine(home.Path, "notes.md"), "");
        var search = new FileSearch(Runner, new UserHome(home.Path));
        var agent = Path.Combine(home.Path, "work");

        var refused = await search.SearchAsync(agent, query, outside: false, CancellationToken.None);
        var listed = await search.SearchAsync(agent, query, outside: true, CancellationToken.None);

        await Assert.That(refused).IsEqualTo(new FileSearchResult([], FileSearchRefusals.Outside));
        await Assert.That(listed.Refusal).IsNull();
        await Assert.That(listed.Paths).IsNotEmpty();
    }

    /// <summary>A link inside the agent's folder reads as inside it until it is followed.</summary>
    [Test]
    [Arguments("./link/")]
    [Arguments("./link/../")]
    public async Task A_folder_reached_through_a_link_out_of_the_agents_is_outside_it(string query) {
        if (OperatingSystem.IsWindows()) return;
        using var home = new TempDir();
        var agent = Directory.CreateDirectory(Path.Combine(home.Path, "work")).FullName;
        var secrets = Directory.CreateDirectory(Path.Combine(home.Path, "secrets", "keys")).FullName;
        File.WriteAllText(Path.Combine(secrets, "id.pem"), "");
        Directory.CreateSymbolicLink(Path.Combine(agent, "link"), secrets);

        var found = await new FileSearch(Runner, new UserHome(home.Path)).SearchAsync(agent, query, outside: false, CancellationToken.None);

        await Assert.That(found).IsEqualTo(new FileSearchResult([], FileSearchRefusals.Outside));
    }

    /// <summary><c>..</c> after a link steps back from where the link leads, so the folder listed is the one judged.</summary>
    [Test]
    public async Task A_folder_reached_back_through_a_link_is_the_one_listed() {
        if (OperatingSystem.IsWindows()) return;
        using var home = new TempDir();
        var agent = Directory.CreateDirectory(Path.Combine(home.Path, "work")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(agent, "deep", "inner")).FullName;
        File.WriteAllText(Path.Combine(home.Path, "secret.txt"), "");
        Directory.CreateSymbolicLink(Path.Combine(agent, "link"), inner);

        var found = await new FileSearch(Runner, new UserHome(home.Path)).SearchAsync(agent, "./link/../../", outside: false, CancellationToken.None);

        await Assert.That(found).IsEqualTo(new FileSearchResult(["./link/../../deep/", "./link/../../link/"], null));
    }

    [Test]
    public async Task A_folder_inside_the_agents_is_listed_for_anyone() {
        using var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, "src"));
        File.WriteAllText(Path.Combine(dir.Path, "src", "a.cs"), "");

        var found = await new FileSearch(Runner, new UserHome(dir.Path)).SearchAsync(dir.Path, "./src/", outside: false, CancellationToken.None);

        await Assert.That(found).IsEqualTo(new FileSearchResult(["./src/a.cs"], null));
    }
}
