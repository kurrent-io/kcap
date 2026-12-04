using System.Globalization;
using System.Text.Json;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using Capacitor.Cli.Core;
using ProfileConfigJsonContextIndented = Capacitor.Cli.Core.Config.ProfileConfigJsonContextIndented;

using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Commands;

public sealed class ConfigCommand(
        ConfigRoot config, ICapacitorHttpClient http, CliTelemetry telemetry, DaemonStore daemons, TimeProvider time) {
    public async Task<int> HandleAsync(string[] args) {
        if (args.Length < 2) {
            await Console.Error.WriteLineAsync("Usage: kcap config <show|set|unset> [key] [value]");

            return 1;
        }

        var subcommand = args[1];
        var skipProbe  = args.Contains("--no-probe");

        return subcommand switch {
            "show"                        => await Show(),
            "set" when args.Length >= 4   => await Set(args[2], args[3], skipProbe),
            "set"                         => SetUsage(),
            "unset" when args.Length >= 3 => await Unset(args[2]),
            "unset"                       => UnsetUsage(),
            _                             => UnknownSubcommand(subcommand)
        };
    }

    async Task<int> Show() {
        var profileConfig = await AppConfig.LoadProfileConfig(config);
        var json          = JsonSerializer.Serialize(profileConfig, ProfileConfigJsonContextIndented.Default.ProfileConfig);
        await Console.Out.WriteLineAsync(json);
        await Console.Out.WriteLineAsync();
        await Console.Out.WriteLineAsync($"  Path: {AppConfig.GetConfigPath(config)}");

        // Telemetry is machine-scoped (see TryApplyTelemetry), so it isn't part of the profile
        // JSON above. Reporting the Reason alongside the state is what lets a user with an
        // inherited DO_NOT_TRACK tell that apart from their own `config set telemetry off`.
        var decision = TelemetrySettings.Resolve(config, TelemetryState.PersistedEnabled(config), telemetry.Host, telemetry.Unsaved);
        await Console.Out.WriteLineAsync($"  Telemetry: {(decision.Enabled ? "on" : "off")} (source: {decision.Reason})");

        if (profileConfig.Managed.AllKeys is { Count: > 0 } managed) {
            await Console.Out.WriteLineAsync();
            await Console.Out.WriteLineAsync($"  Managed by your organization ({string.Join(", ", profileConfig.Managed.Origins)}):");
            foreach (var key in managed) await Console.Out.WriteLineAsync($"    {key}");
        }

        return 0;
    }

    /// <summary>The line refusing a change to <paramref name="key"/> on <paramref name="profile"/>, or null
    /// when the key is the user's to change.</summary>
    internal static string? ManagedRefusal(ProfileConfig effective, string profile, string key) =>
        effective.Managed.ManagesProfileKey(profile, key)
            ? $"{key} is managed by your organization on profile '{profile}', so it cannot be changed here."
            : null;

    async Task<int> Set(string key, string value, bool skipProbe) {
        var effective = await AppConfig.LoadProfileConfig(config);
        if (ManagedRefusal(effective, effective.ActiveName, key) is { } refusal) {
            await Console.Error.WriteLineAsync(refusal);

            return 1;
        }

        // Telemetry consent is a property of the machine, not of whichever profile happens to be
        // active — switching profiles must never silently re-enable reporting. So it is
        // special-cased ahead of the profile load, the same way server_url is normalized below.
        if (TryApplyTelemetry(key, value)) {
            await Console.Out.WriteLineAsync(
                $"Set telemetry = {(TelemetryState.PersistedEnabled(config) is true ? "on" : "off")} (machine-wide)");

            return 0;
        }

        if (key == "server_url") {
            var result = await ServerUrlNormalizer.NormalizeAsync(
                value, skipProbe, CancellationToken.None, ServerUrlNormalizer.ProbeWith(http));

            if (result.Warning is not null)
                await Console.Error.WriteLineAsync($"Warning: {result.Warning}");

            value = result.Url;
        }

        var     profileName = "default";
        Profile updated     = new();

        await ConfigMutator.MutateAsync(config, c => {
            profileName = effective.ActiveName;
            updated     = ApplySet(c.Profiles.GetValueOrDefault(profileName) ?? new Profile(), key, value);

            return c with { Profiles = new Dictionary<string, Profile>(c.Profiles) { [profileName] = updated } };
        });

        // Echo what was STORED, not what was typed: flows.reviewer_vendor is canonicalized on the way
        // in, and confirming "Set flows.reviewer_vendor = Codex" while holding "codex" invites a bug
        // report about a value that is actually correct.
        var stored = key == "flows.reviewer_vendor" ? ReviewerVendors.Normalize(value) : value;

        await Console.Out.WriteLineAsync($"Set {key} = {stored} (profile: {profileName})");

        // Advisory only, and deliberately after the success line: the server owns the authoritative
        // vendor list, so an unrecognized token here is a typo hint, not a rejection — refusing it
        // would break the first user of a vendor newer than their CLI.
        if (key == "flows.reviewer_vendor" && !ReviewerVendors.IsKnown(stored))
            await Console.Error.WriteLineAsync(
                $"Warning: '{stored}' is not a vendor this kcap version knows ({ReviewerVendors.Tokens}); " +
                "the server has the authoritative list and will reject an unknown vendor at start time.");

        if (key == "daemon.max_agents" && updated.Daemon is { } daemon) {
            // The running daemon is named by the effective profile, which a managed daemon.name can set.
            var name = DaemonNameResolver.Resolve([], effective.Profiles.GetValueOrDefault(profileName)?.Daemon?.Name);
            await Console.Out.WriteLineAsync(
                await ApplyCapacityLiveAsync(new LocalControlOps(daemons, name, time), name, daemon.MaxAgents ?? DaemonSettings.DefaultMaxAgents, CancellationToken.None));
        }

        return 0;
    }

    // A daemon launched with --max-agents takes that flag over the profile at every start.
    const string FlagPrecedence = "A --max-agents flag in the daemon's launch command overrides it at startup.";

    /// <summary>
    /// Hands a new capacity to the running daemon, which applies it without a restart — a restart ends
    /// every hosted agent. Returns the line telling the user where the value took effect.
    /// </summary>
    internal static async Task<string> ApplyCapacityLiveAsync(ILocalControlOps ops, string daemonName, int maxAgents, CancellationToken ct) {
        try {
            var ack = await ops.PutDaemonSettingsAsync(new DaemonSettingsPutDto(maxAgents), ct);

            return ack.Ok
                ? $"Applied to running daemon '{daemonName}'; no restart needed. {FlagPrecedence}"
                : $"Daemon '{daemonName}' refused the value ({ack.Reason}); it keeps {ack.MaxAgents?.ToString(CultureInfo.InvariantCulture) ?? "its current capacity"}.";
        } catch (LocalControlOpsException ex) when (ex.Reason == "daemon_unreachable") {
            return $"Daemon '{daemonName}' is not running; it reads the new value when it starts. {FlagPrecedence}";
        } catch (LocalControlOpsException ex) when (ex.Reason == "daemon_rejected") {
            return $"Daemon '{daemonName}' cannot take the value live; it reads it when it restarts " +
                   $"(`kcap daemon restart --name {daemonName} --when-idle` waits for its agents to finish). {FlagPrecedence}";
        } catch (LocalControlOpsException ex) {
            return $"Could not confirm the new value with daemon '{daemonName}' ({ex.Reason}); `kcap daemon status` shows its capacity.";
        }
    }

    async Task<int> Unset(string key) {
        var effective = await AppConfig.LoadProfileConfig(config);
        if (ManagedRefusal(effective, effective.ActiveName, key) is { } refusal) {
            await Console.Error.WriteLineAsync(refusal);

            return 1;
        }

        var profileName = "default";

        await ConfigMutator.MutateAsync(config, c => {
            profileName = effective.ActiveName;
            var profile = ApplyUnset(c.Profiles.GetValueOrDefault(profileName) ?? new Profile(), key);

            return c with { Profiles = new Dictionary<string, Profile>(c.Profiles) { [profileName] = profile } };
        });

        await Console.Out.WriteLineAsync($"Unset {key} (profile: {profileName})");

        return 0;
    }

    /// <summary>
    /// Handles the machine-scoped <c>telemetry</c> key. Unlike every other config key, telemetry
    /// consent is deliberately NOT stored in the active <see cref="Profile"/>: it is a decision
    /// about the machine being measured, not about whichever workspace happens to be selected, and
    /// having it flip when a person switches profiles would be surprising at best and a dark
    /// pattern at worst. So it is intercepted here, ahead of <see cref="ApplySet"/> and the profile
    /// load, the same way <c>server_url</c> is intercepted in <see cref="Set"/> for normalisation.
    /// Returns false for any other key so <see cref="Set"/> falls through to the profile path
    /// unchanged, and <see cref="ApplySet"/> itself never learns the key exists.
    /// </summary>
    public bool TryApplyTelemetry(string key, string value) {
        if (key != "telemetry") return false;

        var enabled = TryParseTelemetryToggle(value)
            ?? throw new ArgumentException($"Invalid value for telemetry: '{value}'. Must be on or off.");

        // SwitchOff saves the opt-out itself, after stopping this process and before reporting the switch.
        if (enabled) TelemetryState.SetEnabled(true, config);
        else telemetry.SwitchOff(config, UsageDataVia.CliConfig);

        return true;
    }

    /// <summary>
    /// Saves a <c>telemetry</c> toggle before the facade starts, where the facade must start under it: an off on a
    /// device not yet sending, so this run mints no id, shows no notice and queues no <c>first_run</c>; an on that ends
    /// a saved opt-out, so this run can report it. An off on a device already sending is left to
    /// <see cref="TryApplyTelemetry"/>, which saves it and then reports it.
    /// </summary>
    /// <returns>Whether it ended a saved opt-out.</returns>
    internal static bool PreApplyTelemetry(bool enabled, ConfigRoot config) {
        var saved = TelemetryState.TryRead(config);
        if (!enabled) {
            var sending = saved is { Enabled: not false, NoticeShown: true } && TelemetryDeviceId.ReadPersisted(config) is not null;
            if (!sending) TelemetryState.SetEnabled(false, config);
            return false;
        }

        return saved is { Enabled: false } && TelemetryState.SetEnabled(true, config);
    }

    /// <summary>
    /// Pure recognizer for the "telemetry" value vocabulary. Shared by <see cref="TryApplyTelemetry"/>
    /// (which throws on an unrecognized value — invalid input is this command's problem to report)
    /// and Program.cs's pre-start short-circuit (which must NOT throw: an
    /// invalid value there is reported normally once the command actually dispatches). Returns
    /// null for anything unrecognized.
    /// </summary>
    internal static bool? TryParseTelemetryToggle(string value) =>
        value.Trim().ToLowerInvariant() switch {
            "on" or "true" or "1" or "yes"  => true,
            "off" or "false" or "0" or "no" => false,
            _                                => null,
        };

    /// <summary>
    /// Applies a single <c>key = value</c> update to a <see cref="Profile"/>. Pure function, exposed for testing.
    /// Throws <see cref="ArgumentException"/> on unknown keys or invalid values.
    /// </summary>
    public static Profile ApplySet(Profile profile, string key, string value) =>
        key switch {
            "server_url" => profile with { ServerUrl = value },
            "daemon.name" => profile with { Daemon = (profile.Daemon ?? new DaemonSettings()) with { Name = value } },
            "daemon.max_agents" when int.TryParse(value, out var n) && n >= 0 => profile with { Daemon = (profile.Daemon ?? new DaemonSettings()) with { MaxAgents = n } },
            "daemon.max_agents" => throw new ArgumentException($"Invalid value for daemon.max_agents: '{value}'. Must be 0 (unlimited) or a positive integer."),
            "daemon.claude_path" when !string.IsNullOrEmpty(value) => profile with { Daemon = (profile.Daemon ?? new DaemonSettings()) with { ClaudePath = value } },
            "daemon.claude_path" => throw new ArgumentException("Invalid value for daemon.claude_path: must not be empty."),
            "daemon.codex_path" when !string.IsNullOrEmpty(value) => profile with { Daemon = (profile.Daemon ?? new DaemonSettings()) with { CodexPath = value } },
            "daemon.codex_path" => throw new ArgumentException("Invalid value for daemon.codex_path: must not be empty."),
            "daemon.auto_resume" when bool.TryParse(value, out var b) => profile with { Daemon = (profile.Daemon ?? new DaemonSettings()) with { AutoResume = b } },
            "daemon.auto_resume" => throw new ArgumentException($"Invalid value for daemon.auto_resume: '{value}'. Must be true or false."),
            "update_check" when bool.TryParse(value, out var b) => profile with { UpdateCheck = b },
            "update_check" => throw new ArgumentException($"Invalid value for update_check: '{value}'. Must be true or false."),
            "disable_session_guidelines" when bool.TryParse(value, out var b) => profile with { DisableSessionGuidelines = b },
            "disable_session_guidelines" => throw new ArgumentException($"Invalid value for disable_session_guidelines: '{value}'. Must be true or false."),
            "disable_memory_index" when bool.TryParse(value, out var b) => profile with { DisableMemoryIndex = b },
            "disable_memory_index" => throw new ArgumentException($"Invalid value for disable_memory_index: '{value}'. Must be true or false."),
            "disable_coordination_notices" when bool.TryParse(value, out var b) => profile with { DisableCoordinationNotices = b },
            "disable_coordination_notices" => throw new ArgumentException($"Invalid value for disable_coordination_notices: '{value}'. Must be true or false."),
            "disable_first_run_notice" when bool.TryParse(value, out var b) => profile with { DisableFirstRunNotice = b },
            "disable_first_run_notice" => throw new ArgumentException($"Invalid value for disable_first_run_notice: '{value}'. Must be true or false."),
            "disable_workitems_nudge" when bool.TryParse(value, out var b) => profile with { DisableWorkItemsNudge = b },
            "disable_workitems_nudge" => throw new ArgumentException($"Invalid value for disable_workitems_nudge: '{value}'. Must be true or false."),
            "disable_nextwork_nudge" when bool.TryParse(value, out var b) => profile with { DisableNextWorkNudge = b },
            "disable_nextwork_nudge" => throw new ArgumentException($"Invalid value for disable_nextwork_nudge: '{value}'. Must be true or false."),
            "disable_plans_nudge" when bool.TryParse(value, out var b) => profile with { DisablePlansNudge = b },
            "disable_plans_nudge" => throw new ArgumentException($"Invalid value for disable_plans_nudge: '{value}'. Must be true or false."),
            "disable_relative_worktrees_nudge" when bool.TryParse(value, out var b) => profile with { DisableRelativeWorktreesNudge = b },
            "disable_relative_worktrees_nudge" => throw new ArgumentException($"Invalid value for disable_relative_worktrees_nudge: '{value}'. Must be true or false."),
            "disable_harness_nudge" when bool.TryParse(value, out var b) => profile with { DisableHarnessNudge = b },
            "disable_harness_nudge" => throw new ArgumentException($"Invalid value for disable_harness_nudge: '{value}'. Must be true or false."),
            "disable_repo_instructions_upload" when bool.TryParse(value, out var b) => profile with { DisableRepoInstructionsUpload = b },
            "disable_repo_instructions_upload" => throw new ArgumentException($"Invalid value for disable_repo_instructions_upload: '{value}'. Must be true or false."),
            "git_hook" when bool.TryParse(value, out var b) => profile with { GitHook = b },
            "git_hook" => throw new ArgumentException($"Invalid value for git_hook: '{value}'. Must be true or false."),
            "import_past_sessions" when bool.TryParse(value, out var b) => profile with { ImportPastSessions = b },
            "import_past_sessions" => throw new ArgumentException($"Invalid value for import_past_sessions: '{value}'. Must be true or false."),
            "use_provider_api_key" when bool.TryParse(value, out var b) => profile with { UseProviderApiKey = b },
            "use_provider_api_key" => throw new ArgumentException($"Invalid value for use_provider_api_key: '{value}'. Must be true or false."),
            "default_visibility" when value is "private" or "project" or "org_public" or "public" => profile with { DefaultVisibility = value },
            "default_visibility" => throw new ArgumentException("Invalid value. Must be: private, project, org_public, or public"),
            "excluded_repos" => profile with { ExcludedRepos = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) },
            "allowed_repos"  => profile with { AllowedRepos  = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) },
            "flows.reviewer_vendor" when !string.IsNullOrWhiteSpace(value) =>
                profile with { Flows = (profile.Flows ?? new FlowsSettings()) with { ReviewerVendor = ReviewerVendors.Normalize(value) } },
            "flows.reviewer_vendor" => throw new ArgumentException(
                "Invalid value for flows.reviewer_vendor: must not be empty. Use 'kcap config unset flows.reviewer_vendor' to remove it."),
            "skills.auto_sync" when bool.TryParse(value, out var b) =>
                profile with { Skills = (profile.Skills ?? new SkillsSettings()) with { AutoSync = b } },
            "skills.auto_sync" => throw new ArgumentException($"Invalid value for skills.auto_sync: '{value}'. Must be true or false."),
            "grok_bot.record" when bool.TryParse(value, out var b) =>
                profile with { GrokBot = (profile.GrokBot ?? new GrokBotSettings()) with { Record = b } },
            "grok_bot.record" => throw new ArgumentException($"Invalid value for grok_bot.record: '{value}'. Must be true or false."),
            "hosts.telemetry" when HostsSettings.IsValid(value) =>
                profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { Telemetry = value.Trim() } },
            "hosts.npm_registry" when HostsSettings.IsValid(value) =>
                profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { NpmRegistry = value.Trim() } },
            "hosts.docs" when HostsSettings.IsValid(value) =>
                profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { Docs = value.Trim() } },
            "hosts.install_base" when HostsSettings.IsValid(value) =>
                profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { InstallBase = value.Trim() } },
            "hosts.install_releases" when HostsSettings.IsValid(value) =>
                profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { InstallReleases = value.Trim() } },
            "hosts.desktop_app_feed" when HostsSettings.IsValid(value) =>
                profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { DesktopAppFeed = value.Trim() } },
            "hosts.telemetry" or "hosts.npm_registry" or "hosts.docs" or "hosts.install_base" or "hosts.install_releases" or "hosts.desktop_app_feed" =>
                throw new ArgumentException($"Invalid value for {key}: '{value}'. Must be an absolute http or https URL."),
            _ => throw new ArgumentException($"Unknown config key: {key}")
        };

    /// <summary>
    /// Applies a single key removal to a <see cref="Profile"/>. Pure function, exposed for testing.
    /// Throws <see cref="ArgumentException"/> on unknown or non-unsettable keys.
    /// </summary>
    public static Profile ApplyUnset(Profile profile, string key) =>
        key switch {
            "flows.reviewer_vendor" => profile with { Flows = (profile.Flows ?? new FlowsSettings()) with { ReviewerVendor = null } },
            "skills.auto_sync" => profile with { Skills = (profile.Skills ?? new SkillsSettings()) with { AutoSync = null } },
            "grok_bot.record" => profile with { GrokBot = (profile.GrokBot ?? new GrokBotSettings()) with { Record = null } },
            "daemon.auto_resume" => profile with { Daemon = (profile.Daemon ?? new DaemonSettings()) with { AutoResume = null } },
            "hosts.telemetry" => profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { Telemetry = null } },
            "hosts.npm_registry" => profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { NpmRegistry = null } },
            "hosts.docs" => profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { Docs = null } },
            "hosts.install_base" => profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { InstallBase = null } },
            "hosts.install_releases" => profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { InstallReleases = null } },
            "hosts.desktop_app_feed" => profile with { Hosts = (profile.Hosts ?? new HostsSettings()) with { DesktopAppFeed = null } },
            "git_hook" => profile with { GitHook = null },
            "import_past_sessions" => profile with { ImportPastSessions = null },
            _ => throw new ArgumentException($"Unknown or non-unsettable config key: {key}")
        };

    static int SetUsage() {
        Console.Error.WriteLine("Usage: kcap config set <key> <value> [--no-probe]");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Keys:");
        Console.Error.WriteLine("  server_url                  Server URL");
        Console.Error.WriteLine("  daemon.name                 Daemon name");
        Console.Error.WriteLine("  daemon.max_agents           Max concurrent hosted coding agents (0 = unlimited)");
        Console.Error.WriteLine("  daemon.claude_path          Path to claude binary (default: claude)");
        Console.Error.WriteLine("  daemon.codex_path           Path to codex binary (default: codex)");
        Console.Error.WriteLine("  daemon.auto_resume          Resume hosted agents after a daemon restart (true/false, default true)");
        Console.Error.WriteLine("  update_check                All kcap update nudging: stderr hint, server headers (banner/notification), in-agent nudge (true/false)");
        Console.Error.WriteLine("  default_visibility          Default session visibility (private, project, org_public, public)");
        Console.Error.WriteLine("  disable_session_guidelines  Skip injecting recurring-lessons context at SessionStart (true/false)");
        Console.Error.WriteLine("  disable_workitems_nudge     Skip injecting the work-items nudge at SessionStart (true/false)");
        Console.Error.WriteLine("  disable_nextwork_nudge      Skip the next-work list at SessionStart, the completion nudge and the kcap-workitems MCP rule to present next work, from the next session (true/false)");
        Console.Error.WriteLine("  disable_first_run_notice    Skip the one-shot notice in the first session after setup (true/false)");
        Console.Error.WriteLine("  disable_coordination_notices  Skip injecting coordination notices (others' overlapping work) at SessionStart (true/false)");
        Console.Error.WriteLine("  disable_harness_nudge       Skip new-harness setup nudges (in-session + CLI stderr) (true/false)");
        Console.Error.WriteLine("  disable_relative_worktrees_nudge  Skip the SessionStart nudge to use relative worktree links in a sandbox (true/false)");
        Console.Error.WriteLine("  disable_repo_instructions_upload  Skip uploading the repo's CLAUDE.md, AGENTS.md and GEMINI.md (origin/HEAD, with imports) for evals (true/false)");
        Console.Error.WriteLine("  use_provider_api_key        Keep ANTHROPIC_API_KEY/OPENAI_API_KEY in headless agent spawns (true/false)");
        Console.Error.WriteLine("  excluded_repos              Excluded repos, comma-separated (owner/repo,local~/folder)");
        Console.Error.WriteLine("  allowed_repos               Capture only these repos, comma-separated (owner/repo,local~/folder); empty allows all");
        Console.Error.WriteLine("  flows.reviewer_vendor       Preferred review-flow reviewer vendor (used only when the definition names none)");
        Console.Error.WriteLine("  skills.auto_sync            Background skills refresh at Claude session start (true/false, default false)");
        Console.Error.WriteLine("  grok_bot.record             The daemon records this computer's Grok Bot chats (true/false, default false)");
        Console.Error.WriteLine("  hosts.telemetry             PostHog host usage data is sent to (default https://phog.kurrent.io)");
        Console.Error.WriteLine("  hosts.npm_registry          npm registry the update check reads, with its _authToken from ~/.npmrc (default https://registry.npmjs.org/)");
        Console.Error.WriteLine("  hosts.docs                  Base of the documentation links kcap prints (default https://capacitor.kurrent.io/docs/)");
        Console.Error.WriteLine("  hosts.install_base          Host of the script installer's manifests (default https://www.kurrent.io)");
        Console.Error.WriteLine("  hosts.install_releases      Host of the script installer's release archives (default GitHub releases)");
        Console.Error.WriteLine("  hosts.desktop_app_feed      The desktop app's update feed (default the kurrent.io feed for this platform)");
        Console.Error.WriteLine("  git_hook                    Setup installs the global git hook that records commits (true/false, default true)");
        Console.Error.WriteLine("  import_past_sessions        Setup imports past sessions: true without asking, false never; unset asks");
        Console.Error.WriteLine("  telemetry                   Anonymous CLI usage reporting, machine-wide (on/off)");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Flags:");
        Console.Error.WriteLine("  --no-probe                  Skip the reachability check when setting server_url");

        return 1;
    }

    static int UnsetUsage() {
        Console.Error.WriteLine("Usage: kcap config unset <key>");

        return 1;
    }

    static int UnknownSubcommand(string subcommand) {
        Console.Error.WriteLine($"Unknown config subcommand: {subcommand}");

        return 1;
    }
}
