using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.App.Services.LocalSetup;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Setup.Intelligence;

namespace Capacitor.App.Services;

/// The subset of Capacitor.Cli.Commands.ServiceStatusJson the app reads; snake_case on the wire.
/// `LoadedSpawnType` is launchd's word for the loaded job, null when the label is not loaded or the
/// CLI predates the field; read it through SpawnTypes. The `Txn*` details of a leftover marker are
/// null from a CLI that predates them.
public sealed record ServiceSnapshot(
    string ServiceId, bool UnitPresent, string State, string? BinaryPath, string? InstallBinaryPath,
    int? JobPid, int? DaemonPid, bool TxnMarker, bool TxnActive, string? LoadedSpawnType = null,
    string? TxnOperation = null, string? TxnPhase = null, DateTimeOffset? TxnMarkedAt = null,
    string? Supervisor = null, bool? ServiceUpgradeAvailable = null, bool? WindowsServiceInstallable = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ServiceSnapshot))]
public partial class KcapCliJsonContext : JsonSerializerContext;

/// Domain classification of ServiceSnapshot.State's wire string, with an explicit Unknown arm —
/// positive-evidence-only: an unrecognized/future/typo'd value must never silently read
/// as NotInstalled and enter a positive-mutation path.
public enum ServiceState { Running, Installed, NotInstalled, Unknown }

public static class ServiceStateClassifier {
    public static ServiceState Parse(string state) => state switch {
        "running"       => ServiceState.Running,
        "installed"     => ServiceState.Installed,
        "not_installed" => ServiceState.NotInstalled,
        _               => ServiceState.Unknown,
    };
}

public enum ImportScopeChoice { Everything, Org, Repo }

/// <param name="Repos">With <see cref="ImportScopeChoice.Repo"/>, every repository to import; overrides
/// <paramref name="OrgOrRepo"/>.</param>
/// <param name="Since">Only sessions started on or after this day.</param>
/// <param name="Private">Mark every imported session as visible to its owner only.</param>
/// <param name="SkipTitle">Leave titling to the server rather than this machine's own agent.</param>
/// <param name="Folders">With <see cref="ImportScopeChoice.Repo"/>, folders that matched no repository to
/// import beside <paramref name="Repos"/>.</param>
public sealed record ImportRequest(
    ImportScopeChoice Scope, string? OrgOrRepo, IReadOnlyList<string> VendorFlags,
    IReadOnlyList<string>? Repos = null, DateOnly? Since = null, bool Private = false, bool SkipTitle = false,
    IReadOnlyList<string>? Folders = null);

/// Typed facade over every CLI call the app shells out to — every daemon mutation goes through
/// the CLI. Consumed by the lifecycle controller and faked in tests behind
/// IProcessRunner.
public interface IKcapCli {
    string? CliPath { get; }

    /// Runs `--version --no-update-check`; null on a non-zero exit, a timeout, or a malformed
    /// version string (CliResolver.ParseVersion).
    Task<string?> VersionAsync(CancellationToken ct);

    /// Runs <c>daemon service status --name &lt;name&gt; --json</c>; null = unknown (non-zero exit, a
    /// timeout, or a parse failure) — never a fabricated snapshot.
    Task<ServiceSnapshot?> ServiceStatusAsync(CancellationToken ct);

    /// The same read for another daemon name's service.
    Task<ServiceSnapshot?> ServiceStatusAsync(string daemonName, CancellationToken ct);

    Task<bool> SupportsServiceRetireAsync(CancellationToken ct);

    /// Whether <c>daemon --help</c> names every one of <paramref name="flags"/>.
    Task<bool> SupportsServiceInstallFlagsAsync(IReadOnlyList<string> flags, CancellationToken ct);

    Task<ProcessResult> ServiceStartVerifiedAsync(CancellationToken ct);
    Task<Func<Task<ProcessResult>>> PrepareVerifiedStartAsync(CancellationToken ct) =>
        Task.FromResult<Func<Task<ProcessResult>>>(() => ServiceStartVerifiedAsync(ct));

    /// <c>daemon service refresh --name &lt;name&gt; --force</c>: reloads this daemon's launchd job to Standard, ending
    /// whatever it hosts. One <c>refresh_outcome=&lt;token&gt;</c> line on stderr; exit 0 only for reloaded/current.
    Task<ProcessResult> ServiceReloadAsync(CancellationToken ct);

    /// <c>daemon service repoint --from &lt;dir&gt;</c>: moves every launchd unit whose daemon lies inside
    /// <paramref name="dir"/> onto this kcap's own daemon, keeping its agents. Exit 3 is a daemon that was busy or did
    /// not stop in time, left on its old binary for a later run.
    Task<ProcessResult> RepointFromAsync(string dir, CancellationToken ct);

    /// <paramref name="activate"/> also makes this instance's profile the active one; <paramref name="retireProfile"/>
    /// names the profile the retired unit must be pinned to.
    Task<ProcessResult> ServiceInstallVerifiedAsync(
        bool replace, CancellationToken ct, string? retireServiceId = null, string? retireProfile = null, bool activate = false);

