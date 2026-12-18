using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// `plugin install/remove --kiro` wires Kiro Crew when it is present: a hook script where Crew imports
/// hooks, and kcap's skills where Crew reads skills. The kcap agent is pre-seeded, so no install here
/// needs kiro-cli to clone it.
/// </summary>
public class PluginCommandKiroCrewTests {
    [TempHome] public required TempHome Home   { get; init; }
    [TempDir]  public required TempDir  BinDir { get; init; }

    PluginEnvironment Env() {
        var binaries = TestBinaries.Searching(BinDir, "kcap");

        return new PluginEnvironment(
            Home:              new(Home.Path),
            Profiles:          new ProfileConfig(),
            ResolvePluginPath: RepoTree.KcapDir,
            Stdout:            TextWriter.Null,
            Stderr:            TextWriter.Null
        ) {
            Harnesses            = TestHarnesses.Under(new(Home.Path), binaries),
            Binaries             = binaries,
            ResolveMcpBinaryPath = () => BinDir.PathTo("kcap")
        };
    }

    void SeedAgent(PluginEnvironment env) {
        Home.CreateFile([".kiro", "agents", "kcap.json"], """{"name":"kcap","hooks":{}}""");
        KiroHooksInstaller.WriteMarker(env.Harnesses.Of<KiroHarness>().Paths.KcapAgentJson, "kiro_default");
    }

    /// <summary>No kiro-cli and no kcap agent, with Crew's app installed but never launched when asked for.</summary>
    PluginEnvironment CrewOnlyEnv(bool appInstalled, TextWriter? stderr = null, params string[] onPath) {
        var binaries = TestBinaries.Searching(BinDir, ["kcap", .. onPath]);
        if (appInstalled) Home.CreateDir("Applications", "KiroCrew.app");

        return Env() with {
            Binaries  = binaries,
            Stderr    = stderr ?? TextWriter.Null,
            Harnesses = HarnessRegistry.Over(binaries, DesktopAppProbe.Searching(Home.PathTo("Applications")),
                KiroHarness.Over(new KiroPaths(new(Home.Path), null)))
        };
    }

    static Task<int> Run(PluginEnvironment env, params string[] args) =>
        new PluginCommand(env, workdir: new WorkingDirectory(AppContext.BaseDirectory)).HandleAsync(args);

