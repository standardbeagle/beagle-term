---
name: beagleterm-actions
description: Add a command to the user's BeagleTerm window - a folder's menu in the file tree, a project's or worktree's menu, a host's menu, or the command palette - that runs a script or tool on that host when they choose it, then reports back with a toast or opens a terminal beside them; also run, list and remove those commands (bctl action register|list|run|remove|result, action_register, action_list, action_run and action_remove MCP tools). Use when you made a script the user will want to run again from a folder, want to "add a command to the user's window menus/palette", "make a script the user can run from a folder", give them a one-click "lint here", "open the PR" or "deploy this", or want to start New agent here (another agent in a fresh worktree) from a terminal - instead of telling them a command to type.
---

# UI actions

A command you register shows up in the BeagleTerm window where you say: the palette (Go to,
Ctrl+Alt+G), a folder's menu in the file tree and viewer, a project's menu and screen, a linked
worktree's row, a host's menu. When the user chooses it, the session server on that host runs your
command there, in that folder. Prefer this to "run `./scripts/lint.sh` in that folder": the user
clicks instead of typing, from wherever they are looking.

## Register

    bctl action register lint-here --title "Lint this folder" --target folder --target palette -- ./scripts/lint.sh
    bctl action register open-pr --title "Open the PR" --target folder --when repo -- gh pr view --web
    bctl action register deploy --install --title "Deploy" --target project -- sh -c 'make deploy 2>&1 | tail -20'

- `--target` (repeat it): `palette`, `folder`, `project`, `worktree`, `host`.
- `--when repo` offers it only on a folder in a git repository; `--when worktree` only on a linked
  worktree's root. The session server decides, not the window.
- The command is an argv after `--`, never one shell line; spell a shell out (`sh -c '...'`).
- Without `--install` the action is your terminal's and goes when your terminal ends. `--install`
  keeps it across restarts, so it asks the user first (Allow or Deny in the window, naming the
  command, for up to 10 minutes); so do replacing or removing an installed action. `user-declined`: don't retry,
  keep it as your terminal's. `user-no-answer`: nobody answered. `user-no-window`: BeagleTerm is not open. Registering your own id again replaces it.
- Ids are 1-64 of `a-z 0-9 . _ -`. An id another terminal holds is refused (`taken`).

As MCP: `action_register {id, title, targets: ["folder"], when: "repo", command: ["gh","pr","view","--web"]}`.
Outside a BeagleTerm terminal there is no identity to own it, and registering is refused.

## What your command is given

It runs as a hidden terminal on that host, in the folder (home with none), with a BeagleTerm
terminal's environment (so its own `bctl` calls work) plus:

| Variable | Value |
|---|---|
| `BEAGLE_ACTION_ID`, `BEAGLE_ACTION_RUN` | the action and this run |
| `BEAGLE_ACTION_PATH` | the folder, or empty |
| `BEAGLE_ACTION_REPO`, `BEAGLE_ACTION_MAIN_REPO` | the working tree's root and the main tree's root, or empty |
| `BEAGLE_ACTION_BRANCH` | the checked-out branch, or empty |
| `BEAGLE_ACTION_WORKTREE` | `1` on a linked worktree's root, else `0` |
| `BEAGLE_ACTION_DESKTOP`, `BEAGLE_ACTION_PANE` | where the user chose it |
| `BEAGLE_ACTION_BY` | `window` or `terminal` |
| `BEAGLE_ACTION_CALLER` | the terminal that ran it with `bctl action run`, or empty |
| `BEAGLE_ACTION_CONTEXT` | all of the above as one JSON object |

A question it asks (`bctl surface ask`, `bctl notice post --option`) opens in front, in the window
that started it: the user just chose the action and expects it.

## Report the result

    bctl action result --toast "12 Go files in app" --tone ok
    bctl action result --toast "Ready" --open-terminal --cwd "$BEAGLE_ACTION_PATH" --title "tests" -- npm test -- --watch

- `--toast` is one line (200 characters), `--tone ok|info|warn|bad`.
- `--open-terminal --cwd DIR` opens one terminal on that host (focused when the user chose the action), beside the user
  (`--placement tile`, the default) or on a new desktop (`--placement desktop`). With no command
  after `--` it is the host's shell. A run opens at most one terminal.
- To tell the agent that ran the action, mail it: `bctl msg send "$BEAGLE_ACTION_CALLER" "..."`.

A run that exits non-zero without a result is shown to the user as a failed toast.

An example script, registered with `bctl action register count-go --title "Count Go files" --target folder -- ~/bin/count-go`:

    #!/bin/sh
    n=$(find "$BEAGLE_ACTION_PATH" -name '*.go' | wc -l)
    bctl action result --toast "$n Go files in $(basename "$BEAGLE_ACTION_PATH")" --tone info

## Run, list, remove

    bctl action list --path ~/src/app             # what applies to that folder, and who owns each
    bctl action run lint-here --path ~/src/app --wait
    bctl action get <runId> --wait
    bctl action remove lint-here

`action run --wait` exits non-zero when the run failed. As MCP: `action_list`, `action_run {id,
path, wait_seconds}`, `action_remove`. BeagleTerm ships `start-agent` (an installed agent in a folder the
user picks), `new-agent-here` (another agent in a fresh worktree, after one form) and `remove-worktree` (asks before losing any work):
`bctl action run new-agent-here --path ~/src/app` starts it as if the user had chosen it there.
Their commands are `bctl agent-here start`, `new` and `remove`, which read `BEAGLE_ACTION_PATH`
(or `--path`); run through an action, they ask the user in the window.
`list`, `run` and `remove` take `--host wsl://[Distro]` or `--host ssh://[user@]host` for another host.