    /// `daemon service install --system --verify`: installs or updates the machine's Windows service behind the
    /// UAC prompt, then hands this daemon to it. Bounded by the time a person may take to answer the prompt.
    Task<ProcessResult> ServiceInstallWindowsServiceAsync(CancellationToken ct);

    /// <c>daemon start -d --name &lt;name&gt;</c>, bounded + ProcessOnly-kill, stamped with a boot-attempt id
    /// for the daemon's own boot-carrier correlation — the lane always mints a fresh one per action.
    Task<ProcessResult> DetachedStartAsync(string bootAttemptId, CancellationToken ct);

    /// Stops the daemon, keeping its agents for the next start to resume. <paramref name="supervised"/> goes through its
    /// service manager by name, which `daemon stop` refuses for the Windows service.
    Task<ProcessResult> DaemonStopAsync(bool supervised, CancellationToken ct);

    /// `plugin install` (+ vendorFlag, when non-null, then <paramref name="options"/>); null = the
    /// flagless Claude default.
    Task<ProcessResult> PluginInstallAsync(string? vendorFlag, CancellationToken ct, IReadOnlyList<string>? options = null);

    Task<ProcessResult> PluginRemoveAsync(string? vendorFlag, CancellationToken ct);
    Task<ProcessResult> PluginRecordingAsync(string vendorFlag, bool enabled, CancellationToken ct);

    /// <c>accounts add|remove|rename|rewire … --json</c>, which prints one AccountActionResultDto line.
    /// No server overlay: the account verbs touch nothing on the server.
    Task<ProcessResult> AccountsAsync(MutationVerb verb, AccountArgs args, CancellationToken ct);

    /// `import` with scope/vendor flags, streamed live via onLine — unbounded internal timeout
    /// (imports are long; ct cancellation is the only bound).
    Task<StreamingResult> ImportAsync(ImportRequest request, Action<StreamedLine> onLine, CancellationToken ct);

    /// `setup --local --json --single-user --yes` and the embedding choice's flag, streamed live via onLine. No
    /// internal timeout: <paramref name="ct"/> bounds only the work before the spawn; once running, the child stops
    /// only through <paramref name="interrupt"/>, which lets the CLI roll back before a tree kill.
    /// <paramref name="windowsService"/> adds `--windows-service`, which asks for administrator approval first.
    Task<StreamingResult> SetupLocalAsync(
        LocalEmbeddingChoice embeddings, Action<StreamedLine> onLine, CancellationToken interrupt, CancellationToken ct,
        bool windowsService = false);

    /// `local fetch --json`: downloads and verifies the local bundle into the CLI's cache, streamed live via onLine.
    /// <paramref name="interrupt"/> asks it to stop, then the tree is killed after a grace.
    Task<StreamingResult> LocalFetchAsync(Action<StreamedLine> onLine, CancellationToken interrupt);

    /// `local upgrade --json --no-update-check`, streamed live via onLine, with the same cancellation
    /// contract as <see cref="SetupLocalAsync"/>.
    Task<StreamingResult> LocalUpgradeAsync(Action<StreamedLine> onLine, CancellationToken interrupt, CancellationToken ct);

    /// `uninstall --yes --force --keep-path-links` (and `--keep-config` or `--purge-local`), streamed live via onLine.
    /// No internal timeout; <paramref name="ct"/> bounds only the work before the spawn, so a running uninstall is never killed.
    /// <param name="keepConfig">Leaves the settings and sign-in, and a local server's data with them, so it outranks
    /// <paramref name="purgeLocal"/>.</param>
    Task<StreamingResult> UninstallAsync(bool purgeLocal, bool keepConfig, Action<StreamedLine> onLine, CancellationToken ct);

    /// `local start`, bounded above the CLI's own readiness budget.
    Task<ProcessResult> LocalStartAsync(CancellationToken ct);

    /// <c>local status --json</c>: the local server's condition as the CLI's own status reads it, supervisor included.
    /// Null when the CLI is missing, timed out, or printed no status it knows, as a CLI that predates the flag does.
    Task<LocalServerReading?> LocalStatusAsync(CancellationToken ct);

    /// `import --discover --json` for these vendors, or every harness when none is named; null when the
    /// run failed or printed no report.
    Task<ImportDiscoveryReport?> ImportDiscoverAsync(IReadOnlyList<string> vendorFlags, CancellationToken ct);

    /// <c>hide &lt;sessionId&gt;</c>: makes the session visible to its owner only.
    Task<ProcessResult> HideSessionAsync(string sessionId, CancellationToken ct);

    /// <c>disable &lt;sessionId&gt;</c>: stops recording the session and deletes its server data. Exit 1 is
    /// something left unconfirmed, which the output names.
    Task<ProcessResult> DisableSessionAsync(string sessionId, CancellationToken ct);

