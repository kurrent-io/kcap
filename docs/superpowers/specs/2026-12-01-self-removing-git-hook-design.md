# Self-removing git hook

## Why

`kcap setup` adds a git 2.54+ config hook to the global git config:

```
[hook "kcap"]
    command = '<absolute path to the kcap binary>' git-hook
    event = post-commit
    event = post-merge
```

Only `kcap uninstall` removes it. When kcap goes another way (`npm uninstall -g`, deleting the app, removing
the Node version it was installed under) the entry stays. From then on every commit and every pull, in every
repository on the machine, prints `<path>: No such file or directory`. Git still exits 0, but it looks broken.
And when someone tidies that up by deleting the `command` line alone, git refuses every command:
`fatal: 'hook.kcap.command' must be configured or 'hook.kcap.event' must be removed; aborting.`

The hook must go away however kcap was removed.

## Goals

- A missing binary never prints anything and never fails a git command.
- The entry removes itself the first time git runs it after the binary has gone.
- A binary that only disappeared for a moment gets its hook back at the next refresh. This happens during an
  npm upgrade, an app update, or when the app takes over an npm install.

## Non-goals

- Guarding against hand edits that leave half a section. That check is git's own.
- Cleaning up entries left by kcap installs already removed. None of our code runs there any more.

## Anti-goals

- Putting back a hook the user removed by hand.
- Any extra cost per commit while kcap is installed.

## Approaches

1. **Remove on the first miss.** One shell line, nothing else. A commit that lands while an upgrade swaps
   the binary loses the hook, and only `kcap setup` brings it back.
2. **Remove on the first miss and leave a marker in kcap's own folder; refresh puts the hook back when it
   finds one.** Chosen. Removes the hook however kcap was uninstalled, and heals the upgrade race at the next
   refresh, which runs after every upgrade and app update. A section the user deletes by hand stays deleted,
   because no marker is written for it.
3. **Remove only after the binary has been missing for a day.** No marker, but date arithmetic in the user's
   git config, and refresh still has to clear the timestamp, so it is no simpler than 2.

## Design

- `hook.kcap.command` becomes:

  ```
  [ -f '<bin>' ] || { case $(git config --file '<config>' --get hook.kcap.command) in *''\''<bin>'\'' git-hook') git config --file '<config>' --remove-section hook.kcap && true > '<marker>';; esac; exit 0; } 2>/dev/null; exec '<bin>' git-hook
  ```

  - It ends in the kcap invocation, because git appends `"$@"` to a shell command, and post-merge passes its
    squash flag that way.
  - It removes the section only while the stored command still runs the missing binary. A git process that read
    the config before an upgrade repointed it (a long rebase or cherry-pick) runs the old command for every commit
    it makes, and must leave the new entry alone. A section the user deleted therefore leaves no marker either.
  - The marker is written only after the section is gone, with `true` rather than `:`: a failed redirection on a
    special builtin ends a POSIX sh before `exit 0`.
  - A bare `kcap`, written when kcap cannot find its own path, is checked with `command -v`, as `exec` resolves it.
  - Paths are single-quoted for sh; backslashes become slashes only on Windows.
- `<config>` is the file the installer wrote to. `<marker>` is `~/.config/kcap/git-hook-removed`, anchored to
  the home rather than `KCAP_CONFIG_DIR`, because the global git config belongs to the home. If that folder is
  gone the marker write fails silently, and nothing needs to come back.
- **Refresh:**
  - it takes the marker first, by moving it, so a hook that removes the entry after that leaves a new one;
  - with an entry present, it repoints the entry as it does today;
  - with no entry and a marker taken, it writes the entry again, and leaves the marker again if that fails;
  - with neither, it does nothing.

  `kcap plugin install --if-installed` calls refresh whether or not an entry exists, since an entry the hook
  removed is exactly the case refresh now handles. Install also takes the marker; remove deletes it.
- **Writing the entry** takes several git calls, and a hook can remove the section between them. Events without
  a command make every `git add` and `git commit` on the machine fail, while `git config` keeps working, so the
  installer reads the entry back after writing it, writes it again on a mismatch (three attempts), and removes
  the events if it never comes out whole.
- **Probe:** it asks whether the entry runs this binary: the command is either the old bare `'<bin>' git-hook`,
  or starts with this binary's guard and ends with `; exec '<bin>' git-hook`. A repository override that only
  ends in the invocation (`echo '<bin>' git-hook`) does not count. The daemon, which knows only the CLI path,
  needs neither the config file nor the marker path.
- Existing entries move to the new form at the next upgrade's refresh, because the stored command no longer
  matches the expected one.
- Help: `help-plugin.txt` Notes and `help-uninstall.txt` say the hook removes itself once kcap's binary is gone,
  and that refresh puts back one it removed that way.
- `AGENTS.md` gets one invariant line (my call): the hook removes itself when its binary is missing, and refresh
  restores only a hook that removed itself.

## Left to the builder

- Test layout. The real-git tests skip where the installed git is older than 2.54, which ignores config hooks.
