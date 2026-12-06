using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The hook's capture gate as the daemon tells it at launch. In scope and out of scope are promises about every
/// answer the hook's repository detection could give, so anything that turns on that answer is the hook's to decide.</summary>
[ParallelLimiter<SubprocessLimit>]
public class HookCaptureGateTests {
    [TempHome]       public required TempHome       Home   { get; init; }
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static Profile Scope(
            string[]? allowedPaths = null, string[]? excludedPaths = null, string[]? allowedRepos = null, string[]? excludedRepos = null) =>
        new() { AllowedPaths = allowedPaths ?? [], ExcludedPaths = excludedPaths ?? [], AllowedRepos = allowedRepos ?? [], ExcludedRepos = excludedRepos ?? [] };

    /// <summary>What git says of the checkout's remote, and how often it was asked.</summary>
    sealed class Git(string? origin) {
        public int Asked { get; private set; }

        public CommandRunner Run => (_, arguments, _, _) => {
            Asked++;

            return Task.FromResult(arguments == "remote get-url origin" ? origin : null);
        };
    }

    Task<CaptureVerdict> VerdictAsync(string? cwd, Profile? own, Git git, Profile? active = null) =>
        HookCaptureGate.VerdictAsync(cwd, own, active, Home, Config.Root, git.Run, TimeProvider.System);

    static GitRepo Checkout(string origin) {
        var repo = GitRepo.Create();
        repo.AddRemote(origin);

        return repo;
    }

    [Test]
    public async Task No_lists_is_in_scope_without_asking_git() {
        var git = new Git(null);

        await Assert.That(await VerdictAsync(Home.Path, new Profile(), git)).IsEqualTo(CaptureVerdict.InScope);
        await Assert.That(git.Asked).IsEqualTo(0);
    }

    [Test]
    public async Task A_path_list_that_excludes_elsewhere_is_in_scope() {
        var git = new Git(null);

        await Assert.That(await VerdictAsync(Home.Path, Scope(excludedPaths: ["/nowhere/at/all"]), git)).IsEqualTo(CaptureVerdict.InScope);
        await Assert.That(git.Asked).IsEqualTo(0);
    }

    [Test]
    public async Task A_directory_inside_an_excluded_path_is_out_of_scope() {
        string inside = Home.CreateDir("client-x", "work");

        await Assert.That(await VerdictAsync(inside, Scope(excludedPaths: ["~/client-x"]), new Git(null))).IsEqualTo(CaptureVerdict.OutOfScope);
    }

    [Test]
    public async Task An_allowed_path_admits_what_is_inside_it_and_nothing_else() {
        string inside = Home.CreateDir("dev", "widgets");
        var scope  = Scope(allowedPaths: ["~/dev"]);

        await Assert.That(await VerdictAsync(inside, scope, new Git(null))).IsEqualTo(CaptureVerdict.InScope);
        await Assert.That(await VerdictAsync(Home.Path, scope, new Git(null))).IsEqualTo(CaptureVerdict.OutOfScope);
    }

    /// <summary>The hook matches a deny list against the keys the checkout's config gives too, so a hit there needs no git.</summary>
    [Test]
    public async Task A_deny_list_naming_the_checkouts_repository_is_out_of_scope_without_asking_git() {
        using var repo = Checkout("git@github.com:acme/widgets.git");
        var git = new Git("git@github.com:acme/widgets.git");

        await Assert.That(await VerdictAsync(repo.Path, Scope(excludedRepos: ["acme/widgets"]), git)).IsEqualTo(CaptureVerdict.OutOfScope);
        await Assert.That(git.Asked).IsEqualTo(0);
    }

    [Test]
    public async Task A_deny_list_naming_no_key_the_hook_could_detect_is_in_scope() {
        using var repo = Checkout("git@github.com:acme/widgets.git");

        await Assert.That(await VerdictAsync(repo.Path, Scope(excludedRepos: ["acme/secrets"]), new Git("git@github.com:acme/widgets.git")))
            .IsEqualTo(CaptureVerdict.InScope);
    }

    /// <summary>A remote git rewrites, through <c>insteadOf</c> say, is what the hook's detection reports when its git
    /// answers, and the config's when it doesn't.</summary>
    [Test]
    public async Task A_deny_list_naming_only_what_git_reports_is_left_to_the_hook() {
        using var repo = Checkout("git@github.com:acme/widgets.git");

        await Assert.That(await VerdictAsync(repo.Path, Scope(excludedRepos: ["acme/secrets"]), new Git("git@github.com:acme/secrets.git")))
            .IsEqualTo(CaptureVerdict.LeftToHook);
    }

