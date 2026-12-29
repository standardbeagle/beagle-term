# One name for a terminal, one label for a host

Status: implemented (feat/one-name). Builds on the phone-card identity work (`card-identity.ts`,
`feat/mobile-card-identity`).

## The problem

A user looking at one Claude Code session saw it under a different name on each surface of the same
window: the pane header said `(shell)` and then the session's title, the Inbox said
`claude --dangerously-skip-permissions -c` on one card and `cdsp` on another, the status bar said
`(PTY)`. The same machine was `buildhost2` on one card, its `uname -n` on the next, and both on a third.
"To review" said `local`. Nothing tied a card to its pane.

Each surface made its own name from whatever it held. In the frontend alone there were eight rules —
`processDisplayName`, `processRowName`, `dockIdentity`, `unplacedLabel`, `cardIdentity`, the Inbox's
`terminalOf` (the turn's command line), the block header (`execution.command` + `titleWorthShowing`),
the status bar (`${command} (PTY)`) — and the daemon had three more (`ProcessRpcHandler.NameOf`, the
mailbox `Peer.Name`, the pane listing). They agreed only by accident.

## Inventory: where a name was computed (before)

| Surface | Rule | Source of the name |
| --- | --- | --- |
| Pane / block header | `ExecutionBlock` | `execution.command` (`(shell)` for `/x`), then `renderState.title` |
| Desktops rail row | `rail-cells` → `processDisplayName`, `processRowName` | layout row name, else project |
| Dock card | `dockIdentity` | given name > project > OSC title > folder |
| Unplaced (dock) | `unplacedLabel` | pane title > project > OSC title > command line |
| Inbox thread (inline terminal / command turn) | `rail-nodes.terminalOf` | the turn's command line |
| Inbox return / lost | `inbox-items` | the interruption's `what` (`local`, `PowerShell`) |
| Status bar | `StatusBar` | `${command} (PTY)` |
| Kill / close confirm, picker, overview, drag ghost | `processTitle` | layout row name |
| Phone cards | `cardIdentity` | project + agent face; given name in line 2 |
| Phone hosts | `TerminalsView` | `Your computer` for local, `hostLabelOf` otherwise |
| `bctl term list`, MCP `terminal_list` | `process.listActivity` | `name` = the spawn name (often the whole launch line) |
| MCP `process_list`, mailbox sender | `MessageRpcHandler.Peer.Name` | pane title, else spawn name |
| Consent questions | `ProcessRpcHandler.NameOf` | pane title, else spawn name |

Name sources that existed but were used unevenly: the user's Rename (`desktop:updateProcess
{nameSource:"user"}`, the layout row; `bctl term rename` relayed through the window), a tmux pane
title (`select-pane -T`), the program's OSC 0/2 title (`ManagedProcess._title`, Claude Code's session
title), the daemon's agent detection (`AgentProcessDetector`), the project the terminal started in
(`ProjectOfCwd`), the spawn name, and the command line.

Host names: `hostLabelOf` (frontend) — rename > the computer's self-reported name (`computerName`) >
SSH host part > backend label. The GUI backend decides `computerName` (`TransportConfig.ComputerNameFor`:
the reported host name, else the alias it was reached by).

## Decision 1: the daemon resolves a terminal's name

`TerminalNaming.Resolve` (`src/BeagleTerm.SessionServer/TerminalNaming.cs`) is the one rule. Inputs are
facts the daemon already holds; output is `{name, nameSource, commandLine}`:

1. **user** — a name someone chose: `process.rename` (ManagedProcess.GivenName), a tmux pane title, or a
   layout row the window renamed (`nameSource: "user"` on the daemon's own desktop row).
2. **title** — the agent's own session title: the OSC 0/2 title of a terminal running a detected agent,
   with spinner glyphs and `Administrator:` removed, and refused when it says nothing (`Claude Code`, the
   program's own name, a path). Only for an agent: a shell's `user@host: ~/dir` title is not a name.
   A title the agent set earlier in the same conversation counts when the live one says nothing
   (see Decision 2).
3. **agent** — `<agent> · <project>` (`Claude Code · beagle-term`); the folder label when it is in no
   project; the agent alone when neither is known.
4. **command** — a shortened command: the program's name and its arguments, cut at 48 characters.
5. **shell** — the shell's name (`bash`, `PowerShell`), also for a PowerShell that ran a command and stays open (`-NoExit`) or runs an
   encoded one.

`commandLine` (the raw command and arguments) travels beside it as secondary detail; no surface leads
with it when `nameSource` is anything but `command`.

The name rides every record a client reads: `process.activity` (the push), `process.listActivity`,
`process.list`, `process.unplaced`, `msg.directory`, mailbox senders and consent questions. A change of
name is a change of the record, so the push goes out when only the name moved.

Surfaces render it and never derive their own: `processTitle` / `processRowName` / `dockIdentity` /
`unplacedLabel` / the Inbox / the block header / the status bar / the phone all read
`processActivity.get(id).name` first. The old rules remain only as the fallback for a daemon too old
to send a name.

## Decision 2: the name survives reload, restart, live upgrade and `--resume`

Why Claude labels were lost:

- **Reload** — the window learned titles from the push only, so after a reload a quiet Claude session
  had none (fixed earlier by listing titles on connect, #129), and the Inbox never read the title at
  all: an inline terminal's card was its turn's command line.
- **Live upgrade** — the title went across only inside the screen snapshot; any agent whose screen
  snapshot was skipped or reset lost it, and the user's name (held in the window) never crossed at all.
- **Daemon restart and `--resume` / `-c`** — the process is new. Claude Code sets its session title
  only when the topic is (re)decided, so a resumed conversation reads `Claude Code` until the next
  prompt, and every surface fell back to the command line.

So: the hand-over now carries the given name and the title explicitly (`HandedProcess.GivenName`,
`HandedProgramState.Title`), and the daemon remembers the last real title of each agent conversation
on disk (`TerminalNameMemory`, `<data dir>/terminal-names.json`, keyed by the conversation id the
resume record or the argv names — `claude --resume <id>`, the SessionStart hook's OSC 7577 report).
A terminal resuming that conversation is named by it until the agent sets a new title. The file is
bounded (256 conversations, oldest dropped), written atomically, and holds titles only — never a
command line or a path. A user's rename is stored on the layout row (as before) and, through
`process.rename`, on the process and its row together, so it survives a reload and a restart.

`bctl term rename` and MCP `terminal_rename` call `process.rename` on the terminal's daemon: it no
longer needs a window, and the window hears it as a name change on the push.

## Decision 3: one host label per machine

`hostLabelOf` stays the one rule (the alias is a fact of the GUI's SSH config, not of the remote
daemon). Its order is now:

1. the user's rename of the host;
2. **the alias the user reached this computer by** — the SSH-config alias of this key, else of any
   other key the same computer (`computerName`) is known under; this computer's own daemon included,
   so the machine the window runs on and an SSH connection to it read the same;
3. the computer's own name;
4. the fallbacks (`This PC`, the SSH host part, the backend label).

The other names (the computer's own name, the address) go in the tooltip (`hostTitleOf`). `local` is
never printed: the interruption that said `local` now says the host's label. The phone uses the same
rule for its local host instead of `Your computer`.

**A card names its host only when that tells the user something** (`hostWorthShowing` in
`card-identity.ts`, used by the phone and the desktop Inbox alike): when the cards in view span more
than one host, and the card is not on the host the user is on (the computer the phone is linked to,
the window's own). Then it is said once, as a compact chip with the alias, never beside a second name
for the same machine. The phone's Terminals tab, by state (its default), mixes hosts and
follows the same rule; by project it groups cards under host headings, so there they carry no chip. The headline is always the terminal's name, never a host.

A card shows ONE host. The desktop name is not a host: it is the tooltip of the card's place, and it
is printed only when it says something the card does not (a desktop named after its host, its project
or the terminal's own name is not printed), so a desktop named after a machine no longer reads as a
second host name.

## Decision 4: one descriptor for every card

`terminal-descriptor.ts` builds the descriptor from the daemon's record (and the window's facts for
what the daemon does not know):

- **name** — the daemon's name (headline);
- **context** — project (+ branch) or folder, and the agent's face (`Claude Code`);
- **host** — `hostLabelOf`;
- **state** — the shared activity vocabulary, and how long it has been in it (`stateSince` on
  `process.activity` and `process.listActivity`, null when nobody knows; the phone then counts from when
  its page first saw the state and says no "since");
- **time on task** — since the current turn began (`turnStartedAt`, the daemon's `WorkingSince`: the
  moment the agent went from idle or waiting to working), never since the process started. A live
  upgrade carries it; null while working means nobody knows (an older daemon handed the terminal
  over without saying), and no time is shown;
- **work ongoing** — background work the agent holds (`6 shells, 1 monitor`, sub-agents);
- **current activity** — the agent's own words first: its OSC status line, its program-status record,
  the daemon's evidence line (spinner text / `Running …`), else the state word;
- **command** — secondary detail only.

`card-identity.ts` (the phone) and the desktop Inbox (`InboxLens`) both build from it, each laid out
for its screen:

- **desktop Inbox card** (`inboxCardModel`): the name as headline (the command line in its tooltip);
  a context line — project (branch) · agent · host · the desktop when it adds something; an activity
  line — the state word, the agent's own words, `on task 12m`, and the work it holds;
- **phone card** (`phoneCardModel`, `CardHeader`): the name as headline, the project, agent, host and
  desktop under it, and ONE line under the state — the agent's own words, else the time on task, else
  the work it holds.

`terminal-descriptor.test.ts` feeds the same record to both formatters and checks the headline,
context and host agree; `inbox-items.test.ts` checks a described terminal's Inbox card carries all
four (name + project, time on task, work ongoing, current activity).

## The phone's Terminals tab, by state

The tab opens in sections from the shared activity vocabulary (`mobile/terminal-sections.ts`): **Needs
you** (`needs-input`), **Working** (`working` and `stalled`; a stalled card keeps its own pill),
**Idle** (`ready`) and **Ended** (`disconnected`, collapsed by default). Each header is sticky with a
count; empty sections are hidden; this device remembers which it collapsed and which view it chose.

Inside a section the most recently active terminal comes first: its last output or turn end as the
daemon says, falling back to when the page saw its state begin; the process id breaks ties. The order
does not follow output: it re-sorts at once when a card changes section or comes or goes, otherwise at
most every 5 s (`RESORT_INTERVAL_MS`), never while a finger is on the list, and the moves animate
(not under reduced motion).

Wording: "Working" means what the desktop Inbox means by it and keeps the word. The Inbox's "To review"
also holds finished turns and notices, which here are Idle, so the section holding only what waits on
the user is "Needs you". "History" is past items; "Ended" is terminals that stopped. By project stays
one tap away and is where "New terminal here" lives.

## Decision 5: CLI and MCP

`process.listActivity` rows carry `name`, `nameSource`, `commandLine`, and the reply carries
`hostName` (the daemon's computer). `bctl term list` / MCP `terminal_list` print them; MCP
`process_list` / `msg.directory` rows carry the same `name` (the old spawn name moves to `spawnName`;
addressing by either still works).

## Not done

- A window rename reaches the terminal's daemon through its desktop row (`nameSource: user`), which
  is enough when the desktop lives on the daemon that runs the terminal (the usual case). A terminal on
  a desktop owned by ANOTHER host's daemon (a WSL tab on a Windows desktop) keeps its old daemon name
  until the window also sends `process.rename` to the terminal's daemon; the window does not yet.
  `bctl term rename` and MCP `terminal_rename` call `process.rename` directly.
- The dock's cards and icons and the rail's rows say a program in one way (`processLineOf`, `processStateLine`,
  `utils/process-line.ts`): the project first, with its letters and steady colour (`utils/project-face.ts`), then the
  name, then what it is doing and for how long. Two that would read the same are told apart by branch, else by number
  (`tellApart`). Both lists keep the user's own order (`utils/list-order.ts`): what
  needs the user is marked in its place, and a click or a change of state moves nothing. An ended
  terminal leaves both lists by itself, one that did not end cleanly only once it has been seen
  ([states](../states/ended-leaves.md)).
- `hostName` from the daemon is its computer's name: the alias a user reaches it by is the GUI's
  knowledge (its SSH config), so CLI output names the computer, the window names the alias.
- Antigravity sets no session title today; it is named `Antigravity · <project>` until it does.
