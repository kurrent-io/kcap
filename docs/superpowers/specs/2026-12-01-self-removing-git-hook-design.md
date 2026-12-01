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
- The hook removes itself the first time git runs it after the binary has gone.
- No interleaving of a hook run with a refresh, and no refresh that dies halfway, leaves the git config in a
  state git refuses.
- A binary that only disappeared for a moment gets its hook back at the next refresh. This happens during an
  npm upgrade, an app update, or when the app takes over an npm install.

## Non-goals

- Guarding against hand edits that leave half a section. That check is git's own. That includes an event the
  user adds under kcap's hook name in their own config: it leans on kcap's command, and when the hook deletes its
  file that event is left without one. `kcap uninstall` takes such events out.
- The desktop app on macOS and Linux runs no refresh after an in-app update, so an app install keeps an older
  entry until `kcap setup` or a plugin install moves it.
- Cleaning up entries left by kcap installs already removed. None of our code runs there any more.

## Anti-goals

- Putting back a hook the user removed by hand.
- Any extra cost per commit while kcap is installed.

## Approaches

1. **Remove on the first miss.** One shell line, nothing else. A commit that lands while an upgrade swaps
   the binary loses the hook, and only `kcap setup` brings it back.
2. **Remove the section from `~/.gitconfig` on the first miss and leave a marker in kcap's own folder;
   refresh puts the hook back when it finds one.** git writes one key per call, so a refresh takes several
   calls, and a hook removing the section between them leaves events without a command. A refresh that dies
   there, or two failed writes in a row, leaves it that way, and then every `git add` and `git commit` fails.
   The marker races the hook the same way.
3. **Remove only after the binary has been missing for a day.** Date arithmetic in the user's git config, and
   the same multi-call writes as 2.
4. **Keep the hook in a file of kcap's own, which `~/.gitconfig` includes; the hook deletes the file on the
   first miss.** Chosen. kcap replaces the file in one step, so no reader ever sees half a hook, and git skips
   an include whose file is missing without a word (checked on git 2.54). The include line records that the
   user opted in, so it takes the marker's place: a refresh rewrites the file while the line is there, and
   adds nothing once the user takes it out. After kcap is gone, one include line naming a missing file stays.

## Design

- The hook file is `~/.config/kcap/git-hook.gitconfig`, anchored to the home rather than `KCAP_CONFIG_DIR`,
  because the global git config belongs to the home. kcap writes it whole (temporary file, then rename), and
  replaces a link at that path rather than writing through it, because a refresh writes it even when nothing
  includes it:

  ```
  # kcap's git hook, rewritten by kcap. Off: git config --global hook.kcap.enabled false
  [hook "kcap"]
  	command = "<command>"
  	event = post-commit
  	event = post-merge
  ```

  The value is double-quoted, because the command holds `;` and `#`, which otherwise start a comment.
- The global config gets `include.path = <hook file>`, one git call. The user's `hook.kcap.enabled` stays
  there, untouched.
- The command:

  ```
  [ -f '<bin>' ] || { case $(git config --file '<hook file>' --get hook.kcap.command) in *''\''<bin>'\'' git-hook') [ -f '<bin>' ] || rm -f '<hook file>';; esac; exit 0; } 2>/dev/null; exec '<bin>' git-hook
  ```

  - It ends in the kcap invocation, because git appends `"$@"` to a shell command, and post-merge passes its
    squash flag that way.
  - It deletes the file only while the file still runs the missing binary, and looks for the binary once more
    first. A git process that read the config before an upgrade moved kcap (a long rebase or cherry-pick) runs
    the old command for every commit it makes, and must leave the rewritten file alone; an upgrade that keeps
    the path puts the binary back while the hook runs.
  - A bare `kcap`, written when kcap cannot find its own path, is checked with `command -v`, as `exec` resolves it.
  - Paths are single-quoted for sh; backslashes become slashes only on Windows. A newline in a path is written as
    git's `\n` escape, and include lines are read NUL-separated.
- An install can be in either global file git reads (`~/.config/git/config` and `~/.gitconfig`), so every step
  looks in both; a new include goes where `git config --global` would write it.
- **Install** writes the file if its content differs, adds the include line if no global file has it, and moves
  an entry older kcap wrote into a global file itself into the hook file. The file goes first, so the include
  never names one that is missing or not valid. An older entry is recognised by its exact command form,
  `'<path to kcap or kcap.exe>' git-hook`; any other `hook.kcap` key in a global file is the user's own and
  stays. Its events are unset first, and the command only once git reports no event is left.
- **Refresh** (`kcap plugin install --if-installed`, after every upgrade and app update) does the same, but adds
  the include line only when moving an older entry. It also rewrites a hook file nothing includes, because one
  naming an old binary would hold an install the desktop app is taking over; it never deletes one, since a
  refresh deciding a file is unused can race an install or miss an include the user wrote differently. With no
  git on PATH, as in the desktop app's refresh, it only repoints an existing hook file, which is kcap's own; a
  global file git cannot read fails it. When migrating, it unsets only the command value older kcap wrote.
- **Remove** takes out, in this order: events in either global file that would be left without a command
  (unless a command of the user's own stays to run them), any older entry, the include line (matched exactly),
  and the file. Events go before the include whose command they run, so an uninstall that stops partway leaves
  a valid config. A read git cannot answer fails the uninstall instead of counting as nothing to remove.
- **Probe:** the entry counts only when its command is exactly the one kcap writes for this binary and file, or
  the bare `'<bin>' git-hook` older kcap wrote, which stays until a refresh moves it. The CLI and the daemon
  both know the binary and the home, so they compute the same command.
- The desktop app's CLI adoption reads the hook file among the files that can name an install.
- Help: `help-plugin.txt` Notes and `help-uninstall.txt` name the file and say the hook deletes it once kcap's
  binary is gone.
- `AGENTS.md` gets one invariant (my call): the hook lives in its own included file, which it deletes once its
  binary is gone, and refresh rewrites the file only while the include line is there.

## Left to the builder

- Test layout. The real-git tests skip where the installed git is older than 2.54, which ignores config hooks.
