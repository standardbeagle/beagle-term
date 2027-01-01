# Enhanced commands

An alias swaps one command name for another. An **enhanced command** looks at the arguments too: `git status` opens
BeagleTerm's status view, while `git push`, `git status --porcelain` and everything else go to git unchanged.

Type the command as you always do. When a rule covers the line, the hint beside the command bar says what will open and
which key gives the other choice:

| Key | With the default setting | With "Enter runs the standard command" |
|-----|--------------------------|-----------------------------------------|
| `Enter` | the view | the standard command |
| `Ctrl+Enter` | the standard command | the view |
| `Ctrl+Shift+Enter`, in the console | the standard command, in a new pane | the standard command, in a new pane |

No hint means no rule covers the line: Enter runs it as typed, and `Ctrl+Enter` opens it in a new pane as before.

The block says which view opened and keeps the command as you typed it, in the history too. **Run standard** on the block
runs the command itself. If a view cannot open, for example outside a repository, the standard command runs and the block
says why.

A view opens as a tab in front of the pane. The next line you run brings the shell back to the front, with its output, and
the view stays one tab away.

## Built-in rules

| You type | What opens |
|----------|------------|
| `git status` | The status view |
| `git log`, with `-n 20`, `-20`, `--max-count=20`, `--all`, `--graph`, `--oneline`, `--decorate` | The commit graph |
| `git blame <file>`, with `-L from,to` | The blame view |
| `git mergetool`, and `git merge`, `rebase`, `cherry-pick` or `revert` with `--continue` | The conflicts view, only while files are still in conflict |
| `git rebase`, `git rebase <branch or commit>`, with `-i`, `--update-refs` | The [rebase preview](git-integration.md) on that base. Nothing changes until you press Apply there |

`git -C <folder>` works with each of them. An option the view cannot honour always runs git: `git status --porcelain`,
`git log --author=me`, `git blame HEAD~2 file`. So does a line with a pipe, a redirect, `;`, `&&` or a substitution.

`git rebase` stays git's own when the preview has nothing to offer: with any other option (`--onto`, `--exec`, `--autosquash`,
`--root`, `--rebase-merges`), with a branch to switch to first, when there are no commits to move, when some of them are
merges, while another rebase or merge is in progress, and when no branch is checked out. Two more are git's own because it
would choose or join commits in another way: `git rebase` without a base after the upstream was rewritten, and `-i` with
`rebase.autoSquash` on and `fixup!` commits to fold.

Other branches on your commits are listed in the preview with a checkbox each, with or without `--update-refs`. A branch
on your newest commit starts unticked, while git with `--update-refs` would move it.

If git does not answer the check in three seconds, the preview opens with a note that it was not compared with git; the
rebase does not run. A line typed while another command still runs is checked when its turn comes. If the preview has
nothing to show by then, nothing runs, and the block says so. If the preview is disconnected, it keeps what it shows, names the base
you asked for, and loads it when you reconnect.
Without a base it means the branch's upstream, as in git. A base like `HEAD~5` is kept as the commit it is when you press Enter.

`git diff` has no view to open, so it stays git's own.

## What is never replaced

Only a line you type at the command bar is looked at. Scripts, agents, `bctl` and MCP commands, PowerShell remoting
sessions and programs running in a terminal always get the standard command.

The session's host makes the decision, so it works the same in PowerShell and bash mode, on this computer and on a
WSL or SSH host. Shell aliases are followed: with `alias gs='git status'`, `gs` opens the view.
A rule of yours for `gs` itself comes before the rules for `git status`.

## Settings

**Settings > Shell > Enhanced commands** has:

- **Enter opens**: **The enhanced view** or **The standard command**.
- **Each rule**: use the setting above, always **Enhanced**, always **Standard** (then `Ctrl+Enter` opens the view), or
  **Off** (the rule is ignored).
- **Your own rules**: add, edit and remove them.
- **Reset to the built-in rules**.

### Writing a rule

A rule is a pattern and what to do with it: open a view, run another command, or run the standard command.

| Pattern | Matches |
|---------|---------|
| `git diff` | `git diff` alone |
| `git diff *` | `git diff` with exactly one argument that is not an option |
| `git diff ...` | `git diff` with anything after it |
| `git diff --stat ...` | `git diff` with `--stat` somewhere after it |

Words are compared after quotes are removed, so `git "status"` is `git status`. In your command, `{args}` stands for what
`*` and `...` took: with the pattern `git diff ...` and the command `lazygit {args}`, the arguments go
along, quoted.

The most specific pattern wins, and yours wins over a built-in one that is equally specific. To make an exception, add
a rule with a longer pattern that runs the standard command.

A rule that cannot be used is left out and listed with the reason; the others keep working.

## How it is stored

With the other preferences, under `settings.console.enhancedCommands`, as JSON with a version. Only what differs from the
built-in rules is kept, so new built-in rules arrive with an update:

```json
{
  "version": 1,
  "enter": "enhanced",
  "choices": { "git-log": "off" },
  "rules": [
    { "id": "my-1", "match": "git diff ...", "run": "lazygit {args}" },
    { "id": "my-2", "match": "git status -s ...", "standard": true }
  ]
}
```

If the text cannot be read, or a newer version of BeagleTerm wrote it, the built-in rules are used, the settings page says
so, and the text is kept until you choose Reset.
