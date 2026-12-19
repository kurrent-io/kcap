using System.Reflection;
using Capacitor.Cli;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Commands.Capture;
using Capacitor.Cli.Commands.Harness;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.FirstRun;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;
using Microsoft.Extensions.DependencyInjection;
using ReviewCommand = Capacitor.Cli.Commands.ReviewCommand;
using ReviewLaunchBuilder = Capacitor.Cli.Core.Commands.ReviewLaunchBuilder;
using WatchCommand = Capacitor.Cli.Commands.WatchCommand;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.Recording;

HookTiming.Begin(args, Environment.GetEnvironmentVariable);

// Ahead of every Console.SetOut: on a console, setting the encoding discards whatever writer Console.Out holds.
WindowsConsoleOutput.UseUnicode(args);

if (args.Length < 1) {
    await PrintUsage();

    return 1;
}

var command = args[0];

// Ahead of everything else, so the original status line sees the environment Claude gave it.
if (command == "statusline")
    return await ClaudeStatusLineEntry.RunAsync(args, () => AccountStore.Beside(DaemonStore.FromEnvironment()), CancellationToken.None);

NestedHarness.ShedInheritedHosting();

// `skills sync --auto` outlives the hook that spawned it, and that hook closes the pipe read ends as
// it exits: a write afterwards lands on a dead fd and can take the sync down with it. The writers
// are replaced HERE rather than at dispatch because config and profile resolution sit in between and
// both can warn.
if (args is ["skills", "sync", ..] && args.Contains("--auto")) {
    Console.SetOut(TextWriter.Null);
    Console.SetError(TextWriter.Null);
}

// Daemon-only borrowed-review context mode. This exact invocation is dispatched before server URL
// resolution and update checks so the sidecar reader has no backend, auth, Git, or config authority.
if (args is ["mcp", "review"] &&
    Environment.GetEnvironmentVariable(McpReviewContextServer.ModeEnvVar) == "1")
    return await McpReviewContextServer.RunAsync(
        Environment.GetEnvironmentVariable(McpReviewContextServer.UrlEnvVar));

// Interactive commands block on synchronous Spectre.Console prompts. Install a
// signal + parent-liveness safety net so an abandoned prompt (closed terminal,
// killed launching agent, detached pseudo-console) can't orphan this process
// alive — the reported stray `kcap.exe` after `kcap setup` is exited partway.
//
// Armed here, before ResolveForRepo/update-check, on purpose: those can block
// for seconds (git remote lookup, npm registry), and StartParentWatchdog refuses
// to arm if the parent is already gone. Installing later leaves a window where
// the launching agent can exit during that startup work — the watchdog then
// never starts and the very first prompt still orphans us.
// The detached remainder import (setup's background child) must OUTLIVE the setup parent. Detach it
// HERE — before the potentially slow profile/repo resolution in the import case — so a parent exit
// and terminal close during startup can't SIGHUP-kill it before it reaches setsid. Skipping the
// interactive lifetime also drops its parent-liveness watchdog, which would Exit(130) the child
// ~3s after setup returns; a detached import has no terminal, prompts or Ctrl-C anyway.
var detachedImport = command == "import"
    ? DetachedImportLog.FromEnvironment(Environment.GetEnvironmentVariable)
    : null;
StreamWriter? detachedImportLog = null;
if (detachedImport is not null) {
    detachedImportLog = detachedImport.Open();
    Console.SetOut(detachedImportLog);
    Console.SetError(detachedImportLog);
    ProcessHelpers.DetachFromControllingTerminal();
    ProcessHelpers.IgnoreHangup();
}
if (InteractiveLifetime.IsInteractiveCommand(command) && detachedImport is null) {
    InteractiveLifetime.Install();

    if (OperatingSystem.IsWindows()) WindowsConsoleWidth.FitSpectre();
}

// Hook short-circuit: when spawned inside a kcap-launched headless agent
// invocation (e.g., title generation, the eval judge) we don't forward the
// nested session's hook events back into kcap. Scoped to `hook` because
// non-hook commands — notably `kcap mcp judge` running as an MCP server
// child of the eval judge claude process — must actually execute despite
// inheriting KCAP_SKIP=1 from the parent.
//
// Vendor-aware: only Claude and Cursor get the early exit. Codex's hook
// parser rejects empty stdout on SessionStart / Stop ("invalid hook JSON
// output") and requires {"continue":true}, which CodexHookCommand emits.
// Returning 0 with no body would break kcap-launched headless Codex flows
// (CodexCliRunner.cs sets KCAP_SKIP=1) whenever ~/.codex/hooks.json is
// populated, so `kcap hook --codex` runs its handler regardless of
// KCAP_SKIP and the handler owns the output contract.
//
// Runs before ResolveForRepo/update-check so a skipped hook does no work:
// ResolveForRepo can shell out to `git remote -v` and emit warnings, and
// the update-check task hits the npm registry — both pure noise inside a
// nested headless invocation.
if (Environment.GetEnvironmentVariable(HostedAgent.SkipVar) is "1"
 && command == "hook"
 && (args.Contains("--claude") || args.Contains("--cursor") || args.Contains("--copilot") || args.Contains("--gemini") || args.Contains("--kiro") || args.Contains("--pi") || args.Contains("--opencode") || args.Contains("--antigravity") || args.Contains("--mistral-vibe") || args.Contains("--grok") || args.Contains("--muse"))) {
    return 0;
}

// Another vendor's kcap hook run by Grok would record Grok's payload as that vendor's session.
if (command == "hook" && !args.Contains("--grok") && GrokHookEnvironment.IsGrokHook(Environment.GetEnvironmentVariable)) {
    string body;
    try { body = await Console.In.ReadToEndAsync(); } catch { body = ""; }

    if (GrokHookEnvironment.IsGrokPayload(body, Environment.GetEnvironmentVariable)) return 0;

    Console.SetIn(new StringReader(body));
}

// Anchored here, before dispatch: every hook ceiling is relative to it, and anchoring inside a
// handler would inflate the budget by the pre-dispatch work (config load, spool drain) and overshoot
// the true hook ceiling.
// The one clock this process runs on: resolved here and registered, so nothing downstream reads
// the ambient one.
var time   = TimeProvider.System;
var clock  = new HookClock(time);
var isHook = command == "hook";

// Resolved once here and passed onward; nothing downstream resolves a root for itself.
var home = UserHome.FromEnvironment();

// Muse runs a hook with a cleared environment, so a hosted session's marker supplies the daemon's root and server.
var museHook = MuseHookConnection.None;
if (isHook && args.Contains("--muse")) {
    string body;
    try { body = await Console.In.ReadToEndAsync(); } catch { body = ""; }

    Console.SetIn(new StringReader(body));
    museHook = MuseHookConnection.Resolve(body, home, Environment.GetEnvironmentVariable);
}

var config  = museHook.ConfigRootOr(ConfigRoot.FromEnvironment);
var workdir = WorkingDirectory.FromProcess();

