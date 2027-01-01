# UI actions: scripts add commands to the window

A script or an agent can add its own commands to the BeagleTerm window. Each one appears in the
places it names:

- the command palette (Go to, Ctrl+Alt+G);
- a folder's menu, in the file tree and in the file viewer's listings;
- a project's menu and its project screen (the Projects lens and the project's page);
- a linked worktree's row on the project screen;
- a host's menu in the sidebar, on the note a host shows while its connection has a problem.

When the user chooses one, the session server on that host runs the action's command there. The
command is told where it was started from (the host, the folder, the repository and branch, the
desktop and pane, and who asked). It can talk back with the usual `bctl` verbs: a question or a form
(`bctl surface ask`, `bctl notice post`), a message to another terminal (`bctl msg send`). It ends by
reporting a result: a toast, or a terminal to open beside the user.

BeagleTerm ships three actions built on this: **Start an agent**, **New agent here** and **Remove this worktree**
([below](#bundled-actions)).

```sh
# A terminal adds "Open the PR" to every folder menu while it runs, then goes.
bctl action register open-pr --title "Open the PR" --target folder --when repo -- gh pr view --web

# Installed: kept across restarts (written under the plugins folder), until removed.
bctl action register lint-here --install --title "Lint this folder" --target folder --target palette -- ./scripts/lint.sh

bctl action list
bctl action run lint-here --path ~/src/app      # as the user would, from a terminal or an agent
bctl action remove lint-here
```

A script started by an action reads its context from the environment and reports its result:

```sh
#!/bin/sh
# BEAGLE_ACTION_PATH, BEAGLE_ACTION_REPO, BEAGLE_ACTION_BRANCH, ... (see "What the command is given")
n=$(find "$BEAGLE_ACTION_PATH" -name '*.go' | wc -l)
bctl action result --toast "$n Go files in $(basename "$BEAGLE_ACTION_PATH")"
```

## Who owns an action

| Source | Made by | Lives | Removed by |
|---|---|---|---|
| `terminal` | `bctl action register` in a terminal (`action.register`) | until that terminal ends (or it removes it) | that terminal |
| `installed` | `bctl action register --install`, which asks the user first | across daemon restarts: one file each in `<plugins>/actions/<id>.json` on the host | the user: their window, or a terminal they allow |
| `bundled` | shipped with BeagleTerm, registered by the daemon at start (only when `bctl` is beside it: they run it by its full path) | until hidden or switched off (Settings › Add-ons) | hidden (not deleted) by the user's `remove`; `--install` of the same id is refused |

A live upgrade of the session server moves a `terminal` action with its terminal. If the new server ships or has
installed an action with the same id, that one stays and the terminal's is dropped.

The owner of a `terminal` action is the terminal its `BEAGLE_PROCESS_TOKEN` proves (`callerToken`,
AGENTS.md security item 6). Outside a BeagleTerm terminal, `register` is refused with `no-identity`.
`<plugins>` is `BeagleTermPaths.PluginsDirectory` (the `plugins` path setting, else
`~/.beagleterm/plugins`), so installed actions sit beside installed plugins and follow the same setting.
Installed actions are not per instance: like plugins and templates, they are the user's configuration.

**What stays in the user's menus is the user's to choose.** An installed action outlives the terminal that
added it and runs, when chosen, as the user's own act; so a terminal's `--install`, its re-register of an
id that is installed (a replacement), and its `remove` of an installed or bundled action each ask the user
first, in the window and on that terminal (`UserConsent`: a question naming the terminal, the action and the exact argv — every word,
uncut and JSON-quoted in a code block, and a note when the program is a path relative to the folder it
runs in; Allow or Deny, 10 minutes). Anything but Allow is refused: `user-declined`, `user-no-answer`,
`user-no-window` when no window is open to ask in, or `user-not-asked` when too many questions are open. The user's local window removes
without asking; a remote window cannot remove them. The menus say where an action came from: a terminal's
"from <name>", an installed one's "installed by <name>".

Action ids are unique on a host across all three sources: 1-64 of `a-z 0-9 . _ -`, starting with a
letter or digit (no `:`, and no Windows device name such as `con` or `nul`: an
installed action's id is its file name). Registering an id another terminal holds is refused with `taken`; registering one's
own id again replaces it in place.

## The record

```
{ id, title, description?, targets: [...], when, command: [argv...],
  source: "terminal"|"installed"|"bundled", ownerProcessId?, ownerName?, installedBy?, hidden? }
```

| Field | Rule |
|---|---|
| `title` | One line, 1-80 characters after control characters are removed. What the menu shows. |
| `description` | Up to 300 characters. The tooltip. |
| `targets` | One or more of `palette`, `folder`, `project`, `worktree`, `host`. |
| `when` | `any` (default), `repo` (the folder is in a git repository), `worktree` (the folder is a linked worktree's root). The daemon decides it, never the window. |
| `command` | An argv array, never a shell line: 1-32 words, each up to 1024 characters and 8 KB in all, no NUL. A shell is spelled out (`["sh","-c","..."]`). |

Bounds: a terminal holds 32 actions and a host 128 terminal actions; 64 installed actions. Past
either, `register` is refused with `too-many`. A host keeps 64 runs; when every one is still running, `run`
is refused with `too-many-runs` (a running run is never forgotten). A refusal is `InvalidParams` with `{reason, field?}`.

## Wire (`action.*`, capability `uiactions`)

| Method | Who | Does |
|---|---|---|
| `action.register {id, title, description?, targets, when?, command, install?}` | a terminal (token); `install`, or replacing an installed one, also the user's Allow | adds or replaces; `install` persists it. Replies `{id, source}` |
| `action.remove {id}` | the owner terminal; for `installed`/`bundled`, the local window, or a terminal the user allows | removes (a bundled one is hidden) |
| `action.list {subscribe?, window?, target?, path?}` | anyone | `{daemonInstanceId, actions}`; with `target` only that target's; with `path` each action carries `applicable` (its `when` for that folder) and the reply carries the resolved `context`. `subscribe` sends each change as `action.changed {daemonInstanceId, actions}` (the whole list) |
| `action.run {id, context: {path?, desktopId?, paneId?, processId?}, window?}` | a window (the user), or a terminal (its token: the caller) | validates the context, runs the command; replies `{runId, processId, context}` |
| `action.get {runId, waitMs?}` | anyone | `{run}`; with `waitMs` (≤ 600000) it waits for the run to end |
| `action.result {toast?, tone?, open?}` | the run's own process (token) | records the run's result and carries it out (below); replies `{runId, run}` (the run, with `result.opened` when a terminal was opened) |

`action.resulted {daemonInstanceId, run}` goes to the window that started the run (for a run a
terminal started: the window holding that terminal), when the command reports a result and when it
ends. The GUI relays `action:list`, `action:run`, `action:remove` and forwards
`action.changed` / `action.resulted` as `action:changed` / `action:resulted`.

### Context

The window sends facts: the folder `path` it was chosen on (absent for the palette with no focused
terminal, and for a host's menu), and the `desktopId`, `paneId` and `processId` (the daemon process of
the focused terminal) it was chosen in. The daemon decides the rest:

- `path` must be absolute, contain no `..` segment, and name an existing directory on the host
  (`bad-path` otherwise); it is canonicalised. With no path, the command starts in the home directory.
- `repoRoot`, `mainRoot`, `branch`, `isWorktree`: the repository the folder is in, read on the host
  (`RepoIdentityResolver`, the same read the Projects lens uses).
- `when` is checked against that; a mismatch is refused as `not-applicable` with what was missing.
- `by` is `window` or `terminal`; `callerProcessId` is the terminal that ran it (`bctl action run`),
  proven by its token and never taken from the request.

### What the command is given

It runs as a terminal of the daemon (a PTY no desktop shows, tagged `beagle:action`, kept out of the
dock's Unplaced list), in the folder, with every variable a BeagleTerm terminal has
(`BEAGLE_PROCESS_TOKEN`, so its `bctl` calls are its own) plus:

| Variable | Value |
|---|---|
| `BEAGLE_ACTION_ID` | the action's id |
| `BEAGLE_ACTION_RUN` | the run's id |
| `BEAGLE_ACTION_TITLE` | the action's title without a trailing "…"; also the name its run's terminal is shown by |
| `BEAGLE_ACTION_PATH` | the folder, or empty |
| `BEAGLE_ACTION_REPO` | the working tree's root, or empty |
| `BEAGLE_ACTION_MAIN_REPO` | the main working tree's root, or empty |
| `BEAGLE_ACTION_BRANCH` | the checked-out branch, or empty |
| `BEAGLE_ACTION_WORKTREE` | `1` for a linked worktree's root, else `0` |
| `BEAGLE_ACTION_DESKTOP`, `BEAGLE_ACTION_PANE` | where it was chosen, or empty |
| `BEAGLE_ACTION_BY` | `window` or `terminal` |
| `BEAGLE_ACTION_CALLER` | the terminal that ran it (`bctl msg send "$BEAGLE_ACTION_CALLER" …`), or empty |
| `BEAGLE_ACTION_CONTEXT` | all of the above as one JSON object |

A question it asks while the user waits (`bctl surface ask`, `bctl notice post --option`) opens in the
window that started the run, in front: the user chose the action a moment ago, so the question is
the next thing they expect.

### Results

`bctl action result` (`action.result`) takes, together or apart:

- `toast` (one line, ≤ 200 characters) with `tone` `ok|info|warn|bad`;
- `open {argv, cwd, title?, placement: "tile"|"desktop"}`: the daemon starts that terminal on this
  host in `cwd` (absolute, an existing directory) and asks the window to show it — focused when the user
  ran the action, never when a terminal did (only the user moves the keyboard) — beside what
  the user was looking at (`tile`, on the run's desktop) or on a new desktop named `title` (`desktop`);

To tell the terminal that ran the action (an agent), the command mails it itself:
`bctl msg send "$BEAGLE_ACTION_CALLER" "…"` — messaging is the mailbox's, not a second path here.

A run that ends without a result and exits non-zero is shown as a failed toast naming the action, with
`exit N: <the last line on its screen>`. A run is kept for 10 minutes after it ends (at most 64), so `action.get` can answer.

## Bundled actions

### Start an agent

BeagleTerm's "Go to" command palette runs `bctl agent-here start` on the focused terminal's
computer. A computer's sidebar menu offers this action too, while the computer shows a connection note.

1. The session server reports installed agents (`start.found`, as on the start page). Nothing starts
   or installs. Failed checks show errors, never "none".
2. A form lists installed agents and what BeagleTerm shows without setup. For direct Codex and
   Gemini CLI status reports, it shows `bctl hooks install <agent>` (hidden on native Windows or
   after hook installation). Below, `bctl agents setup` adds BeagleTerm's skills, and the tools for the
   agents that read them only from their own settings ([which](addons.md#agents)).
3. Choose an agent, folder (default: focused terminal's folder, otherwise home), and adjacent tile
   or new desktop. Optional first prompt: `claude`, `codex`, `agy`, `opencode` only. The form
   reopens to explain missing folders or unsupported prompts.
4. The agent opens focused in that folder.

It uses that folder's files; "New agent here" creates a separate worktree and also offers only
installed agents.

### New agent here

From a folder (file tree or viewer), a project's screen or the palette, on any host. Built only on the
API above (`bctl agent-here new`):

1. Reads the folder's repository. With none, it asks whether to start the agent in the folder itself,
   without a worktree, and then for the same choices as step 2 less the branch and base.
2. Asks in one form, every field filled in: the branch (`agent/<slug>-<yyyymmdd-hhmm>`), the base
   (origin's default branch, fetched first), the agent (claude, codex, agy, opencode, or a shell),
   where to open it (a tile beside you, or a new desktop) and an optional first prompt. The form says
   where the worktree will be made (`<repo-parent>/<repo>-wt/<last part of the branch>`, so a folder that is taken is fixed by editing the branch) and that uncommitted changes in
   the checkout are not carried over.
3. Makes the worktree (`git worktree add -b <branch> <path> origin/<default>`). A branch or folder that
   already exists is never reused or overwritten: the form comes back saying which.
4. Opens the agent in it, focused, and says what was created and where (a toast: `<agent> started on new branch <branch> · <repo>-wt/<folder>`).
   Started by an agent, it also mails that agent the path, branch and terminal.

### Remove this worktree

From a linked worktree's row on the project screen, its folder, or the palette. A worktree with no
uncommitted, untracked or unpushed work is removed with its branch at once, and a toast says so. One
with work that would be lost asks once, naming it ("3 uncommitted files, 2 commits not on any
remote"), with **Keep it** first; nothing is removed without that answer. The main working tree is
never removed.

## Where it is implemented

| Piece | Where |
|---|---|
| Wire contracts and limits | `src/BeagleTerm.Capabilities/UiActionContracts.cs` |
| The actions, owners, bounds, persistence | `SessionServer/Capabilities/UiActions/UiActionStore.cs`, `UiActionFiles.cs` |
| Runs: context, spawn, results | `SessionServer/Capabilities/UiActions/UiActionRunner.cs` |
| `action.*` | `SessionServer/Capabilities/UiActions/UiActionRpcHandler.cs` |
| GUI relay | `src/BeagleTerm/App/Handlers/ActionMessageHandler.cs`, `SmHandler` (router map) |
| The window's copy, menus, palette, results | `lib/stores/ui-actions.svelte.ts`, `lib/stores/ui-actions-wiring.ts` |
| CLI and MCP | `tools/bctl/action.go`, `tools/bctl/action_mcp.go` |
| Start an agent | `tools/bctl/agent_start.go` |
| New agent here / Remove this worktree | `tools/bctl/agent_here.go` |
| State models | `tests/Statewalk/models/ui-action-lifecycle.kdl`, `new-agent-worktree.kdl` |
