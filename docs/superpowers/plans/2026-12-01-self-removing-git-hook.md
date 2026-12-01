# Self-removing git hook Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** kcap's git hook stays silent when its binary is missing and removes itself, a refresh puts it back after an upgrade, and no interleaving leaves the global git config with events and no command.

**Architecture:** The hook lives in a file of kcap's own, `~/.config/kcap/git-hook.gitconfig`, replaced whole by rename; the global git config includes it with one line, which is the user's opt-in. The hook's command runs kcap when the binary exists, and otherwise deletes that file. The probe that decides whether the hook covers a session compares the configured command with the exact one kcap writes.

**Tech Stack:** .NET 10 NativeAOT, TUnit, real git 2.54+ for the end-to-end tests.

**Spec:** `docs/superpowers/specs/2026-12-01-self-removing-git-hook-design.md`

## Global Constraints

- The command form, exactly: `<guard> || { case $(git config --file '<hook file>' --get hook.kcap.command) in *''\''<bin>'\'' git-hook') <guard> || rm -f '<hook file>';; esac; exit 0; } 2>/dev/null; exec '<bin>' git-hook`, where `<guard>` is `[ -f '<bin>' ]`, or `command -v '<bin>' >/dev/null` for a bare name.
- Paths are sh single-quoted (`'` becomes `'\''`); backslashes become slashes only on Windows.
- The hook file is under the `UserHome`, never `KCAP_CONFIG_DIR`.
- Nothing kcap runs writes a `hook.kcap.event` into a global git config, and an older entry's command is unset only once git reports its events gone.
- Config hooks need git 2.54+ (`GitHookInstaller.MinimumGit`). Real-git tests `Skip.When` the installed git is older.
- Comments follow AGENTS.md: scarce, nothing historical.

## Review Focus

- Several hook runs after the binary has gone, as in a cherry-pick replaying commits: every run is silent, and so is a later git reading the include whose file is missing (Task 1 test).
- A git that read the config before an upgrade moved kcap still runs the old command, and must leave the rewritten file alone (Task 1 test).
- A config lock another git holds fails a write or a read during uninstall or migration: no state with events and no command (Task 2 tests).
- A refresh with no git on PATH, as in the desktop app, changes nothing but an existing hook file (Task 2 test).
- An install in the XDG config beside a later `~/.gitconfig`, and the user's own `hook.kcap` keys in either file (Task 2 tests).

---

### Task 1: Hook file command and the probe's exact match

**Files:**
- Modify: `src/Capacitor.Cli.Recording/GitHookProbe.cs`
- Modify: `src/Capacitor.Cli/GitHook.cs`, `src/Capacitor.Cli.Daemon/Services/DaemonRecorder.cs`, `src/Capacitor.Cli.Daemon/Services/DaemonRecorderHost.cs`
- Test: `test/Capacitor.Cli.Recording.Tests.Unit/GitHookProbeTests.cs`, `test/Capacitor.Cli.Daemon.Tests.Unit/Services/DaemonRecorderHostTests.cs`
- Create: `test/Capacitor.Cli.Tests.Unit/GitHookCommandTests.cs`

**Interfaces:**
- Produces:
  - `public static string GitHookProbe.FileIn(UserHome home)` returns `<home>/.config/kcap/git-hook.gitconfig`.
  - `public static string GitHookProbe.InvocationFor(string binary)` returns `'<bin>' git-hook`.
  - `public static string GitHookProbe.CommandFor(string binary, string hookFile)` returns the Global Constraints form.
  - `public static bool GitHookProbe.Runs(string? command, string binary, string hookFile)`: the command equals `CommandFor(binary, hookFile)` or `InvocationFor(binary)`.
  - `CoversAsync` and `ObservationAsync` take `string binary, string hookFile`. The CLI passes `KcapBinaryCommand.Resolve()` and `FileIn(UserHome.FromEnvironment())`; the daemon passes `config.KcapCliPath` and `FileIn(config.Home)`, through a new `hookFile` parameter on `DaemonRecorderHost`.