HookTiming.Open(config.Path("logs"));

// git runs this after every commit on the machine, so it resolves no server, profile or update.
if (command == "git-hook") return await GitHook.RunAsync(GitHookInvocation.Current(args[1..], workdir), config, time);

// Claude kills a SessionEnd hook after 1.5 s (ClaudeSessionEndHandoff), so the hand-off sits
// ahead of ResolveServerUrl's git probes and the global spool drain, each of which can spend it.
string? claudeHookBody = null;
var claudeSideFlags   = isHook && args.Contains("--claude") ? ClaudeSideHooks.Requested(args).ToList() : [];
var claudeSideOutputs = new List<string>();
var claudeSideExit    = 0;
if (isHook && args.Contains("--claude")) {
    try { claudeHookBody = await Console.In.ReadToEndAsync(); } catch { claudeHookBody = ""; }

    HookTiming.DescribeFrom(claudeHookBody);
    HookTiming.Mark("stdin");

    if (args.Contains(ClaudeTitlePrompt.Flag)) {
        var titleOutput = new StringWriter();
        var titled = ClaudeTitlePrompt.Handle(claudeHookBody, config, WatcherPaths.FromEnvironment(config),
            ClaudeStatusLineCommand.PosixShell(Environment.GetEnvironmentVariable), titleOutput, Console.Error);
        HookTiming.Mark("title-prompt");

        claudeSideOutputs.Add(titleOutput.ToString());
        claudeSideExit = titled;
    }

    // Every prompt waits on this hook, so a session never armed skips it before the profile's git probes.
    if (args.Contains(ClaudePassNotices.Flag)
     && (ClaudePassNotices.SessionIdOf(claudeHookBody) is not { } promptSession || !new PassNoticeSessions(config).IsArmed(promptSession)))
        claudeSideFlags.Remove(ClaudePassNotices.Flag);

    // Written now unless another side hook may write too, so no later exit can lose it.
    if (claudeSideOutputs.Count > 0 && !claudeSideFlags.Any(ClaudeSideHooks.Writes)) FlushClaudeSideOutputs();

    if ((args.Contains(ClaudeTitlePrompt.Flag) || args.Contains(ClaudePassNotices.Flag)) && claudeSideFlags.Count == 0) return claudeSideExit;

    ClaudeSessionEnv.Persist(claudeHookBody, Environment.GetEnvironmentVariable(ClaudeSessionEnv.EnvFileVar), Console.Error);

    if (ClaudeSessionEndHandoff.ShouldHandOff(args, claudeHookBody) && SessionEndFence.ShouldHold(HostedAgent.FromEnvironment(), ClaudeSessionEndHandoff.SessionIdOf(claudeHookBody)))
        return 0;

    if (ClaudeSessionEndHandoff.IsDetached(args)) {
        ClaudeSessionEndHandoff.EnterDetached(claudeHookBody, config);
    } else if (ClaudeSessionEndHandoff.ShouldHandOff(args, claudeHookBody) && ClaudeSessionEndHandoff.TrySpawn(args, claudeHookBody, config, SystemProcessStarter.Instance, ClaudeSessionEndProcess.Live())) {
        HookTiming.Mark("session-end-handoff");

        return 0;
    }
}

// The refresh continuation was spawned inside a hook's process group and must leave it before the
// repository probe below, or the host kills it with the hook at the ceiling.
var isRefreshHandoff = RefreshTokenHandoff.IsDetached(command, args);
if (isRefreshHandoff) RefreshTokenHandoff.EnterDetached();

// KCAP_DAEMONS_DIR is dead to the process from this line on.
var daemonPaths = DaemonStore.FromEnvironment();

var serverEnv = museHook.Apply(ProfileOverrides.FromEnvironment());
var machineEnv = MachineAuth.FromEnvironment();
var endpoints  = AuthEndpoints.FromEnvironment();

var localRoot      = LocalRoot.FromEnvironment(home);
var localEndpoints = LocalEndpoints.Read(localRoot);

var profiles = museHook.Bind(await AppConfig.ResolveForRepo(args, config, serverEnv, localEndpoints, workdir, gitTimeoutMs: isHook || isRefreshHandoff ? 1000 : 5000));
HookTiming.Mark("profile");

if (museHook.MissingProfileWarning(profiles) is { } missingProfile) {
    Console.Error.WriteLine(missingProfile);

    return 0;
}

var baseUrl  = profiles.Resolution.ServerUrl;

// An app-spawned CLI child must not emit CLI-labeled telemetry nor consume the one-time privacy
// notice on an invisible stderr. Consume-and-REMOVE before anything can spawn, so no grandchild
// (detached daemon, hosted agents) observes the marker.
var telemetryStartup = TelemetryStartup.FromEnvironment(command, baseUrl, endpoints.SignupUrl) with {
    Unsaved     = CommandUsageData.For(command, args, config, localRoot, Capacitor.Cli.LocalEdition.LocalPlatform.Current().SupportsLocalEdition),
    Endpoint    = HostsSettings.EffectiveTelemetry(profiles.Effective?.Hosts),
    Edition     = ServerEditions.For(baseUrl, localEndpoints),
    ProfileName = profiles.Name,
};

// Composition root. Every context resolved above is registered once here; the dispatch switch below
// asks for a command rather than handing each one its arguments.
var services = new ServiceCollection()
    .AddCapacitorCli(
        config, home, workdir, daemonPaths, profiles, serverEnv, machineEnv, endpoints, clock, baseUrl,
        telemetryStartup, localRoot);

await using var sp = services.BuildValidated();

TCommand Run<TCommand>() where TCommand : notnull => sp.GetRequiredService<TCommand>();

void FlushClaudeSideOutputs() {
    if (claudeSideOutputs.Count == 0) return;

    if (ClaudeHookOutput.Merge(claudeSideOutputs, Console.Error) is { } merged) Console.Out.WriteLine(merged);
    claudeSideOutputs.Clear();
}

ISessionsApi Api() => sp.GetRequiredService<ISessionsApi>();

// Telemetry: started once the server URL is known (it decides the `organization` group) and
// torn down from ProcessExit, which observes the exit code returned by top-level Main. Every
// call swallows, so nothing here can fail a command.
//
// Deliberately ahead of the update-notice try/finally below: this is process setup, and the
// ProcessExit handler outlives that block anyway.
var commandStart = time.GetTimestamp();

var commandHelp = args.Skip(1).Any(a => a is "--help" or "-h");

// An unrecognised value is left for ConfigCommand to report; a help request, or a managed setting the command refuses,
// saves nothing.
var telemetryToggle = !commandHelp && args.Length >= 4 && command == "config" && args[1] == "set" && args[2] == "telemetry"
                      && TelemetryConfigured.From(config).Managed is null
    ? ConfigCommand.TryParseTelemetryToggle(args[3])
    : null;
var switchedOn = telemetryToggle is { } toggle && ConfigCommand.PreApplyTelemetry(toggle, config);