    /// <summary><c>local intelligence &lt;answer&gt; --json</c>: tells the local server who runs its background model
    /// calls. A provider's key goes in the child's environment, never its arguments, which any local user can read.
    /// <paramref name="importOutcomes"/> null leaves the server's choice as it is; <paramref name="baseUrl"/> null means
    /// the provider's hosted API.</summary>
    Task<IntelligenceSetupOutcome> LocalIntelligenceAsync(
        IntelligenceAnswer answer, string? model, string? apiKey, string? baseUrl, bool? importOutcomes, CancellationToken ct);

    /// <summary><c>local intelligence status --json</c>: the local server's background intelligence settings.</summary>
    Task<IntelligenceSettingsOutcome> LocalIntelligenceStatusAsync(CancellationToken ct);

    /// <summary><c>local intelligence</c> with no answer: changes only the preferences given, leaving a null one as it
    /// is, and answers the settings the server then has.</summary>
    Task<IntelligenceSettingsOutcome> LocalIntelligencePreferencesAsync(bool? importOutcomes, int? dailyLimit, CancellationToken ct);
}

public sealed class KcapCli : IKcapCli {
    // Covers forward/rollback budgets, lock wait, crash recovery and the manual-owner kill wait.
    static readonly TimeSpan MutationTimeout = TimeSpan.FromSeconds(60);

    // On Windows the CLI's readiness wait stretches from its 20 s forward budget to a 90 s boot budget
    // while the task's daemon is still probing vendor CLIs; cut short, the app abandons a verify that
    // would have succeeded.
    static readonly TimeSpan BootExtension = OperatingSystem.IsWindows() ? TimeSpan.FromSeconds(70) : TimeSpan.Zero;
    static readonly TimeSpan ServiceVerifyTimeout = MutationTimeout + BootExtension;