- [ ] **Step 1: Write the failing tests**

`GitHookProbeTests`: `CommandFor(Binary, HookFile)` and the bare `'/opt/kcap' git-hook` cover; either form for `/gone/kcap` does not; `echo '/opt/kcap' git-hook` and `[ -n "$CI" ] && exit 0; '/opt/kcap' git-hook` do not; `CommandFor("/opt/it's/kcap", "/home/it's/.config/kcap/git-hook.gitconfig")` starts with `[ -f '/opt/it'\''s/kcap' ]`, contains the quoted hook file, and ends with the invocation; on Windows only, `InvocationFor(@"C:\it's\kcap.exe")` is `'C:/it'\''s/kcap.exe' git-hook`; elsewhere, `InvocationFor(@"/opt/a\b/kcap")` keeps the backslash.

`GitHookCommandTests` (`[ParallelLimiter<SubprocessLimit>]`, `[TempDir] Tmp`): each test writes the hook file with `git config --file <hook file>` and includes it from the repository's own config, because the assembly pins the global one.
- `Commits_with_the_binary_gone_are_silent_and_delete_the_hook_file`: three commits made on `topic` before the hook is installed, replayed by one `cherry-pick`, then one more commit. Both stderrs are empty, `rev-list --count <start>..HEAD` is `4`, and the file is gone.
- `A_hook_with_its_binary_gone_exits_zero`: `git hook run post-commit` exits 0 with empty stderr.
- `A_hook_for_a_binary_gone_leaves_a_hook_file_repointed_since`: the file names `new/kcap`; `git -c hook.kcap.command=<command for gone/kcap> hook run post-commit` leaves it unchanged.
- `A_bare_binary_on_the_path_keeps_its_hook_file`: `Install("true")`, one commit, the file stays.
- `A_hook_with_its_binary_present_runs_it_with_gits_arguments` (POSIX only): a stub records `git-hook`, `git-hook`, `git-hook 0` across two commits and a `--no-ff` merge.

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet run --project test/Capacitor.Cli.Recording.Tests.Unit/Capacitor.Cli.Recording.Tests.Unit.csproj -- --treenode-filter "/*/*/GitHookProbeTests/*"`, then the same for `/*/*/GitHookCommandTests/*` in `Capacitor.Cli.Tests.Unit`.
Expected: the builds fail, because `FileIn`, the two-argument `CommandFor` and `Runs` do not exist.

- [ ] **Step 3: Implement**

`GitHookProbe` builds the command from a private `GuardFor(binary)`, `PathArgument(path)` and `Quoted(text)`. `RunsInAsync` keeps the `ListedIn` check and calls `Runs`. Doc comments: the command ends in the invocation because git appends `"$@"`; it deletes the file only while that still runs the missing binary, and looks for the binary once more first.

- [ ] **Step 4: Run the tests to verify they pass**

Run: the Step 2 commands, then `dotnet build Capacitor.slnx`.
Expected: the tests pass (the real-git ones only skip on a git older than 2.54), and the build is clean.

- [ ] **Step 5: Commit**

### Task 2: The installer, refresh and uninstall

**Files:**
- Modify: `src/Capacitor.Cli/GitHookInstaller.cs`, `src/Capacitor.Cli/Commands/PluginCommand.cs`, `src/Capacitor.Cli/Commands/SetupCommand.cs`
- Modify: `src/Capacitor.App/Services/CliAdoption/AdoptionReferenceSites.cs`
- Modify: `src/Capacitor.Cli.Core/Resources/help-plugin.txt`, `src/Capacitor.Cli.Core/Resources/help-uninstall.txt`, `AGENTS.md` (one invariant)
- Test: `test/Capacitor.Cli.Tests.Unit/GitHookInstallerTests.cs`, `test/Capacitor.Cli.Tests.Unit/Commands/PluginCommandClaudeTests.cs`, `test/Capacitor.App.Tests.Unit/Services/CliAdoption/AdoptionReferenceSitesTests.cs`

**Interfaces:**
- Consumes: `GitHookProbe.FileIn`, `GitHookProbe.CommandFor(string binary, string hookFile)`.
- Produces: `public string GitHookInstaller.HookFilePath`. `Install`, `Refresh`, `Remove` and `IsInstalled` keep their signatures.

- [ ] **Step 1: Write the failing tests**

In `GitHookInstallerTests`, `Hook(key)` reads the hook file and `Entry(key, file)` a global file, both with `git config --file`. A `FailingGit(pattern)` helper puts a `git` first on PATH that fails the matching calls with exit 255, the way a held config lock does (POSIX only, `[NotInParallel]`).
- An install writes the file, which git reads back as exactly `Command`, and an include in `~/.gitconfig` (or the XDG file when only that exists); it reports a change only when it writes.
- A refresh adds nothing without an include; puts back a deleted file; repoints a file at another binary; adds back no include the user removed, but repoints the file all the same; with no git on PATH, repoints an existing file and nothing else; fails on a global file git cannot read.
- A refresh moves an older entry (`'<path to kcap>' git-hook` in `~/.gitconfig`) into the file and keeps `enabled = false`; keeps the user's own keys beside the include, including `'/usr/local/bin/my-kcap-wrapper' git-hook`; unsets only kcap's command value when the file holds another.
- An include in the XDG config still counts once `~/.gitconfig` exists, for refresh and remove.
- A newline in the binary path comes back as the command.
- An install replaces a link at the hook path instead of writing through it (POSIX only).
- Remove takes out the include and the file and keeps the user's other include and keys; takes out an older entry; takes out events left without a command, but keeps those a command of the user's in the other file runs; succeeds with no git on PATH and fails on an unreadable config.
- With `FailingGit`: an older entry whose events cannot be removed, or cannot be confirmed gone, keeps its command; events still leaning on the include keep it in place; a remove that cannot read the includes fails.

`PluginCommandClaudeTests`: `--if-installed` puts back a hook file the hook deleted, and repoints the file at a moved app. `AdoptionReferenceSitesTests`: the hook file is among the home files, and one naming the old CLI holds it.

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet run --project test/Capacitor.Cli.Tests.Unit/Capacitor.Cli.Tests.Unit.csproj -- --treenode-filter "/*/*/(GitHookInstallerTests|PluginCommandClaudeTests)/*"`
Expected: the hook-file tests fail.

- [ ] **Step 3: Implement**

In `GitHookInstaller`:
- `Apply(optIn)` backs `Install` and `Refresh`. With no git on PATH a refresh only repoints an existing file. A read git cannot answer (exit other than 0 or 1) fails it. It writes the file first, through `AtomicFile.Replace` with `followLink: false`, then adds the include (on install, or a refresh moving an older entry), then moves older entries.
- Both global files, `~/.config/git/config` and `~/.gitconfig`, are read; a new include goes where `git config --global` would write.
- `Remove` takes out events left without a command, older entries, the include (matched as an exact POSIX regex), then the file.

`PluginCommand` calls `Refresh()` for `--if-installed` whether or not a hook is installed. `SetupCommand` lists the hook file among the changed paths. `AdoptionReferenceSites` reads the hook file.

Help: `help-plugin.txt` names the file and says what `--if-installed` does with it; `help-uninstall.txt` names the file and its include, and says the hook deletes its file once kcap's binary is gone. AGENTS.md invariant: the hook lives in its own included file, which it deletes once its binary is gone; refresh restores it only while the include is there.

- [ ] **Step 4: Run the tests to verify they pass**

Run: the Step 2 command, then `bash scripts/check-comment-rules.sh` and `dotnet publish src/Capacitor.Cli/Capacitor.Cli.csproj -c Release 2>&1 | grep -E 'IL[23][01][0-9]{2}'`.
Expected: the tests pass, the comment check is clean, and grep finds no AOT warnings.

- [ ] **Step 5: Commit**