var telemetry = sp.GetRequiredService<CliTelemetry>();

// TokenStore.LoadForProfileAsync is the LOCAL read — deliberately not the refreshing one, which can
// go to the network. `logged_in` is a cheap fact about disk, never a reason to make a request on the
// command path, and it is skipped for denylisted commands (chiefly `hook`, thousands of invocations
// a day on the agent's critical path) whose facade is off anyway.
if (telemetry.Enabled) {
    var loggedIn = false;
    try { loggedIn = await sp.GetRequiredService<TokenStore>().LoadForProfileAsync(profiles.Name) is not null; } catch { /* ignored */ }
    telemetry.AddSharedProperty("logged_in", loggedIn);
}

// After the bag is complete and before dispatch: this shows the one-time privacy notice and queues
// first_run, which is once per device — a property missing from it is missing for good.
telemetry.Announce(config);
if (switchedOn) telemetry.SwitchedOn(UsageDataVia.CliConfig);
// MCP use recorded before an opt-out must not go out with the run that saves it.
if (telemetryToggle != false) McpTelemetry.SendDue(telemetry, config, time);
HookTiming.Mark("services");

AppDomain.CurrentDomain.ProcessExit += (_, _) => {
    // Environment.Exit runs no `finally` and no `using` disposal, so a leg that ends that way has no
    // other chance to tell a waiting browser it has stopped. Ahead of the telemetry flush because both
    // spend the runtime's one exit budget and only this one is holding a page open; the notice claims
    // once, so a leg that already sent stays silent and a process with none armed is a no-op.
    FirstRunInterruptRelinquish.RunBeforeExit(InteractiveLifetime.ExitNoticeBudget);

    telemetry.Funnel.Interrupted(Environment.ExitCode);
    telemetry.RecordCommand(command, args, Environment.ExitCode, CommandTiming.ElapsedMs(commandStart, time));
    telemetry.FlushAndClose().GetAwaiter().GetResult();
    HookTiming.Mark("telemetry-flush");
};

