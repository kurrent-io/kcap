# Self-removing git hook Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** kcap's global git hook stays silent when its binary is missing and removes itself, while a refresh restores a hook that removed itself during an upgrade.

**Architecture:** The `hook.kcap.command` value becomes a sh line that runs kcap when the binary exists. Otherwise it deletes its own section and writes a marker. The installer bakes in the config file and marker paths, and its refresh restores the entry when the marker is present. The probe that decides whether the hook covers a session matches by the command's trailing kcap invocation, so it needs only the binary path.

**Tech Stack:** .NET 10 NativeAOT, TUnit, real git 2.54+ for the end-to-end tests.

**Spec:** `docs/superpowers/specs/2026-12-01-self-removing-git-hook-design.md`

## Global Constraints

- The command form, exactly: `[ -f '<bin>' ] || { git config --file '<config>' --remove-section hook.kcap; : > '<marker>'; exit 0; } 2>/dev/null; exec '<bin>' git-hook`
- Every path in it is sh single-quoted with forward slashes (`'` becomes `'\''`, `\` becomes `/`). That is the existing `CommandFor` quoting.
- Marker: `~/.config/kcap/git-hook-removed`, under the `UserHome`, never `KCAP_CONFIG_DIR`.
- Config hooks need git 2.54+ (`GitHookInstaller.MinimumGit`). Real-git tests `Skip.When` the installed git is older.
- Comments follow AGENTS.md: scarce, nothing historical.

## Review Focus

- The marker's folder does not exist: the hook is still silent and the section is still removed (Task 1 test).
- Several hook runs after the binary has gone, as in a rebase replaying commits: every run is silent, including the ones that find the section already removed (Task 1 test).
- Windows paths with backslashes and a quote in the home folder: all three paths are quoted and slash-converted (Task 1 test).
- A refresh whose write fails keeps the marker, so the next refresh retries (Task 2 test).
- A hook the user had disabled (`enabled = false`) stays disabled when refresh restores the command and events (Task 2 test).

---

### Task 1: Guarded hook command and the probe's invocation match

**Files:**
- Modify: `src/Capacitor.Cli.Recording/GitHookProbe.cs`
- Modify: `src/Capacitor.Cli/GitHook.cs:24`
- Modify: `src/Capacitor.Cli.Daemon/Services/DaemonRecorder.cs:137`
- Modify: `src/Capacitor.Cli/GitHookInstaller.cs:49` (compile fix only: `Command()` calls the new three-argument `CommandFor`, with `ConfigFile()` and the marker path inlined for now; Task 2 gives the marker its property)
- Test: `test/Capacitor.Cli.Recording.Tests.Unit/GitHookProbeTests.cs`
- Create: `test/Capacitor.Cli.Tests.Unit/GitHookCommandTests.cs`
- Modify: `test/Capacitor.Cli.Daemon.Tests.Unit/Services/DaemonRecorderHostTests.cs:12,34` (rename the call only)

**Interfaces:**
- Produces:
  - `public static string GitHookProbe.InvocationFor(string binary)` returns `'<bin>' git-hook`. It is today's `CommandFor(string)`, renamed.
  - `public static string GitHookProbe.CommandFor(string binary, string configFile, string marker)` returns the full guarded command.
  - `CoversAsync` and `ObservationAsync` keep their signatures. Their `hookCommand` parameter is renamed `invocation`, and callers pass `InvocationFor(...)`.

- [ ] **Step 1: Write the failing tests**

In `GitHookProbeTests`:
- Rename the quoting test to call `InvocationFor(@"C:\it's\kcap.exe")`, still expecting `'C:/it'\''s/kcap.exe' git-hook`.
- `A_guarded_hook_entry_for_this_binary_covers`: `Covers(claimed: true, Git("kcap", GitHookProbe.CommandFor("/opt/kcap", "/h/.gitconfig", "/h/m")))` is true.
- `A_guarded_hook_entry_for_another_binary_does_not_cover`: the same with `"/gone/kcap"` is false.
- `The_guarded_command_quotes_every_path_for_sh`: `CommandFor(@"C:\it's\kcap.exe", @"C:\Users\it's\.gitconfig", @"C:\Users\it's\.config\kcap\git-hook-removed")` contains `'C:/Users/it'\''s/.gitconfig'` and `'C:/Users/it'\''s/.config/kcap/git-hook-removed'`, and ends with `InvocationFor(@"C:\it's\kcap.exe")`.

`GitHookCommandTests` is a new class in the Cli suite, so it can use `GitHookInstaller`'s version check: `[ParallelLimiter<SubprocessLimit>]`, with `[TempDir] Tmp`. Each test starts with `Skip.When(GitHookInstaller.InstalledGitVersion() is not { } git || git < GitHookInstaller.MinimumGit, "config hooks need git 2.54+")`. Each test makes a repo with `GitRepo.InitIn(Tmp.CreateDir("repo"))`. It writes the entry into the repo's own config with `repo.Config("hook.kcap.command", CommandFor(bin, repo.PathTo(".git", "config"), marker))`, plus `repo.Do("config", "--add", "hook.kcap.event", …)` for `post-commit` and `post-merge`.
- `A_commit_with_the_binary_gone_is_silent_removes_the_entry_and_leaves_the_marker`: `bin = Tmp.PathTo("gone", "kcap")`, `marker = Tmp.PathTo("marker")`. Run `CommitAll` twice. Each result's `StdErr` is empty. Afterwards `repo.Try("config", "--get-regexp", @"^hook\.kcap\.").ExitCode` is 1, and `File.Exists(marker)`.
- `A_missing_marker_folder_still_removes_the_entry_silently`: `marker = Tmp.PathTo("no-such-dir", "marker")`. One `CommitAll`: `StdErr` is empty, the entry is gone, and the marker does not exist.
- `A_hook_with_its_binary_present_runs_it_with_gits_arguments`: also `Skip.When(OperatingSystem.IsWindows(), "the stub binary is a POSIX shell script")`. The stub is `Tmp.CreateExecutable("bin/kcap", "#!/bin/sh\nprintf '%s\\n' \"$*\" >> '<out>'\n")`. Commit on main, commit on `topic`, check out main, then `merge -q --no-ff --no-edit topic`. The out file's lines are `["git-hook", "git-hook", "git-hook 0"]`. The entry is still present and no marker exists.

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet run --project test/Capacitor.Cli.Recording.Tests.Unit/Capacitor.Cli.Recording.Tests.Unit.csproj -- --treenode-filter "/*/*/GitHookProbeTests/*"`, then `dotnet run --project test/Capacitor.Cli.Tests.Unit/Capacitor.Cli.Tests.Unit.csproj -- --treenode-filter "/*/*/GitHookCommandTests/*"`
Expected: both builds fail, because `InvocationFor` and the three-argument `CommandFor` do not exist.

- [ ] **Step 3: Implement in `GitHookProbe.cs`**

- `InvocationFor(binary)` is today's body.
- `CommandFor(binary, configFile, marker)` builds the Global Constraints form from a private `Quote(path)`, which is today's quoting.
- `RunsInAsync` keeps the `ListedIn` check and swaps the equality for `(await run(...))?.EndsWith(invocation, StringComparison.Ordinal) == true`.
- Update the doc comments to say what is true now. On `CommandFor`, one line each: it must end in the invocation because git appends `"$@"`; and the section goes before the marker, so a refresh between the two finds neither.
- Switch the callers in `GitHook.cs` (`HookCommand()` → `HookInvocation()`), `DaemonRecorder.cs` and `DaemonRecorderHostTests` to `InvocationFor`, and make the compile fix in `GitHookInstaller.Command()`.

- [ ] **Step 4: Run the tests to verify they pass**

Run: the Step 2 commands, then `dotnet build Capacitor.slnx`.
Expected: all `GitHook*` tests pass (the real-git ones only skip on a git older than 2.54), and the build is clean.

- [ ] **Step 5: Commit**

`git add` the files above. Subject: `Make kcap's git hook skip and remove itself when its binary is gone`.

### Task 2: Marker-driven refresh, uninstall, wiring and docs

**Files:**
- Modify: `src/Capacitor.Cli/GitHookInstaller.cs`
- Modify: `src/Capacitor.Cli/Commands/PluginCommand.cs:79-84`
- Modify: `src/Capacitor.Cli.Core/Resources/help-plugin.txt:212-216`, `src/Capacitor.Cli.Core/Resources/help-uninstall.txt:12-13`
- Modify: `AGENTS.md` (Invariants list, one entry)
- Test: `test/Capacitor.Cli.Tests.Unit/GitHookInstallerTests.cs`, `test/Capacitor.Cli.Tests.Unit/Commands/PluginCommandClaudeTests.cs`

**Interfaces:**
- Consumes: `GitHookProbe.CommandFor(string binary, string configFile, string marker)`.
- Produces:
  - `public string GitHookInstaller.RemovedMarkerPath` is `<home>/.config/kcap/git-hook-removed`.
  - `Refresh()` returns false only when a write failed.

- [ ] **Step 1: Write the failing tests**

In `GitHookInstallerTests`:
- `Command` becomes a property: `GitHookProbe.CommandFor("/opt/kcap's/kcap", Path.Combine(Home.Path, ".gitconfig"), Installer.RemovedMarkerPath)`.
- The XDG test expects the same with the XDG path.
- In `A_refresh_adds_no_entry_and_an_install_adds_one_for_every_event`, the first assertion becomes `Refresh()` is true, with the entry still null.
- New helper: `string Marker() => Home.CreateFile([".config", "kcap", "git-hook-removed"])`.
- `A_refresh_puts_back_an_entry_its_hook_removed`: `Marker()`, then `Refresh()` is true. The command equals `Command`, the events are `post-commit\npost-merge`, and the marker is gone.
- `A_refresh_keeps_a_disabled_hook_disabled_when_it_puts_it_back`: `.gitconfig` is `[hook "kcap"]\n\tenabled = false\n`, plus `Marker()`. After `Refresh()`, the command equals `Command` and `hook.kcap.enabled` is `false`.
- `A_refresh_that_cannot_write_keeps_the_marker`: `.gitconfig` is `"[hook "` (unreadable), plus `Marker()`. `Refresh()` is false and the marker still exists.
- `Install_and_remove_forget_a_removal`: after `Marker()`, `Install()` deletes it. After `Marker()` again, `Remove()` deletes it.

In `PluginCommandClaudeTests`, add `If_installed_refresh_puts_back_a_git_hook_that_removed_itself`. It builds the home the way `Same_version_refresh_relocates_the_marketplace_and_an_existing_git_hook` does, with no `.gitconfig` and a marker at `.config/kcap/git-hook-removed`. It runs `plugin install --if-installed`. Expect exit 0, a `.gitconfig` containing `hook "kcap"` and the resolved binary path, and no marker.

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet run --project test/Capacitor.Cli.Tests.Unit/Capacitor.Cli.Tests.Unit.csproj -- --treenode-filter "/*/*/GitHookInstallerTests/*"`, then the same with `/*/*/PluginCommandClaudeTests/If_installed_refresh_puts_back*`.
Expected: build fails, because `RemovedMarkerPath` is missing.

- [ ] **Step 3: Implement**

In `GitHookInstaller.cs`:
- Add `RemovedMarkerPath`. `Command()` passes `ConfigFile()` and the marker path.
- `Install(out changed)` deletes the marker on success.
- `Refresh()` behaves as follows:
  - with an entry present, it repoints it as today;
  - with no entry and a marker present, it calls `Write()`;
  - with neither, it does nothing and returns true;
  - it deletes the marker only when nothing failed.
- `Remove()` deletes the marker whenever it returns true.
- Deleting the marker swallows `IOException` and `UnauthorizedAccessException`.
- Update the class and `Refresh` doc comments to say what is true now.

In `PluginCommand.cs`, change `if (gitHook.IsInstalled() && !gitHook.Refresh())` to `if (!gitHook.Refresh())`. Reword the comment: refresh repairs a hook, or puts back one that removed itself, but never opts into one.

Help, in `help-plugin.txt` Notes:
- `--if-installed` refreshes an existing hook, or puts back one the hook removed when it found kcap's binary missing.
- Once kcap's binary is gone, the hook removes itself at the next commit.

In `help-uninstall.txt`, add one sentence after the git-hook clause: removed any other way, kcap's git hook removes itself the next time git runs it.

AGENTS.md invariant, two or three lines: the git hook removes itself once its binary is gone, because npm uninstall and deleting the app run no kcap code. Refresh restores only a hook that left the marker, because an upgrade swapping the binary looks the same for a moment, and a section the user deleted by hand must stay deleted.

- [ ] **Step 4: Run the tests to verify they pass**

Run: the Step 2 commands, then `bash scripts/check-comment-rules.sh` and `dotnet publish src/Capacitor.Cli/Capacitor.Cli.csproj -c Release 2>&1 | grep -E 'IL[23][01][0-9]{2}'`.
Expected: the tests pass, the comment check is clean, and grep finds no AOT warnings.

- [ ] **Step 5: Commit**

`git add` the files above plus the spec and this plan. Subject: `Restore a git hook that removed itself during an upgrade`.