    [Test]
    public async Task Install_with_crew_present_writes_the_hook_and_the_crew_skills() {
        if (OperatingSystem.IsWindows()) return;

        var env  = Env();
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        SeedAgent(env);
        Home.CreateDir(".kiro", "crew");

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(0);

        await Assert.That(KiroCrewHookInstaller.IsInstalled(crew.SpawnHookScript)).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(crew.SpawnHookScript)).Contains(BinDir.Path);
        foreach (var name in AgentsSkillsInstaller.SourceNames)
            await Assert.That(AgentsSkillsInstaller.HasSkill(crew.SkillsDir, name)).IsTrue().Because($"kcap-{name} should reach Crew");
    }

    [Test]
    public async Task Install_without_crew_touches_nothing_of_crews() {
        var env  = Env();
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        SeedAgent(env);

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(0);

        await Assert.That(Directory.Exists(crew.HooksDir)).IsFalse();
        await Assert.That(Directory.Exists(crew.Root)).IsFalse();
    }

    /// <summary>Crew is often installed after kcap; the npm-upgrade refresh is what reaches it.</summary>
    [Test]
    public async Task Refresh_wires_a_crew_installed_after_kiro() {
        if (OperatingSystem.IsWindows()) return;

        var env  = Env();
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        SeedAgent(env);
        await Run(env, "plugin", "install", "--kiro");
        Home.CreateDir(".kiro", "crew");

        await Assert.That(await Run(env, "plugin", "install", "--kiro", "--if-installed")).IsEqualTo(0);

        await Assert.That(KiroCrewHookInstaller.IsInstalled(crew.SpawnHookScript)).IsTrue();
        await Assert.That(AgentsSkillsInstaller.IsInstalled(crew.SkillsDir)).IsTrue();
    }

    [Test]
    public async Task Refresh_does_not_give_crew_skills_the_user_removed_from_kiro() {
        if (OperatingSystem.IsWindows()) return;

        var env  = Env();
        var kiro = env.Harnesses.Of<KiroHarness>();
        SeedAgent(env);
        Home.CreateDir(".kiro", "crew");

        await Assert.That(await Run(env, "plugin", "install", "--kiro", "--if-installed")).IsEqualTo(0);

        await Assert.That(AgentsSkillsInstaller.IsInstalled(kiro.Paths.SkillsDir)).IsFalse();
        await Assert.That(Directory.Exists(kiro.Crew.SkillsDir)).IsFalse();
    }

    [Test]
    public async Task Remove_deletes_the_hook_and_the_crew_skills() {
        if (OperatingSystem.IsWindows()) return;

        var env  = Env();
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        SeedAgent(env);
        Home.CreateDir(".kiro", "crew");
        await Run(env, "plugin", "install", "--kiro");

        await Assert.That(await Run(env, "plugin", "remove", "--kiro")).IsEqualTo(0);

        await Assert.That(File.Exists(crew.SpawnHookScript)).IsFalse();
        foreach (var name in AgentsSkillsInstaller.SourceNames)
            await Assert.That(AgentsSkillsInstaller.HasSkill(crew.SkillsDir, name)).IsFalse();
    }

    /// <summary>The npm upgrade runs this refresh; it must not bring back what the user deleted.</summary>
    [Test]
    public async Task Refresh_keeps_a_deleted_hook_and_deleted_skills_deleted() {
        if (OperatingSystem.IsWindows()) return;

        var env  = Env();
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        SeedAgent(env);
        Home.CreateDir(".kiro", "crew");
        await Run(env, "plugin", "install", "--kiro");

        File.Delete(crew.SpawnHookScript);
        AgentsSkillsInstaller.Remove(crew.SkillsDir);

        await Assert.That(await Run(env, "plugin", "install", "--kiro", "--if-installed")).IsEqualTo(0);

        await Assert.That(File.Exists(crew.SpawnHookScript)).IsFalse();
        await Assert.That(AgentsSkillsInstaller.IsInstalled(crew.SkillsDir)).IsFalse();
    }

    [Test]
    public async Task Install_leaves_a_users_own_hook_of_the_same_name() {
        if (OperatingSystem.IsWindows()) return;

        var env  = Env();
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        SeedAgent(env);
        Home.CreateDir(".kiro", "crew");
        Home.CreateFile([".kiro", "hooks", "kcap-spawn.sh"], "#!/bin/sh\necho mine\n");

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(0);
        await Assert.That(await Run(env, "plugin", "remove", "--kiro")).IsEqualTo(0);

        await Assert.That(await File.ReadAllTextAsync(crew.SpawnHookScript)).IsEqualTo("#!/bin/sh\necho mine\n");
    }

    [Test]
    public async Task Install_before_crews_first_launch_wires_it_and_succeeds_without_kiro_cli() {
        if (OperatingSystem.IsWindows()) return;

        var stderr = new StringWriter();
        var env    = CrewOnlyEnv(appInstalled: true, stderr);
        var crew   = env.Harnesses.Of<KiroHarness>().Crew;

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(0);

        await Assert.That(KiroCrewHookInstaller.IsInstalled(crew.SpawnHookScript)).IsTrue();
        await Assert.That(AgentsSkillsInstaller.IsInstalled(crew.SkillsDir)).IsTrue();
        await Assert.That(env.Harnesses.IsWired(HarnessId.Kiro)).IsTrue();
        await Assert.That(stderr.ToString()).DoesNotContain("Warning");
    }

    [Test]
    public async Task Install_with_neither_kiro_cli_nor_crew_still_fails() {
        var env = CrewOnlyEnv(appInstalled: false);

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(1);
        await Assert.That(Directory.Exists(env.Harnesses.Of<KiroHarness>().Crew.Root)).IsFalse();
    }

    /// <summary>The hook names the directory kcap was installed in, so an upgrade that moves kcap must rewrite it.</summary>
    [Test]
    public async Task Refresh_updates_the_crew_hook_on_a_machine_without_kiro_cli() {
        if (OperatingSystem.IsWindows()) return;

        var env  = CrewOnlyEnv(appInstalled: true);
        var crew = env.Harnesses.Of<KiroHarness>().Crew;
        KiroCrewHookInstaller.Install(crew.SpawnHookScript, "/old/kcap");

        await Assert.That(await Run(env, "plugin", "install", "--kiro", "--if-installed", "--strict-refresh")).IsEqualTo(0);

        await Assert.That(await File.ReadAllTextAsync(crew.SpawnHookScript)).Contains(BinDir.Path);
    }

    /// <summary>kcap's agent becomes the user's default Kiro agent, which only an install they ran may do.</summary>
    [Test]
    public async Task Refresh_of_a_crew_only_install_does_not_set_up_a_kiro_cli_added_since() {
        if (OperatingSystem.IsWindows()) return;

        var stderr = new StringWriter();
        var env    = CrewOnlyEnv(appInstalled: true, stderr, "kiro-cli");
        var kiro   = env.Harnesses.Of<KiroHarness>();
        KiroCrewHookInstaller.Install(kiro.Crew.SpawnHookScript, "/old/kcap");

        await Assert.That(await Run(env, "plugin", "install", "--kiro", "--if-installed", "--strict-refresh")).IsEqualTo(0);

        await Assert.That(File.Exists(kiro.Paths.KcapAgentJson)).IsFalse();
        await Assert.That(stderr.ToString()).IsEmpty();
        await Assert.That(env.Harnesses.IsWired(HarnessId.Kiro)).IsFalse();
    }

    /// <summary>A signed-out kiro-cli refuses every <c>agent</c> command, so the install names the sign-in and
    /// repeats what kiro-cli said.</summary>
    [Test]
    public async Task Install_with_kiro_cli_signed_out_says_to_sign_in() {
        var stderr = new StringWriter();
        var env    = CrewOnlyEnv(appInstalled: false, stderr, "kiro-cli");

        const string refusal = "error: You are not logged in, please log in with kiro-cli login";
        await File.WriteAllTextAsync(env.Binaries.Resolve("kiro-cli")!, OperatingSystem.IsWindows()
            ? $"@echo off\r\necho {refusal} 1>&2\r\nexit /b 1\r\n"
            : $"#!/bin/sh\necho '{refusal}' >&2\nexit 1\n");

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(1);

        await Assert.That(stderr.ToString()).Contains(refusal);
        await Assert.That(stderr.ToString()).Contains("run `kiro-cli login`, then `kcap plugin install --kiro`");
    }

    /// <summary>kiro-cli opens the agent it creates in an editor and fails when that editor cannot start, so the one
    /// kcap names must exist on every platform.</summary>
    [Test]
    public async Task Install_sets_up_kiro_cli_with_an_editor_this_platform_can_start() {
        var env   = CrewOnlyEnv(appInstalled: false, null, "kiro-cli");
        var agent = env.Harnesses.Of<KiroHarness>().Paths.KcapAgentJson;
        Directory.CreateDirectory(Path.GetDirectoryName(agent)!);
        await File.WriteAllTextAsync(env.Binaries.Resolve("kiro-cli")!, OperatingSystem.IsWindows()
            ? $"@echo off\r\nset \"PATH=%SystemRoot%\\System32\"\r\necho {{}}>\"{agent}\"\r\n%EDITOR% \"{agent}\" || exit /b 1\r\nexit /b 0\r\n"
            : $"#!/bin/sh\necho '{{}}' > '{agent}'\n$EDITOR '{agent}' || exit 1\n");

        await Assert.That(await Run(env, "plugin", "install", "--kiro")).IsEqualTo(0);

        await Assert.That(env.Harnesses.IsWired(HarnessId.Kiro)).IsTrue();
    }
}