// Everything from here to the end of command dispatch — including the --help,
// per-command-help, and no-server-configured early exits below — runs inside this
// try/finally so the deterministic exit-time update notice (UpdateNotice.FlushAsync)
// fires on every path out of the command, not just the ones that fall through the
// switch. UpdateNotice.IsHumanFacing is the suppression predicate (hooks, mcp, watch,
// the foreground daemon, update/uninstall themselves, --no-update-check) — it decides
// per-invocation whether FlushAsync does anything at all.
try {

if (command is "--help" or "-h" or "help") {
    await PrintUsage();

    return 0;
}

// Per-command help: kcap <command> --help / -h
if (commandHelp) {
    return await PrintCommandHelp(command == "artefact" ? "page" : command);
}

// Commands that don't need a server URL
// report-version: a no-server host must still hit ReportVersionCommand.HandleAsync's own
// fail-open logic and return 0 silently, per its doc comment — never the generic
// "No server configured" exit 1 this gate would otherwise produce.
string[] offlineCommands = ["--help", "-h", "help", "--version", "-v", "logout", "cleanup", "config", "experimental", "daemon", "setup", "local", "status", "harness", "update", "refresh", "plugin", "accounts", "profile", "use", "repos", "login", "ignore", "allow", "remap", "uninstall", "cursor-verify-appendonly", "agent", "report-version", "muse-assistant", "ide", RefreshTokenHandoff.Command];

// `import --discover` reads local transcripts and never calls the server, so it belongs with the
// offline commands — and it is most useful before setup has run, which is exactly when there is no
// server configured. Only that form: a real import obviously needs one.
var offlineDiscover = command == "import" && args.Contains("--discover");

// Ahead of the gate: on a first run the profile has no server yet, and the plan names the one setup
// chose. A plan the runner rejects fails there, never as a scope-less ordinary import.
if (command == "import" && detachedImport is not null
 && Environment.GetEnvironmentVariable(ImportPlan.EnvVar) is { Length: > 0 } importPlanPath) {
    try {
        return await Run<DetachedImportPlanRunner>().RunAsync(importPlanPath, DetachedImportLog.SignalAccepted);
    } finally {
        detachedImportLog?.Dispose();
    }
}

if (baseUrl is null && !offlineCommands.Contains(command) && !offlineDiscover) {
    FlushClaudeSideOutputs();
    Console.Error.WriteLine($"No server configured. Run `kcap setup` or set {ProfileOverrides.UrlVar}.");

    return 1;
}

// last-resort guard around the whole command dispatch. Without it, any
// exception a handler doesn't swallow escapes to the NativeAOT runtime, which
// aborts the process (SIGABRT + a macOS crash report). For a ~1s hook/generator
// the agent spawns, that was happening dozens of times a day. Record the
// exception and exit cleanly instead (fail-open for agent-spawned commands).
try {
switch (command) {
    case "--version" or "-v": {
        var version = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?
            .InformationalVersion ?? "unknown";
        await Console.Out.WriteLineAsync($"kcap {version}");

        return 0;
    }
    case "grok-bot":
        return await Run<GrokBotWatchCommand>().HandleAsync(args);
    case "export":
        return await Run<ExportCommand>().Handle(args);
    case "errors": {
        var useChain     = args.Contains("--chain");
        var errSessionId = ResolveSessionId(args, skipCount: 1);

        if (errSessionId is null) {
            Console.Error.WriteLine("Usage: kcap errors [--chain] [sessionId]");
            Console.Error.WriteLine("  No session ID provided. Pass one explicitly, or run inside Claude Code / Codex CLI 0.81+.");

            return 1;
        }

        return await Run<ErrorsCommand>().HandleErrors(errSessionId, useChain);
    }
    case "recap": {
        var useChain   = args.Contains("--chain");
        var useFull    = args.Contains("--full");
        var useRepo    = args.Contains("--repo");
        var usePerTurn = args.Contains("--per-turn");
        var useGetTurn = args.Contains("--get-turn");
        var useContinue = args.Contains("--continue");
        var continued   = 0;

        if (useContinue) {
            var previous = PositionalSessionId(args, valueFlags: ["--get-turn"]);

            if (previous is null || useRepo) {
                Console.Error.WriteLine("Usage: kcap recap <sessionId> --continue [--force] [--chain] [--full] [--per-turn] [--get-turn <N>]");
                Console.Error.WriteLine("  --continue needs the id of the session to continue, and does not combine with --repo.");

                return 1;
            }

            continued = await Run<RecapContinuation>().RunAsync(previous, args.Contains("--force"));

            if (continued == RecapContinuation.Refused) return RecapContinuation.Refused;
        }

        if (useRepo) {
            return await Run<RecapCommand>().HandleRepoRecap();
        }

        // --get-turn takes a value (the turn index), so declare it as a value flag
        // or ResolveSessionId would mistake the index for the sessionId.
        var recapSessionId = ResolveSessionId(args, valueFlags: ["--get-turn"]);

        if (recapSessionId is null) {
            Console.Error.WriteLine("Usage: kcap recap [--chain] [--full] [--repo] [--per-turn] [--get-turn <N>] [--continue [--force]] [sessionId]");
            Console.Error.WriteLine("  No session ID provided. Pass one explicitly, or run inside Claude Code / Codex CLI 0.81+.");
            Console.Error.WriteLine("  Use --repo to see recent session summaries for the current repository.");
            Console.Error.WriteLine("  Use --per-turn for a per-turn index, or --get-turn <N> for one turn's transcript.");

            return 1;
        }

        if (useGetTurn && !usePerTurn) {
            var getTurnIdx = args
                .SkipWhile(a => a != "--get-turn")
                .Skip(1)
                .FirstOrDefault(a => !a.StartsWith('-'));

            if (getTurnIdx is null || !int.TryParse(getTurnIdx, out var turnIndex)) {
                Console.Error.WriteLine("Usage: kcap recap --get-turn <turnIndex> [sessionId]");

                return 1;
            }

            var turnCode = await Run<RecapCommand>().HandleGetTurn(recapSessionId, turnIndex);

            return turnCode != 0 ? turnCode : continued;
        }

        var recapCode = usePerTurn
            ? await Run<RecapCommand>().HandlePerTurnRecap(recapSessionId)
            : await Run<RecapCommand>().HandleRecap(recapSessionId, useChain, useFull);

        return recapCode != 0 ? recapCode : continued;
    }
    case "sessions":
        return await Run<SessionsCommand>().HandleAsync(args);
    case "validate-plan": {
        var vpSessionId = ResolveSessionId(args);

        if (vpSessionId is null) {
            Console.Error.WriteLine("Usage: kcap validate-plan [sessionId]");
            Console.Error.WriteLine("  No session ID provided. Pass one explicitly, or run inside Claude Code / Codex CLI 0.81+.");

            return 1;
        }

        return await Run<ValidatePlanCommand>().Handle(vpSessionId);
    }
    case "feedback":
        return await Run<FeedbackCommand>().HandleAsync(args);
    case "eval": {
        // --list-questions is a standalone sub-action; short-circuit.
        if (args.Contains("--list-questions")) {
            return await Run<EvalCommand>().HandleListQuestions();
        }

        var evalSessionId = ResolveSessionId(args, valueFlags: EvalCommand.ValueFlags);

        if (evalSessionId is null) {
            Console.Error.WriteLine("Usage: kcap eval [--model sonnet] [--chain] [--threshold N]");
            Console.Error.WriteLine("                     [--questions <csv> | --skip <csv>] [--baseline-out <path>] [sessionId]");
            Console.Error.WriteLine("       kcap eval --list-questions");
            Console.Error.WriteLine("  No session ID provided. Pass one explicitly, or run inside Claude Code / Codex CLI 0.81+.");

            return 1;
        }

        var evalChain       = args.Contains("--chain");
        var evalModel       = GetArg(args, "--model") ?? "sonnet";
        var evalThreshold   = GetArg(args, "--threshold") is { } ts && int.TryParse(ts, out var parsed)
            ? parsed
            : (int?)null;
        var evalQuestions   = GetArg(args, "--questions");
        var evalSkip        = GetArg(args, "--skip");
        var evalBaselineOut = GetArg(args, "--baseline-out");

        // A value flag with no value would otherwise be silently dropped — the baseline or selection
        // the user asked for skipped, and the run still reported success.
        if (EvalCommand.ValidateValueFlags(args) is { } flagError) {
            Console.Error.WriteLine(flagError);
            return 2;
        }

        return await Run<EvalCommand>().HandleEval(
            evalSessionId, evalModel, evalChain, evalThreshold,
            evalQuestions, evalSkip, evalBaselineOut
        );
    }
    case "generate-whats-done" when args.Length < 2:
        Console.Error.WriteLine("Usage: kcap generate-whats-done <sessionId> [--codex]");

        return 1;
    case "generate-whats-done": {
        var wdSessionId = args[1].Replace("-", "");
        var wdVendor    = args.Contains("--codex") ? "codex" : "claude";

        if (ExpectedServer.Mismatch(Environment.GetEnvironmentVariable, baseUrl!) is { } elsewhere) {
            Console.Error.WriteLine(elsewhere);

            return 1;
        }

        return await Run<WhatsDoneCommand>().HandleGenerateWhatsDone(baseUrl!, wdSessionId, wdVendor);
    }
    // Spawned detached by a watcher stopped before its title was ready. Not in PrintUsage.
    case "generate-title" when args.Length == 4:
        return await Run<GenerateTitleCommand>().HandleAsync(baseUrl!, args[1], args[2], args[3]);
    case "login":
        return await Run<LoginCommand>().HandleAsync(args, baseUrl);
    case "logout": {
        await sp.GetRequiredService<TokenStore>().DeleteAsync();
        await Console.Out.WriteLineAsync("Logged out.");

        return 0;
    }
    case "whoami":
        return await Run<WhoamiCommand>().HandleAsync();
    case "daemon":
        return await Run<DaemonCommands>().HandleAsync(args);
    case "agent":
        return await Run<AgentCommand>().HandleAsync(args, baseUrl);
    case "setup":
        return await Run<SetupCommand>().HandleAsync(args);
    case "local":
        return await Run<LocalCommand>().HandleAsync(args);
    case "muse-assistant":
        return await Run<MuseAssistantCommand>().HandleAsync(args);
    case "plugin":
        return await Run<PluginCommand>().HandleAsync(args);
    case "accounts":
        return await Run<AccountsCommand>().HandleAsync(args);
    case "profile":
        return await Run<ProfileCommand>().HandleAsync(args);
    case "machine":
        return await Run<MachineCommand>().HandleAsync(args);
    case "use":
        return await Run<UseCommand>().HandleAsync(args);
    case "status":
        return await Run<StatusCommand>().HandleAsync(args);
    case "harness":
        return await Run<HarnessCommand>().HandleAsync(args);
    case "config":
        return await Run<ConfigCommand>().HandleAsync(args);
    case "experimental":
        return await Run<ExperimentalCommand>().HandleAsync(args);
    case "ignore":
        return await Run<IgnoreCommand>().HandleAsync(args);
    case "allow":
        return await Run<AllowCommand>().HandleAsync(args);
    case "remap":
        return await Run<RemapCommand>().HandleAsync(args);
    case "repos":
        return await Run<ReposCommand>().HandleAsync(args);
    case "projects":
        return await Run<ProjectsCommand>().HandleList();
    case "project": {
        if (args.Length < 2) {
            Console.Error.WriteLine("Usage: kcap project <slug>");

            return 1;
        }

        return await Run<ProjectsCommand>().HandleDetail(args[1]);
    }
    case "update":
        return await Run<UpdateCommand>().HandleAsync(args);
    case "refresh":
        return await Run<RefreshCommand>().HandleAsync(args);
    case "review": {
        if (args.Length < 2) {
            Console.Error.WriteLine("Usage: kcap review <pr-url-or-shorthand>");
            Console.Error.WriteLine("  Example: kcap review https://github.com/owner/repo/pull/123");
            Console.Error.WriteLine("  Example: kcap review owner/repo#123");

            return 1;
        }

        return await Run<ReviewCommand>().HandleReview(args[1]);
    }
    case "mcp": {
        ClientAgent.Process = ClientAgent.Mcp;
        if (args.Length < 2) {
            Console.Error.WriteLine("Usage: kcap mcp review|judge|sessions|flows|flow-result|memory|workitems|plans|analytics|pages|knowledge|pass …");
            Console.Error.WriteLine("  kcap mcp review [--owner <owner> --repo <repo> --pr <number>]");
            Console.Error.WriteLine("  kcap mcp judge --session <sessionId>");
            Console.Error.WriteLine("  kcap mcp sessions");
            Console.Error.WriteLine("  kcap mcp flows");
            Console.Error.WriteLine("  kcap mcp flow-result   (launched by the daemon for hosted reviewers)");
            Console.Error.WriteLine("  kcap mcp memory");
            Console.Error.WriteLine("  kcap mcp workitems");
            Console.Error.WriteLine("  kcap mcp plans");
            Console.Error.WriteLine("  kcap mcp analytics");
            Console.Error.WriteLine("  kcap mcp pages");
            Console.Error.WriteLine("  kcap mcp knowledge");
            Console.Error.WriteLine("  kcap mcp pass");

            return 1;
        }

        switch (args[1]) {
            case "review": {
                var mcpOwner = GetArg(args, "--owner");
                var mcpRepo  = GetArg(args, "--repo");
                var mcpPr    = GetArg(args, "--pr");

                // Explicit PR args — use directly
                if (mcpOwner is not null && mcpRepo is not null && mcpPr is not null && int.TryParse(mcpPr, out var mcpPrNum)) {
                    return await Run<McpReviewServer>().RunAsync(mcpOwner, mcpRepo, mcpPrNum);
                }

                if (ReviewLaunchBuilder.TryParseBoundPr(Environment.GetEnvironmentVariable(ReviewLaunchBuilder.BoundPrEnvVar),
                        out var boundOwner, out var boundRepo, out var boundPr))
                    return await Run<McpReviewServer>().RunAsync(boundOwner, boundRepo, boundPr);

                // No args — auto-detect from git
                return await Run<McpReviewServer>().RunAutoAsync();
            }
            case "judge": {
                var session = GetArg(args, "--session");
                var run     = GetArg(args, "--run");

                if (string.IsNullOrWhiteSpace(session)) {
                    Console.Error.WriteLine("Usage: kcap mcp judge --session <sessionId> [--run <path>]");

                    return 1;
                }

                return await Run<McpJudgeServer>().RunAsync(session, string.IsNullOrWhiteSpace(run) ? null : run);
            }
            case "sessions":
                return await Run<McpSessionsServer>().RunAsync();
            case "flows":
                return await Run<McpFlowsServer>().RunAsync(GetArg(args, "--driver"));
            case "flow-result":
                return await Run<McpFlowResultServer>().RunAsync();
            case "memory":
                return await Run<McpMemoryServer>().RunAsync();
            case "workitems":
                return await Run<McpWorkItemsServer>().RunAsync();
            case "plans":
                return await Run<McpPlansServer>().RunAsync();
            case "handoff":
                return await Run<McpHandoffServer>().RunAsync();
            case "analytics":
                return await Run<McpAnalyticsServer>().RunAsync();
            // Existing harness configs may still launch `kcap mcp artefacts`.
            case "pages":
            case "artefacts":
                return await Run<McpArtefactsServer>().RunAsync();
            case "sharing":
                return await Run<McpSharingServer>().RunAsync();
            case "knowledge":
                return await Run<McpKnowledgeServer>().RunAsync();
            case "pass":
            {
                // The local read, as for `logged_in` on every other run: never a request on the start-up path.
                var loggedIn = false;
                try { loggedIn = await sp.GetRequiredService<TokenStore>().LoadForProfileAsync(profiles.Name) is not null; } catch { /* ignored */ }

                return await Run<McpPassServer>().RunAsync(config, telemetryStartup, loggedIn);
            }
            default:
                Console.Error.WriteLine($"Unknown mcp subcommand: {args[1]}");

                return 1;
        }
    }
    case "skills": {
        if (args.Length < 2 || args[1] != "sync") {
            Console.Error.WriteLine("Usage: kcap skills sync [--dry-run] [--auto]");
            return 1;
        }
        // --auto silenced its writers at startup, ahead of everything that can warn.
        return await Run<SkillsCommand>().HandleSync(args.Contains("--dry-run"), args.Contains("--auto"));
    }
    case "curate": {
        if (args.Length < 2) {
            Console.Error.WriteLine("Usage: kcap curate apply [--dry-run] [--yes]");
            return 1;
        }
        switch (args[1]) {
            case "apply": {
                var dryRun = args.Contains("--dry-run");
                var yes    = args.Contains("--yes") || args.Contains("-y");
                return await Run<CurateCommand>().HandleApply(dryRun, yes);
            }
            default:
                Console.Error.WriteLine($"Unknown curate subcommand: {args[1]}");
                Console.Error.WriteLine("Usage: kcap curate apply [--dry-run] [--yes]");
                return 1;
        }
    }
    case "memories":
        return await Run<MemoriesCommand>().HandleAsync(args);
    case "page":
    case "artefact":
        return await Run<ArtefactCommand>().HandleAsync(args);

    case "sharing":
        return await Run<SharingCommand>().HandleAsync(args);
    // Not in PrintUsage: both answer as an unknown command does while the server does not offer passes.
    case "pass":
        return await Run<PassCommand>().HandleAsync(args);
    case "message":
        return await Run<MessageCommand>().HandleAsync(args);
    case "cleanup":
        return await Run<CleanupCommand>().HandleCleanup();
    case "uninstall":
        return await Run<UninstallCommand>().HandleAsync(args);
    case "disable": {
        // The sessionId is consumed as a filesystem path component
        // (watcher PID files, disabled marker file). Validate strictly as a
        // GUID to prevent path traversal via crafted positional input.
        var resolved = ResolveSessionId(args);

        if (resolved is null) {
            Console.Error.WriteLine("Usage: kcap disable [sessionId]");
            Console.Error.WriteLine("  No session ID provided. Pass one explicitly, or run inside Claude Code / Codex CLI 0.81+.");

            return 1;
        }

        if (!ArgParsing.TryNormalizeSessionGuid(resolved, out var sessionId)) {
            Console.Error.WriteLine($"Invalid session ID: '{resolved}'");
            Console.Error.WriteLine("  Session ID must be a UUID. Use `kcap recap --repo` to find recent session IDs.");

            return 1;
        }

        if (ExpectedServer.Mismatch(Environment.GetEnvironmentVariable, sp.GetRequiredService<CapacitorServer>().Url) is { } elsewhere) {
            Console.Error.WriteLine(elsewhere);

            return 1;
        }

        return await Run<DisableCommand>().Handle(sessionId, Api, Console.Out, Console.Error);
    }
    case "hide": {
        // The sessionId is forwarded into a server URL path but we keep the
        // same strict GUID validation as `disable` to reject path-traversal
        // characters and slugs uniformly across local-state-mutating commands.
        var resolved = ResolveSessionId(args);

        if (resolved is null) {
            Console.Error.WriteLine("Usage: kcap hide [sessionId]");
            Console.Error.WriteLine("  No session ID provided. Pass one explicitly, or run inside Claude Code / Codex CLI 0.81+.");

            return 1;
        }

        if (!ArgParsing.TryNormalizeSessionGuid(resolved, out var sessionId)) {
            Console.Error.WriteLine($"Invalid session ID: '{resolved}'");
            Console.Error.WriteLine("  Session ID must be a UUID. Use `kcap recap --repo` to find recent session IDs.");

            return 1;
        }

        if (ExpectedServer.Mismatch(Environment.GetEnvironmentVariable, sp.GetRequiredService<CapacitorServer>().Url) is { } elsewhere) {
            Console.Error.WriteLine(elsewhere);

            return 1;
        }

        try {
            await Api().HideSessionAsync(sessionId);
            await Console.Out.WriteLineAsync($"Session {sessionId} hidden (owner-only).");
        } catch (CapacitorApiException ex) {
            Console.Error.WriteLine(ex.Message);

            return 1;
        }

        return 0;
    }
    case "import": {
        var repairCapture = args.Contains("--repair-capture");
        if (repairCapture && CaptureRepairArgs.Validate(args) is { } repairError) {
            Console.Error.WriteLine(repairError);
            return 1;
        }
        if (!repairCapture && args.Contains("--dry-run")) {
            Console.Error.WriteLine("--dry-run requires --repair-capture and an explicit --session ID.");
            return 1;
        }
        // Vendor selection first — quick exit on parse errors so we don't do other work.
        var vsel = VendorSelection.Parse(args);
        if (vsel.HasError) {
            Console.Error.WriteLine(vsel.Error);
            return 1;
        }

        string?   filterCwd     = null;
        string?   filterSession = null;
        var       minLines      = 15;
        DateOnly? since         = null;

        var cwdArgIdx = Array.IndexOf(args, "--cwd");
        if (cwdArgIdx >= 0 && cwdArgIdx + 1 < args.Length) {
            filterCwd = args[cwdArgIdx + 1];
        }

        var sessionArgIdx = Array.IndexOf(args, "--session");
        if (sessionArgIdx >= 0 && sessionArgIdx + 1 < args.Length) {
            filterSession = args[sessionArgIdx + 1];
        }

        var minLinesIdx = Array.IndexOf(args, "--min-lines");
        if (minLinesIdx >= 0 && minLinesIdx + 1 < args.Length && int.TryParse(args[minLinesIdx + 1], out var parsed)) {
            minLines = parsed;
        }

        var sinceIdx = Array.IndexOf(args, "--since");
        if (sinceIdx >= 0 && sinceIdx + 1 < args.Length) {
            if (!DateOnly.TryParseExact(args[sinceIdx + 1], "yyyy-MM-dd", out var parsedSince)) {
                Console.Error.WriteLine("--since must be YYYY-MM-DD");
                return 1;
            }

            since = parsedSince;
        }

        var generateSummaries = args.Contains("--generate-summaries");
        var reimport          = args.Contains("--reimport");
        var skipTitle         = args.Contains("--skip-title");
        var discoverOnly      = args.Contains("--discover");
        var discoverJson      = args.Contains("--json");

        // Silently ignoring it would turn "report as JSON" into a real import, which is the one
        // mistake this flag pair can make that costs something.
        if (discoverJson && !discoverOnly) {
            Console.Error.WriteLine("--json only applies to `kcap import --discover`.");

            return 1;
        }

        // Build sources
        var explicitVendorSelection = vsel.Vendors.Count > 0;
        var sources = SetupCommand.BuildImportSources(
            config, sp.GetRequiredService<HarnessRegistry>(), sp.GetRequiredService<GitProviderRouter>(), time,
            explicitVendorSelection ? vsel.Vendors : null,
            sp.GetRequiredService<AccountStore>().TryLoad(), sp.GetRequiredService<UserHome>());

        if (repairCapture)
            return await Run<CaptureRepairCommand>().HandleAsync(filterSession!, args.Contains("--dry-run"), sources);

        // --- Scope resolution ---
        var profileConfig = profiles.Snapshot;
        // The profile a later import would persist the chosen org to, so this reads it back from
        // the same place.
        var activeProfile = profiles.Name;
        var storedOrg     = profileConfig.Profiles.GetValueOrDefault(activeProfile)?.ImportOrg;

        var currentRepoDetected = await RepositoryDetection.DetectRepositoryAsync(sp.GetRequiredService<GitProviderRouter>(), config, workdir.Path, time);
        (string Owner, string Name)? currentRepo = currentRepoDetected is { Owner: { } o, RepoName: { } n }
            ? (o, n)
            : null;

        var flags = ImportScopeArgs.ParseFlags(args);
        var resolveResult = ImportScopeArgs.Resolve(new(
            Flags:         flags,
            ActiveProfile: activeProfile,
            IsInteractive: !Console.IsInputRedirected && !Console.IsOutputRedirected,
            CurrentRepo:   currentRepo,
            StoredOrg:     storedOrg));

        // `--discover` reports what a scope WOULD select, so requiring one first is backwards — it is
        // the answer to "what should I pick", asked before anything is uploaded.
        if (resolveResult.Error is not null && !discoverOnly) {
            Console.Error.WriteLine(resolveResult.Error);
            return 1;
        }

        // The detached import already opened its log, redirected output and detached at startup
        // (before this potentially slow resolution) so a parent exit can't truncate it.
        if (detachedImport is not null) DetachedImportLog.SignalAccepted();

        try {
            // Disposed inside the try: its callback writes to the log the finally closes.
            await using var disableGuard = detachedImport is not null && filterSession is not null
                ? DisabledSessionImportGuard.Start(filterSession, config, time, () => {
                    Console.Error.WriteLine($"Session {filterSession} was disabled; stopping the import.");
                    Console.Error.Flush();
                    Environment.Exit(0);
                })
                : null;

            ImportCommand.ImportRunOutcome? outcome = null;

            var exit = await Run<ImportCommand>().HandleImport(
                filterCwd,
                filterSession,
                minLines,
                generateSummaries,
                sources:                 sources,
                explicitVendorSelection: explicitVendorSelection,
                since:                   since,
                scope:                   resolveResult.Scope, // null => HandleImport runs picker
                skipConfirmation:        resolveResult.Yes,
                forcePrivate:            resolveResult.Private,
                currentRepo:             currentRepo,
                needOrgPick:             resolveResult.NeedOrgPick,
                storedOrg:               storedOrg,
                defaultVisibility:       detachedImport?.DefaultVisibility,
                reimport:                reimport,
                skipTitle:               skipTitle,
                discoverOnly:            discoverOnly,
                discoverJson:            discoverJson,
                onFinished:              o => outcome = o,
                skip:                    resolveResult.Skip);

            return exit != 0 ? exit : outcome?.ExitCode ?? 0;
        } finally {
            detachedImportLog?.Dispose();
        }
    }
    case "watch" when args.Length < 3:
        Console.Error.WriteLine("Usage: kcap watch <sessionId> <transcriptPath> [--agent-id <agentId>] [--cwd <cwd>] [--skip-title] [--parent-pid <pid>] [--vendor claude|codex|copilot|gemini|kiro|pi|opencode|antigravity|cursor]");

        return 1;
    case "watch": {
        var     watchSessionId = args[1].Replace("-", "");
        var     watchPath      = args[2];
        string? watchAgentId   = null;
        string? watchCwd       = null;
        var     agentIdIdx     = Array.IndexOf(args, "--agent-id");

        if (agentIdIdx >= 0 && agentIdIdx + 1 < args.Length) {
            watchAgentId = args[agentIdIdx + 1].Replace("-", "");
        }

        var cwdIdx = Array.IndexOf(args, "--cwd");

        if (cwdIdx >= 0 && cwdIdx + 1 < args.Length) {
            watchCwd = args[cwdIdx + 1];
        }

        var watchSkipTitle = Array.IndexOf(args, "--skip-title") >= 0;

        int? parentPid    = null;
        var  parentPidIdx = Array.IndexOf(args, "--parent-pid");

        if (parentPidIdx >= 0 && parentPidIdx + 1 < args.Length && int.TryParse(args[parentPidIdx + 1], out var ppid)) {
            parentPid = ppid;
        }

        var watchVendor = GetArg(args, "--vendor") ?? "claude";

        return await Run<WatchCommand>().RunWatch(
            watchSessionId, watchPath, watchAgentId, watchCwd,
            watchSkipTitle, parentPid, watchVendor
        );
    }
    // Internal: spawned detached by the Copilot sessionEnd hook to deliver the
    // post-hook `session.shutdown` tail, then the session end. Not a user-facing
    // command. A hook from an older install can start this binary without the end.
    case "copilot-finalize" when args.Length < 3:
        Console.Error.WriteLine("Usage: kcap copilot-finalize <sessionId> <transcriptPath> [endBody]");

        return 1;
    case "copilot-finalize": {
        var cfSessionId = args[1].Replace("-", "");
        var cfPath      = args[2];

        return await Run<CopilotFinalizeDrainCommand>().Run(cfSessionId, cfPath, args.Length > 3 ? args[3] : null);
    }
    // Hidden: a daemon runs it beside each Vibe agent it hosts.
    case VibeSubagentsCommand.Verb when args.Length < 2:
        Console.Error.WriteLine("Usage: kcap vibe-subagents <acpSessionId> [model]");

        return 1;
    case VibeSubagentsCommand.Verb:
        return await Run<VibeSubagentsCommand>().Run(args[1], args.Length > 2 ? args[2] : null, Console.In);
    case "set-title" when args.Length < 2 || args is [_, SetTitleCommand.AutoFlag]:
        Console.Error.WriteLine("Usage: kcap set-title [--auto] <title>");

        return 1;
    case "set-title": {
        var stSessionId = ArgParsing.ResolveSessionIdFromEnv();

        if (stSessionId is null) {
            Console.Error.WriteLine("No session ID found in KCAP_SESSION_ID or CODEX_THREAD_ID.");
            Console.Error.WriteLine("Run set-title inside an active Claude Code / Codex CLI 0.81+ session.");

            return 1;
        }

        // Only the first argument is the flag: an unquoted title may itself contain "--auto".
        var auto = args[1] == SetTitleCommand.AutoFlag;

        // Join all remaining args as the title (supports unquoted multi-word titles)
        var title = string.Join(' ', args.Skip(auto ? 2 : 1)).Trim();

        if (string.IsNullOrWhiteSpace(title)) {
            Console.Error.WriteLine("Title cannot be empty");

            return 1;
        }

        if (title.Length > 120) {
            title = title[..120];
        }

        return await Run<SetTitleCommand>().Handle(stSessionId, title, auto, Console.Error);
    }
    // Hidden, tooling-internal: spawned once by the npm wrapper's `runUpdate` right after
    // `npm install` lands the new binary, so the server observes the new version immediately
    // instead of waiting for whatever the user runs next. Not in PrintUsage — like
    // generate-whats-done/set-title/copilot-finalize, nobody types this by hand. See
    // ReportVersionCommand for why it never surfaces an error.
    case "report-version":
        return await Run<ReportVersionCommand>().HandleAsync();
    // Hidden, like report-version: a stdio session host a client spawns, never typed by hand.
    case "ide":
        return await Run<IdeCommand>().HandleAsync();
    // Spawned detached by a hook that gave up on its own client creation (RefreshTokenHandoff); it
    // outlives the hook to finish the rotation. Not in PrintUsage — nobody types it by hand.
    case RefreshTokenHandoff.Command: {
        if (!profiles.Resolution.SendsNoBearer)
            try { await sp.GetRequiredService<TokenStore>().GetValidTokensForProfileAsync(profiles.Name); } catch { /* ignored */ }

        return 0;
    }
    case "hook": {
        var hookVendor = HarnessRegistry.Identities.FirstOrDefault(i => args.Contains($"--{i.VendorId}"))?.VendorId;

        // Codex blocks on this hook's stdout, so its stamp waits until the hook has answered.
        if (hookVendor is not null && hookVendor != HarnessId.Codex.VendorId) new HookActivity(config, time).Stamp(hookVendor);

        // These block the agent's tool call, so they skip the spool drain below. Several on one invocation run
        // at once, each on its own command, and leave one object on stdout.
        if (args.Contains("--claude") && claudeSideFlags.Count > 0) {
            var runs = claudeSideFlags.Select(async flag => {
                var output = new StringWriter();
                var exit   = await ClaudeSideHooks.RunAsync(flag, Run<ClaudeHookCommand>(), claudeHookBody!, output);
                return (Exit: exit, Output: output.ToString());
            }).ToList();
            var results = await Task.WhenAll(runs);

            claudeSideOutputs.AddRange(results.Select(r => r.Output));
            FlushClaudeSideOutputs();

            return results.Select(r => r.Exit).Prepend(claudeSideExit).Max();
        }
        // Started ahead of the spool drain, which it never waited on as a hook of its own: a span closed late leaves the
        // baseline open, and the next turn takes edits made between turns for its own. On the pool, because a span with
        // nothing to close runs its synchronous store and spool sweep before it first yields.
        var stopSpans = args.Contains("--claude") && args.Contains(ClaudeSideHooks.StopSpans)
            ? Task.Run(() => Run<ClaudeHookCommand>().HandleWorkspaceSpan(new StringReader(claudeHookBody!)))
            : Task.FromResult(0);
        if (args.Contains("--claude")) await Run<ClaudeHookCommand>().RelaySessionStartAsync(claudeHookBody!);

        if (args.Contains("--claude") && baseUrl is not null) {
            claudeHookBody = await Run<ClaudeHookCommand>().PrepareForDrain(claudeHookBody!);
            HookTiming.Mark("session-claim");
        }

        // The global drain reaps stale process claims as well as retained spool files. A Claude
        // start must claim its live process first, so an old PID cannot end that resumed session.
        // Codex drains in the background after its synchronous stdout response. Delivery is
        // throttled and auth-gated inside the drain; retention still runs with unusable config.
        if (!args.Contains("--codex") && baseUrl is not null) {
            var poster = new AgentHookPoster(
                config, profiles,
                sp.GetRequiredService<ICapacitorHttpClient>(), sp.GetRequiredService<WatcherManager>(), time);

            await poster.DrainSpoolsAsync(
                new HookSpool(config, time, baseUrl),
                new TranscriptSpool(config, time, baseUrl),
                sessionId: null,
                sweepCopilotPendingEnds: !args.Contains("--copilot"));
            HookTiming.Mark("global-spool-drain");
        }
        var vendorExit = await DispatchVendorHookAsync();

        // After the vendor's own work, so a session end is handed off or posted before any workspace span.
        if (!args.Contains("--codex") && baseUrl is not null)
            await new AgentHookPoster(config, profiles, sp.GetRequiredService<ICapacitorHttpClient>(), sp.GetRequiredService<WatcherManager>(), time)
                .DrainWorkspaceAsync(clock.Elapsed);

        return vendorExit;

        async Task<int> DispatchVendorHookAsync() {
            if (args.Contains("--claude")) {
                var handled = await Run<ClaudeHookCommand>().Handle(new StringReader(claudeHookBody!), args.Contains(ClaudePassNotices.CapableFlag));
                await stopSpans;
                HookTiming.Mark("handled");

                return handled;
            }
            if (args.Contains("--codex")) {
                var codexExit = await Run<CodexHookCommand>().Handle(Console.In);
                new HookActivity(config, time).Stamp(HarnessId.Codex.VendorId);

                return codexExit;
            }
            if (args.Contains("--cursor")) {
                // Not Console.In: it reads synchronously inside ReadToEndAsync, so a held-open stdin would block
                // before the hook's deadline race starts. A stream-backed reader awaits off the calling thread.
                using var cursorStdin = new StreamReader(Console.OpenStandardInput(), Console.InputEncoding);
                return await Run<CursorHookCommand>().Handle(cursorStdin);
            }
            if (args.Contains("--copilot")) {
                return await Run<CopilotHookCommand>().Handle(Console.In, args);
            }
            if (args.Contains("--gemini")) {
                return await Run<GeminiHookCommand>().Handle(Console.In);
            }
            if (args.Contains("--kiro")) {
                return await Run<KiroHookCommand>().Handle(Console.In, args);
            }
            if (args.Contains("--pi")) {
                return await Run<PiHookCommand>().Handle(args, Console.Out);
            }
            if (args.Contains("--opencode")) {
                return await Run<OpenCodeHookCommand>().Handle(args);
            }
            if (args.Contains("--antigravity")) {
                return await Run<AntigravityHookCommand>().Handle(args);
            }
            if (args.Contains("--mistral-vibe")) {
                return await Run<MistralVibeHookCommand>().Handle(Console.In);
            }
            if (args.Contains("--grok")) {
                return await Run<GrokHookCommand>().Handle(Console.In);
            }
            if (args.Contains("--muse")) {
                return await Run<MuseHookCommand>().Handle(Console.In);
            }
            Console.Error.WriteLine("kcap hook requires a vendor flag (for example --claude)");
            Console.Error.WriteLine("Supported vendors: --claude, --codex, --cursor, --copilot, --gemini, --kiro, --pi, --opencode, --antigravity, --mistral-vibe, --grok, --muse");
            return 1;
        }
    }
    case "cursor":
        await Console.Error.WriteLineAsync(
            "kcap cursor import has been removed. Use 'kcap import --cursor' instead.");
        return 2;
    // Internal: empirical append-only verification harness. Hidden — not in help-usage.txt —
    // run manually against a live Cursor transcript; not part of the normal watch/hook/import
    // surface.
    case "cursor-verify-appendonly":
        return await CursorVerifyAppendOnlyCommand.RunAsync(args, time);
}

return UnknownCommand.Write(Console.Error, command);
} catch (UnusableServerUrlException ex) {
    // Returned, not exited: every finally, the telemetry flush and each vendor's fail-open catch
    // still run. Not a crash either — the repair is a config edit, so a crash report would file a
    // bug against the user's own settings.
    Console.Error.WriteLine(ex.Message);

    // A fail-open command's exit code is read by the harness as its verdict — Gemini maps anything
    // outside 0 and 1 to a blocked session — so a misconfigured URL must not be what blocks one.
    return CrashReporter.IsFailOpenCommand(command) ? 0 : 2;
} catch (Exception topLevelEx) {
    CrashReporter.Record(config, command, topLevelEx, time);

    return CrashReporter.ExitCode(command);
}

} finally {
    await UpdateNotice.FlushAsync(command, args, profiles, config, Run<IReleaseFeed>, time, localRoot);
    await HarnessSetupNotice.FlushAsync(command, config, profiles, Run<HarnessRegistry>, time);
}

static string? GetArg(string[] arguments, string flag) {
    var idx = Array.IndexOf(arguments, flag);

    return idx >= 0 && idx + 1 < arguments.Length ? arguments[idx + 1] : null;
}

string? ResolveSessionId(string[] args, int skipCount = 1, string[]? valueFlags = null) =>
    ArgParsing.ResolveSessionId(args, skipCount, valueFlags);

string? PositionalSessionId(string[] args, string[]? valueFlags = null) =>
    ArgParsing.PositionalSessionId(args, valueFlags: valueFlags);

async Task PrintUsage() {
    var text = EmbeddedResources.Load("help-usage.txt");
    await Console.Out.WriteAsync(text);
}

async Task<int> PrintCommandHelp(string cmd) {
    var text = EmbeddedResources.TryLoadHelp($"help-{cmd}.txt");

    if (text is not null) {
        await Console.Out.WriteAsync(text);
        return 0;
    }

    Console.Error.WriteLine($"Unknown command: {cmd}");
    Console.Error.WriteLine("Run `kcap --help` for a list of commands.");

    return 1;
}