    /// The UAC prompt waits on a person; past this the install is reported unconfirmed, not failed.
    static readonly TimeSpan ElevationTimeout = TimeSpan.FromMinutes(10);
    /// The forced refresh may wait 10 s for the service transaction lock before its own 85 s deadline starts.
    static readonly TimeSpan ReloadTimeout = TimeSpan.FromSeconds(105);
    /// The repoint gives each unit it moves a 5 s lock wait and an 85 s deadline; five minutes covers three units.
    static readonly TimeSpan RepointTimeout = TimeSpan.FromMinutes(5);
    // Discovery reads every vendor's history off disk; a large Claude projects tree takes seconds.
    static readonly TimeSpan DiscoverTimeout = TimeSpan.FromSeconds(120);
    // The server probes a provider's key with one model call before it answers.
    static readonly TimeSpan IntelligenceTimeout = TimeSpan.FromSeconds(90);
    // A rename adds, on top of the install's own budgets: the old id's 10s lock wait, its 5s label
    // query, the 5s target probe, the old daemon's fence (two connects and exchanges of 3s each to
    // acquire, then a 3s commit or abort), the old daemon's 10s end-agents wait and the retire's own 20s
    // forward budget — about 128s in all, plus the boot extension.
    static readonly TimeSpan RenameTimeout = TimeSpan.FromSeconds(150) + BootExtension;
    // An activation first settles the outgoing profile's legacy credential, waiting up to the token lock's 30 s.
    static readonly TimeSpan ActivateTimeout = RenameTimeout + TimeSpan.FromSeconds(30);
    // The stop waits up to 60 s for another service operation and 30 s for the daemon, then the manager stops the unit.
    static readonly TimeSpan DaemonStopTimeout = TimeSpan.FromSeconds(120);
    static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);
    // Same tier as VersionTimeout — also a read-only query — so a hung `launchctl print` can
    // never block the per-mutation gate forever once the lifecycle controller polls this.
    static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(10);
    // One server write behind the CLI's own retries.
    static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(30);
    // Above MutationTimeout's 60s — bounds the wrapper without killing a still-forking detach (ProcessOnly).
    static readonly TimeSpan DetachedStartTimeout = TimeSpan.FromSeconds(75);
    // Sits above the CLI's ten-minute readiness budget so the CLI reports its own failure first.
    static readonly TimeSpan LocalStartTimeout = TimeSpan.FromMinutes(11);
    // A cancelled setup still finishes recovery and commit, which may run back to back: two 10 min readiness waits,
    // a 210 s service stop, two 60 s unit-lock waits, two 10 s lift polls and a 10 s lease wait, 26 min in all.
    static readonly TimeSpan SetupInterruptGrace = TimeSpan.FromMinutes(30);
    // Only the download stops for an interrupt. A resumed upgrade and this one back to back: two 10 min readiness
    // waits, three 105 s service stops, five 60 s unit-lock waits and a 10 s lease wait, about 31 min in all.
    static readonly TimeSpan UpgradeInterruptGrace = TimeSpan.FromMinutes(35);

    // Overlay variable names every app-initiated spawn carries — the lane and KcapCliTests reference these.
    public const string SpawnNoTelemetryVar   = "KCAP_APP_SPAWN_NO_TELEMETRY";
    public const string ConsentSeedDefaultVar = "KCAP_CONSENT_SEED_DEFAULT";
    public const string ExpectServerUrlVar    = "KCAP_EXPECT_SERVER_URL";
    public const string BootAttemptVar        = "KCAP_BOOT_ATTEMPT";

    readonly IProcessRunner _runner;
    readonly string _daemonName;
    readonly string _profileName;
    // Bound once at construction (one KcapCli per owned action); null is fine until a mutation runs.
    readonly string? _canonicalServer;
    // Lazy, not a static ctor value: the terminal PATH is only known once the async probe has run,
    // and the probe itself caches — so resolving it per spawn is cheap and always current.
    readonly Func<CancellationToken, Task<string?>>? _terminalPathAsync;

    public KcapCli(
            IProcessRunner runner, string? cliPath, string daemonName, string profileName,
            Func<CancellationToken, Task<string?>>? terminalPathAsync, string? canonicalServer = null) {
        _runner            = runner;
        CliPath            = cliPath;
        _daemonName        = daemonName;
        _profileName       = profileName;
        _terminalPathAsync = terminalPathAsync;
        _canonicalServer   = canonicalServer;
    }

    public string? CliPath { get; }

    /// A no-CLI (broken KCAP_APP_CLI_PATH — CliResolver.ResolvePath returned null) result the app
    /// treats identically to "unknown"/"nothing resolved": these two read-only queries return
    /// null instead of throwing, the same degradation an unparseable or timed-out response
    /// already models.
    public async Task<string?> VersionAsync(CancellationToken ct) {
        if (CliPath is not { } cliPath) return null;

        var result = await Run(cliPath, ["--version", "--no-update-check"],
                new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: VersionTimeout), ct)
            .ConfigureAwait(false);

        return result is { ExitCode: 0, TimedOut: false } ? CliResolver.ParseVersion(result.Stdout) : null;
    }

    public Task<ServiceSnapshot?> ServiceStatusAsync(CancellationToken ct) => ServiceStatusAsync(_daemonName, ct);

    public async Task<ServiceSnapshot?> ServiceStatusAsync(string daemonName, CancellationToken ct) {
        if (CliPath is not { } cliPath) return null;

        var result = await Run(cliPath,
                ["daemon", "service", "status", "--name", daemonName, "--json"],
                new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: StatusTimeout), ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 || result.TimedOut) return null;

        try {
            return JsonSerializer.Deserialize(result.Stdout, KcapCliJsonContext.Default.ServiceSnapshot);
        } catch (JsonException) {
            return null;
        }
    }

    // Older CLIs ignore unknown install flags, so their ordinary version floor is insufficient.
    public Task<bool> SupportsServiceRetireAsync(CancellationToken ct) => SupportsServiceInstallFlagsAsync(["--retire"], ct);

    public async Task<bool> SupportsServiceInstallFlagsAsync(IReadOnlyList<string> flags, CancellationToken ct) {
        if (CliPath is not { } cliPath) return false;
        var help = await Run(cliPath, ["daemon", "--help", "--no-update-check"],
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: VersionTimeout), ct).ConfigureAwait(false);
        return help is { TimedOut: false, ExitCode: 0 } &&
            flags.All(flag => NamesOption(help.Stdout, flag) || NamesOption(help.Stderr, flag));
    }

    /// <summary>Whether <paramref name="help"/> names <paramref name="flag"/> as a whole option, not as the start of a
    /// longer one: <c>--retire</c> must not be read from <c>--retire-profile</c>.</summary>
    internal static bool NamesOption(string help, string flag) {
        for (var at = help.IndexOf(flag, StringComparison.Ordinal); at >= 0; at = help.IndexOf(flag, at + 1, StringComparison.Ordinal)) {
            var end = at + flag.Length;
            var startsToken = at == 0 || !IsOptionChar(help[at - 1]);
            if (startsToken && (end == help.Length || !IsOptionChar(help[end]))) return true;
        }
        return false;

        static bool IsOptionChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
    }

    /// The install flags a request emits beyond the base install, each of which the CLI must name.
    internal static IReadOnlyList<string> InstallFlags(string? retireServiceId, string? retireProfile, bool activate) {
        List<string> flags = [];
        if (retireServiceId is not null) flags.Add("--retire");
        if (retireProfile is not null) flags.Add("--retire-profile");
        if (activate) flags.Add("--activate");
        return flags;
    }

    public async Task<ProcessResult> ServiceStartVerifiedAsync(CancellationToken ct) {
        var start = await PrepareVerifiedStartAsync(ct).ConfigureAwait(false);
        return await start().ConfigureAwait(false);
    }

    public async Task<Func<Task<ProcessResult>>> PrepareVerifiedStartAsync(CancellationToken ct) {
        var env = MutationEnv();
        if (CliPath is not { } cliPath) return NoCliResult;
        var options = new RunOptions(EnvOverlay: await EnvWithTerminalPathAsync(env, ct).ConfigureAwait(false), Timeout: ServiceVerifyTimeout);
        return () => Run(cliPath, ["daemon", "service", "start", "--name", _daemonName, "--verify"], options, ct);
    }

    public async Task<ProcessResult> ServiceReloadAsync(CancellationToken ct) {
        var env = MutationEnv(); // throws before any spawn if the instance carries no server
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);
        return await Run(cliPath, ["daemon", "service", "refresh", "--name", _daemonName, "--force"],
            new RunOptions(EnvOverlay: await EnvWithTerminalPathAsync(env, ct).ConfigureAwait(false), Timeout: ReloadTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> RepointFromAsync(string dir, CancellationToken ct) {
        var env = MutationEnv(); // throws before any spawn if the instance carries no server
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);
        return await Run(cliPath, ["daemon", "service", "repoint", "--from", dir],
            new RunOptions(EnvOverlay: await EnvWithTerminalPathAsync(env, ct).ConfigureAwait(false), Timeout: RepointTimeout), ct).ConfigureAwait(false);
    }

    // The profile flag and environment overlay must agree with the identity the lane verifies.
    public async Task<ProcessResult> ServiceInstallVerifiedAsync(
            bool replace, CancellationToken ct, string? retireServiceId = null, string? retireProfile = null, bool activate = false) {
        if ((retireServiceId is not null || activate) && !replace)
            throw new ArgumentException("Retiring a service or activating a profile requires replacement.", nameof(replace));
        if (retireProfile is not null && retireServiceId is null)
            throw new ArgumentException("A retired profile requires a retired service.", nameof(retireProfile));
        var mutation = MutationEnv(); // throws before any spawn if the instance carries no server
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        // Rechecked on the executable about to run, which can differ from the one the caller probed.
        var flags = InstallFlags(retireServiceId, retireProfile, activate);
        if (flags.Count > 0 && !await SupportsServiceInstallFlagsAsync(flags, ct).ConfigureAwait(false))
            return new ProcessResult(VerifyExitCodes.RetireRefused, "", CliUnsupportedLine, false);

        List<string> args = ["daemon", "service", "install", "--name", _daemonName, "--profile", _profileName, "--verify"];
        if (replace) args.Add("--replace");
        if (retireServiceId is not null) args.AddRange(["--retire", retireServiceId]);
        if (retireProfile is not null) args.AddRange(["--retire-profile", retireProfile]);
        if (activate) args.Add("--activate");

        var env = await EnvWithTerminalPathAsync(mutation, ct).ConfigureAwait(false);
        return await Run(cliPath, args.ToArray(), new RunOptions(EnvOverlay: env,
            Timeout: activate ? ActivateTimeout : retireServiceId is null ? ServiceVerifyTimeout : RenameTimeout), ct).ConfigureAwait(false);
    }

    /// The executor's own refusal when the CLI lacks a flag; the CLI never prints this reason itself.
    internal const string CliUnsupportedLine = "retire_reason=cli_unsupported";

    public async Task<ProcessResult> ServiceInstallWindowsServiceAsync(CancellationToken ct) {
        var mutation = MutationEnv();
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        string[] args = ["daemon", "service", "install", "--system", "--name", _daemonName, "--profile", _profileName, "--verify"];
        var env = await EnvWithTerminalPathAsync(mutation, ct).ConfigureAwait(false);
        return await Run(cliPath, args, new RunOptions(EnvOverlay: env, Timeout: ElevationTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> DetachedStartAsync(string bootAttemptId, CancellationToken ct) {
        var env = MutationEnv(); // throws before any spawn if the instance carries no server
        env[BootAttemptVar] = bootAttemptId;
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        return await Run(cliPath, ["daemon", "start", "-d", "--name", _daemonName],
            new RunOptions(
                EnvOverlay: await EnvWithTerminalPathAsync(env, ct).ConfigureAwait(false), Timeout: DetachedStartTimeout,
                CancelMode: CancelMode.AbandonWait, TimeoutKill: TimeoutKillScope.ProcessOnly),
            ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> DaemonStopAsync(bool supervised, CancellationToken ct) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);
        string[] args = supervised
            ? ["daemon", "service", "stop", "--name", _daemonName, "--keep-agents"]
            : ["daemon", "stop", "--name", _daemonName, "--keep-agents"];
        return await Run(cliPath, args,
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: DaemonStopTimeout), ct).ConfigureAwait(false);
    }

    // Neither this nor ImportAsync overlays MutationEnv — non-daemon shelling keeps lenient
    // classification; the vendor flag itself is the caller's exclusive-flag choice.
    public async Task<ProcessResult> PluginInstallAsync(string? vendorFlag, CancellationToken ct, IReadOnlyList<string>? options = null) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        List<string> args = ["plugin", "install"];
        if (vendorFlag is not null) args.Add(vendorFlag);
        if (options is not null) args.AddRange(options);

        return await Run(cliPath, args.ToArray(),
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: MutationTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> PluginRemoveAsync(string? vendorFlag, CancellationToken ct) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);
        string[] args = vendorFlag is null ? ["plugin", "remove"] : ["plugin", "remove", vendorFlag];
        return await Run(cliPath, args,
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: MutationTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> PluginRecordingAsync(string vendorFlag, bool enabled, CancellationToken ct) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        return await Run(cliPath, ["plugin", enabled ? "install-recording" : "remove-recording", vendorFlag],
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: MutationTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> AccountsAsync(MutationVerb verb, AccountArgs args, CancellationToken ct) {
        string[] argv = verb switch {
            MutationVerb.AccountAdd    => ["accounts", "add", Required(args.Vendor), Required(args.Directory), "--json"],
            MutationVerb.AccountRemove => ["accounts", "remove", Required(args.AccountId), "--json"],
            MutationVerb.AccountRename => ["accounts", "rename", Required(args.AccountId), Required(args.Label), "--json"],
            MutationVerb.AccountRewire => args.AccountId is { } id ? ["accounts", "rewire", id, "--json"] : ["accounts", "rewire", "--json"],
            MutationVerb.AccountRefresh => ["accounts", "refresh", Required(args.AccountId), "--json"],
            _                          => throw new ArgumentOutOfRangeException(nameof(verb), verb, "not an account verb"),
        };
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        return await Run(cliPath, argv,
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: MutationTimeout), ct).ConfigureAwait(false);

        static string Required(string? value) =>
            value ?? throw new ArgumentException("The account verb is missing one of its arguments.", nameof(args));
    }

    public async Task<StreamingResult> ImportAsync(ImportRequest request, Action<StreamedLine> onLine, CancellationToken ct) {
        if (CliPath is not { } cliPath)
            return new StreamingResult(-1, false, [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")]);

        List<string> args = ["import"];
        if (request is { Scope: ImportScopeChoice.Repo } && (request.Repos is { Count: > 0 } || request.Folders is { Count: > 0 })) {
            foreach (var repo in request.Repos ?? []) {
                args.Add("--repo");
                args.Add(repo);
            }
            foreach (var folder in request.Folders ?? []) {
                args.Add("--folder");
                args.Add(folder);
            }
        } else {
            args.Add(request.Scope switch {
                ImportScopeChoice.Everything => "--all",
                ImportScopeChoice.Org        => "--org",
                ImportScopeChoice.Repo       => "--repo",
                _                            => throw new ArgumentOutOfRangeException(nameof(request)),
            });
            if (request.Scope != ImportScopeChoice.Everything) args.Add(request.OrgOrRepo!);
        }
        if (request.Since is { } since) {
            args.Add("--since");
            args.Add(since.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }
        if (request.Private) args.Add("--private");
        if (request.SkipTitle) args.Add("--skip-title");
        args.Add("--yes");
        args.AddRange(request.VendorFlags);

        return await _runner.RunStreamingAsync(cliPath, args.ToArray(),
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false)), onLine, ct).ConfigureAwait(false);
    }

    public async Task<StreamingResult> SetupLocalAsync(
            LocalEmbeddingChoice embeddings, Action<StreamedLine> onLine, CancellationToken interrupt, CancellationToken ct,
            bool windowsService = false) {
        if (CliPath is not { } cliPath)
            return new StreamingResult(-1, false, [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")]);

        List<string> args = ["setup", "--local", "--json", "--single-user", "--yes", .. embeddings.Args];
        if (windowsService) args.Add("--windows-service");

        return await _runner.RunStreamingAsync(cliPath, args.ToArray(),
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Interrupt: interrupt, InterruptGrace: SetupInterruptGrace),
            onLine, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<StreamingResult> LocalFetchAsync(Action<StreamedLine> onLine, CancellationToken interrupt) {
        if (CliPath is not { } cliPath)
            return new StreamingResult(-1, false, [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")]);

        return await _runner.RunStreamingAsync(cliPath, ["local", "fetch", "--json"],
            new RunOptions(EnvOverlay: await SpawnEnvAsync(interrupt).ConfigureAwait(false), Interrupt: interrupt),
            onLine, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<StreamingResult> LocalUpgradeAsync(Action<StreamedLine> onLine, CancellationToken interrupt, CancellationToken ct) {
        if (CliPath is not { } cliPath)
            return new StreamingResult(-1, false, [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")]);

        return await _runner.RunStreamingAsync(cliPath, ["local", "upgrade", "--json", "--no-update-check"],
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Interrupt: interrupt, InterruptGrace: UpgradeInterruptGrace),
            onLine, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<StreamingResult> UninstallAsync(bool purgeLocal, bool keepConfig, Action<StreamedLine> onLine, CancellationToken ct) {
        if (CliPath is not { } cliPath)
            return new StreamingResult(-1, false, [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")]);

        string[] args = keepConfig
            ? ["uninstall", "--yes", "--force", "--keep-path-links", "--keep-config"]
            : purgeLocal
                ? ["uninstall", "--yes", "--force", "--keep-path-links", "--purge-local"]
                : ["uninstall", "--yes", "--force", "--keep-path-links"];

        return await _runner.RunStreamingAsync(cliPath, args,
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false)), onLine, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<ProcessResult> HideSessionAsync(string sessionId, CancellationToken ct) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        if (await SessionEnvAsync(ct).ConfigureAwait(false) is not { } env) return NoServerResult();

        return await Run(cliPath, ["hide", sessionId, "--no-update-check"],
            new RunOptions(EnvOverlay: env, Timeout: SessionTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> DisableSessionAsync(string sessionId, CancellationToken ct) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        if (await SessionEnvAsync(ct).ConfigureAwait(false) is not { } env) return NoServerResult();

        return await Run(cliPath, ["disable", sessionId, "--no-update-check"],
            new RunOptions(EnvOverlay: env, Timeout: MutationTimeout), ct).ConfigureAwait(false);
    }

    public async Task<ProcessResult> LocalStartAsync(CancellationToken ct) {
        if (CliPath is not { } cliPath) return await NoCliResult().ConfigureAwait(false);

        return await _runner.RunAsync(cliPath, ["local", "start"],
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: LocalStartTimeout), ct).ConfigureAwait(false);
    }

    public async Task<IntelligenceSetupOutcome> LocalIntelligenceAsync(
            IntelligenceAnswer answer, string? model, string? apiKey, string? baseUrl, bool? importOutcomes, CancellationToken ct) {
        if (CliPath is not { } cliPath) return new IntelligenceSetupOutcome.Failed("kcap CLI not found");

        List<string> args = ["local", "intelligence", answer.Token];
        if (answer.Vendor is not null && !string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model.Trim()]);
        if (answer.Vendor is { OnPremises: true } && !string.IsNullOrWhiteSpace(baseUrl)) args.AddRange(["--base-url", baseUrl.Trim()]);
        if (importOutcomes is { } outcomes) args.Add(outcomes ? "--import-outcomes" : "--no-import-outcomes");
        args.AddRange(["--json", "--no-update-check"]);

        var env = await SpawnEnvAsync(ct).ConfigureAwait(false);
        if (answer.Vendor is { } vendor && !string.IsNullOrWhiteSpace(apiKey)) env[vendor.KeyVariable] = apiKey;

        // An answer leaving Cohere can download the built-in model and restart the server, which no fixed deadline
        // bounds; like setup, it stops only when asked, with setup's grace to finish replacing the server's unit.
        var stdout = new List<string>();
        var result = await _runner.RunStreamingAsync(cliPath, [.. args],
            new RunOptions(EnvOverlay: env, Interrupt: ct, InterruptGrace: SetupInterruptGrace), line => {
                if (line.Kind != ProcessStreamKind.Stdout) return;
                lock (stdout) stdout.Add(line.Text);
            }, CancellationToken.None).ConfigureAwait(false);

        string? last;
        lock (stdout) last = stdout.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();

        return IntelligenceLine(last) switch {
            { Applied: { } applied } line       => new IntelligenceSetupOutcome.Applied(applied, SearchFailure(line)),
            { Ok: false, Error: { } error } when result.ExitCode == 2 => new IntelligenceSetupOutcome.Refused(error),
            { Ok: false, Error: { } error }     => new IntelligenceSetupOutcome.Failed(error),
            _                                   => new IntelligenceSetupOutcome.Failed(
                $"kcap exited {result.ExitCode}: {string.Join('\n', result.Tail.Where(l => l.Kind == ProcessStreamKind.Stderr).Select(l => l.Text)).Trim()}"),
        };
    }

    public Task<IntelligenceSettingsOutcome> LocalIntelligenceStatusAsync(CancellationToken ct) =>
        LocalIntelligenceSettingsAsync(["local", "intelligence", "status", "--json", "--no-update-check"], ct);

    public Task<IntelligenceSettingsOutcome> LocalIntelligencePreferencesAsync(bool? importOutcomes, int? dailyLimit, CancellationToken ct) {
        List<string> args = ["local", "intelligence"];
        if (importOutcomes is { } outcomes) args.Add(outcomes ? "--import-outcomes" : "--no-import-outcomes");
        if (dailyLimit is { } limit) args.AddRange(["--daily-limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        args.AddRange(["--json", "--no-update-check"]);

        return LocalIntelligenceSettingsAsync(args, ct);
    }

    async Task<IntelligenceSettingsOutcome> LocalIntelligenceSettingsAsync(IReadOnlyList<string> args, CancellationToken ct) {
        if (CliPath is not { } cliPath) return new IntelligenceSettingsOutcome.Failed("kcap CLI not found");

        var env    = await SpawnEnvAsync(ct).ConfigureAwait(false);
        var result = await Run(cliPath, [.. args], new RunOptions(EnvOverlay: env, Timeout: IntelligenceTimeout), ct).ConfigureAwait(false);

        return IntelligenceLine(result) switch {
            { ReadSettings: { } settings }      => new IntelligenceSettingsOutcome.Read(settings),
            { Ok: false, Error: { } error } when result.ExitCode == 2 => new IntelligenceSettingsOutcome.Refused(error),
            { Ok: false, Error: { } error }     => new IntelligenceSettingsOutcome.Failed(error),
            _                                   => new IntelligenceSettingsOutcome.Failed(Unanswered(result)),
        };
    }

    /// <summary>The kind the UI words its message from; the detail, which may hold URLs and exception text, is only logged.</summary>
    static SearchResetFailure? SearchFailure(IntelligenceCliLine line) {
        if (line.SearchError is null && line.SearchErrorKind is null) return null;

        Console.Error.WriteLine($"kcap app: search was not moved off Cohere ({line.SearchErrorKind}): {line.SearchError}");
        return SearchResetFailureNames.Parse(line.SearchErrorKind);
    }

    static IntelligenceCliLine? IntelligenceLine(ProcessResult result) =>
        IntelligenceLine(result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault());

    static IntelligenceCliLine? IntelligenceLine(string? last) {
        try {
            return last is null ? null : JsonSerializer.Deserialize(last, IntelligenceCliJsonContext.Default.IntelligenceCliLine);
        } catch (JsonException) {
            return null;
        }
    }

    static string Unanswered(ProcessResult result) =>
        result.TimedOut ? "kcap did not answer in time" : $"kcap exited {result.ExitCode}: {result.Stderr.Trim()}";

    // Exits 1 whenever the server is not ready, so stdout, not the exit code, carries the answer.
    public async Task<LocalServerReading?> LocalStatusAsync(CancellationToken ct) {
        if (CliPath is not { } cliPath) return null;

        var result = await Run(cliPath, ["local", "status", "--json"],
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: StatusTimeout), ct).ConfigureAwait(false);

        return result.TimedOut ? null : LocalStatusJson.Parse(result.Stdout);
    }

    public async Task<ImportDiscoveryReport?> ImportDiscoverAsync(IReadOnlyList<string> vendorFlags, CancellationToken ct) {
        if (CliPath is not { } cliPath) return null;

        string[] args = ["import", "--discover", "--json", .. vendorFlags];
        var result = await Run(cliPath, args,
            new RunOptions(EnvOverlay: await SpawnEnvAsync(ct).ConfigureAwait(false), Timeout: DiscoverTimeout), ct).ConfigureAwait(false);

        return result is { ExitCode: 0, TimedOut: false } ? ImportDiscoveryReport.Parse(result.Stdout) : null;
    }

    // Deterministic exit 127 ("command not found") rather than throwing on a null CliPath — a
    // broken KCAP_APP_CLI_PATH must degrade the same way every other no-CLI case does, not crash
    // whichever lifecycle mutation happens to call it.
    static Task<ProcessResult> NoCliResult() => Task.FromResult(new ProcessResult(127, "", "kcap CLI not found", false));

    Task<ProcessResult> Run(string cliPath, string[] args, RunOptions options, CancellationToken ct) =>
        _runner.RunAsync(cliPath, args, options, ct);

    // Every child carries the pinned profile and the app-spawn telemetry-suppression marker.
    Dictionary<string, string> Env() => new() {
        [ProfileOverrides.ProfileVar]      = _profileName,
        [SpawnNoTelemetryVar] = "1",
    };

    // The login shell can resolve kcap to a shim whose interpreter sits outside a GUI app's PATH, so
    // every spawn carries the terminal's.
    Task<Dictionary<string, string>> SpawnEnvAsync(CancellationToken ct) => EnvWithTerminalPathAsync(Env(), ct);

    // A session change carries the server the app shows, so the CLI refuses it when the profile has since moved;
    // null when the app has no server to name.
    async Task<Dictionary<string, string>?> SessionEnvAsync(CancellationToken ct) {
        if (_canonicalServer is not { } server) return null;
        var env = await SpawnEnvAsync(ct).ConfigureAwait(false);
        env[ExpectServerUrlVar] = server;
        return env;
    }

    static ProcessResult NoServerResult() => new(1, "", "No server is configured for this app", false);

    // Null canonicalServer here is a construction bug (mutations are action-scoped) — fail loudly, don't spawn.
    Dictionary<string, string> MutationEnv() {
        if (_canonicalServer is not { } server)
            throw new InvalidOperationException("KcapCli: mutation spawn requires a non-null canonicalServer.");

        var env = Env();
        env[ConsentSeedDefaultVar] = "prompt";
        env[ExpectServerUrlVar]    = server;
        return env;
    }

    // An unknown probe result (null) leaves PATH out rather than overlaying a value that is not the
    // user's; install then bakes whatever the app itself inherited into the unit. Resolved against
    // the spawn's own token, never a detached one.
    async Task<Dictionary<string, string>> EnvWithTerminalPathAsync(Dictionary<string, string> env, CancellationToken ct) {
        var terminalPath = _terminalPathAsync is null ? null : await _terminalPathAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(terminalPath)) env["PATH"] = terminalPath; // an empty answer would unset PATH for the child

        return env;
    }
}