    /// <summary>The hook's detection answers from its cache for an hour, whatever the remote is now.</summary>
    [Test]
    public async Task A_deny_list_naming_what_the_hooks_cache_holds_is_left_to_the_hook() {
        using var repo = Checkout("git@github.com:acme/widgets.git");
        await RepositoryDetection.DetectRepositoryAsync(
            new GitProviderRouter(), Config.Root, repo.Path, TimeProvider.System, detectPullRequest: false,
            run: (_, arguments, _, _) => Task.FromResult<string?>(arguments switch {
                "remote get-url origin" => "git@github.com:acme/old-name.git",
                "branch --show-current" => "main",
                _                       => null,
            }));

        await Assert.That(await VerdictAsync(repo.Path, Scope(excludedRepos: ["acme/old-name"]), new Git("git@github.com:acme/widgets.git")))
            .IsEqualTo(CaptureVerdict.LeftToHook);
    }

    /// <summary>No remote from git in a checkout may be no origin, or a git that failed where the hook's won't.</summary>
    [Test]
    public async Task A_deny_list_with_no_remote_from_git_is_left_to_the_hook() {
        using var repo = GitRepo.Create();

        await Assert.That(await VerdictAsync(repo.Path, Scope(excludedRepos: ["acme/secrets"]), new Git(null))).IsEqualTo(CaptureVerdict.LeftToHook);
    }

    [Test]
    public async Task A_deny_list_outside_any_checkout_is_in_scope() {
        await Assert.That(await VerdictAsync(Home.Path, Scope(excludedRepos: ["acme/secrets"]), new Git(null))).IsEqualTo(CaptureVerdict.InScope);
    }

    /// <summary>The session-start body names no repository, so the hook's allowlist matches the key the config gives
    /// whatever its detection finds.</summary>
    [Test]
    public async Task An_allowlist_naming_the_checkouts_repository_is_in_scope_without_asking_git() {
        using var repo = Checkout("git@github.com:acme/widgets.git");
        var git = new Git("git@github.com:acme/other.git");

        await Assert.That(await VerdictAsync(repo.Path, Scope(allowedRepos: ["acme/widgets"]), git)).IsEqualTo(CaptureVerdict.InScope);
        await Assert.That(git.Asked).IsEqualTo(0);
    }

    [Test]
    public async Task An_allowlist_naming_only_what_git_reports_is_left_to_the_hook() {
        using var repo = Checkout("gh:acme/widgets");

        await Assert.That(await VerdictAsync(repo.Path, Scope(allowedRepos: ["acme/widgets"]), new Git("git@github.com:acme/widgets.git")))
            .IsEqualTo(CaptureVerdict.LeftToHook);
    }

    [Test]
    public async Task An_allowlist_naming_nothing_the_hook_could_detect_is_out_of_scope() {
        using var repo = Checkout("git@github.com:acme/widgets.git");

        await Assert.That(await VerdictAsync(repo.Path, Scope(allowedRepos: ["acme/other"]), new Git("git@github.com:acme/widgets.git")))
            .IsEqualTo(CaptureVerdict.OutOfScope);
    }

    [Test]
    public async Task An_allowlist_with_no_remote_from_git_is_left_to_the_hook() {
        using var repo = Checkout("git@github.com:acme/widgets.git");

        await Assert.That(await VerdictAsync(repo.Path, Scope(allowedRepos: ["acme/other"]), new Git(null))).IsEqualTo(CaptureVerdict.LeftToHook);
    }

    /// <summary>The hook reads the active profile; the daemon's own binds what it records too.</summary>
    [Test]
    public async Task Either_profile_puts_a_directory_out_of_scope() {
        string inside = Home.CreateDir("client-x");
        var scope  = Scope(excludedPaths: ["~/client-x"]);

        await Assert.That(await VerdictAsync(inside, scope, new Git(null), active: new Profile())).IsEqualTo(CaptureVerdict.OutOfScope);
        await Assert.That(await VerdictAsync(inside, new Profile(), new Git(null), active: scope)).IsEqualTo(CaptureVerdict.OutOfScope);
    }

    [Test]
    public async Task One_profile_left_to_the_hook_leaves_the_launch_to_it() {
        using var repo = GitRepo.Create();

        await Assert.That(await VerdictAsync(repo.Path, Scope(excludedPaths: ["/nowhere/at/all"]), new Git(null), active: Scope(excludedRepos: ["acme/secrets"])))
            .IsEqualTo(CaptureVerdict.LeftToHook);
    }

    [Test]
    public async Task No_directory_under_a_scope_is_left_to_the_hook() {
        await Assert.That(await VerdictAsync(null, Scope(excludedPaths: ["/nowhere/at/all"]), new Git(null))).IsEqualTo(CaptureVerdict.LeftToHook);
    }
}
