# Backlog: queued agent sessions that start as capacity frees

Status: phase 1 implemented (PR #155). Phase 2: the source-adapter interface and the worktrack adapter are built (§8.1, §8.2); Linear and Jira are researched, not built.
Date: 2026-12-08.

## 1. What it is

A **backlog item** is a new agent session that has not started yet: a prompt that, once admitted,
starts a fresh `claude` or `agy` terminal in a project on a host. Items wait in a per-host queue, grouped
by project. When the host has room, the session server starts the next one. **Pause** stops new starts,
globally or for one project. Agents that are already running are never touched.

Where things live follows the tmux model and "core owns decisions":

- **The session server owns it.** Each host's daemon owns the backlog of the work it will run
  (`SessionServer/Backlog/`). It holds the queue in its own database, decides the order, admits items,
  starts the terminals and follows them to their end. The queue survives a GUI restart, a reload, a VPN
  drop, a daemon restart and an upgrade.
- **Clients pass facts.** The window, `bctl backlog …` and the MCP `backlog_*` tools send a project
  reference, a prompt, an agent name and a priority. They draw what the daemon answers. No client
  computes an order, a cwd, an argv or a "why is it waiting".
- **The fleet is a provider, not the core.** Room on the machine is answered through a generic capacity
  seam (§4). The fleet code registers itself there, so core never names the fleet. With no provider,
  the core's running cap is the only gate.

## 2. The model

| Field | Meaning |
|---|---|
| `id` | `bl_` + 10 hex digits. |
| `project`, `projectName` | The daemon's project key (`origin:…`, `repo:…`, `folder:…`; `ProjectRegistry`) and its display name. A client may name the project by key, by name, or by a path inside one of its checkouts. The daemon resolves it. An ambiguous name is refused with the candidates. |
| `unassignedHost` | No host was chosen. It waits in the backlog of the user's own computer, unplanned (`no-host`), until a connected host takes it (§9.2). Its project may be one only another host has. |
| host | Otherwise implicit: the daemon the item was added to. That host's backlog starts it on that host. Remote `/commands` use remote resources, so a WSL project's item runs in WSL. |
| `agent` | `claude`, `agy` or null: none was chosen, and the backlog picks one at the start: the first installed one, claude before agy, whose AI accounts last until one refills, else the first installed. A start that comes to nothing, and a retry, pick again. A model or an effort needs an agent. Started interactive with the prompt as its first turn (`BacklogAgents.Argv`): `claude "<prompt>"`, and `agy -i "<prompt>"` (`--prompt-interactive`; agy's `-p` is non-interactive print mode). |
| `model`, `effort` | Optional: what the agent's `--model` and `--effort` get. Null is what its CLI is set to. Checked when the item is added against the one list there is (`BacklogAgents`), because a CLI ends at once on a name it does not know. `backlog.list` and `backlog.sources` answer with that list (`agents`), and no client keeps one of its own. A name of an agy model says its effort, so the two exclude each other there. |
| `permissions` | Null, or `{skipped, text}` for an item of agy that is not told to ask (§5.3): whether it asks only before risky commands, in words. Null too for one that started before there was such a word: it asks. `asksPermissions` is true for an item told to ask, for a move to another host. |
| `prompt`, `title` | At most 16,000 characters. The title (at most 120) defaults to the prompt's first line, cut to 60. |
| `baseBranch` | Optional. The branch its work starts from and ends on. Null means its project's, else the repository's default ([READY.md](READY.md)). Set when it is added. A move to another host takes it along, or is refused. |
| `cwd` | Optional absolute folder. Null means the main working tree of the project's most recently active checkout on this host, read at start time (`ProjectRegistry.MainCheckoutOf`). Either way this is the item's **checkout**; §5.1 decides whether it runs there or in a worktree of it. |
| `priority` | `urgent`, `high`, `normal` or `low`. |
| `rank` | The user's order within a priority band (§3). |
| `estimate` | Optional `{cores, memMb}`. The core never reads it; a capacity provider may. |
| `desktop` | Optional desktop reference. The started terminal is placed there (`desktop.placeRequested`). |
| `source` | `{kind, ref, url}`: `window`, `bctl`, `mcp`, `client`, or an adapter's kind (§8). |
| `state` | `queued` → `starting` → `running` → `finished`, or `failed`. |
| `reason` | Why the last start failed, or how a run ended (`interrupted: …`). |
| `processId`, `attempts`, timestamps, `exitCode` | What the item became and when. |
| `ranIn`, `worktree` | Where its terminal ran, and the worktree `{path, branch, state}` it was given when another item held its checkout (§5.1). `state` is `active`, `removed` or `kept: …`. |
| `keptWorktrees` | Worktrees of its earlier starts that still stand (§5.1): `{path, branch, state}` each. |

`waitingFor` / `waitingText`, `activity` and `why` are **derived on every read**, never stored, so every client
says the same thing:

- `waitingFor` is one of `paused`, `project-paused`, `retry-later`, `behind` (another item is next),
  `running-cap`, `capacity`, `no-session`, `no-host`, `no-agent` (none is installed), `held` or `not-saved`.
- `activity` is the running terminal's state in the shared vocabulary: `working`, `needs-input` or
  `ready`.
- `why` is that terminal's why-line (`ActivityWhy`): what it asks and since when. It is the same answer
  its tile, the dock and the project view get. The daemon announces a running item when it changes.
- `slot` is there while a running item's agent idles: `{held, finished, idleSince, text}`. `held: false` does not count towards
  the cap: the agent is `finished` and waits for the user, or it only waits for something that uses nothing here. `text` says
  which, and why an idle agent keeps its slot (§5.2). An older window shows every `held: false` as finished.
- `close` is there once a finished agent's terminal was looked at (§5.4): `{step, reason, text, at}`, with `step` `keptOpen`, `closing` or `closed`.
  `stayOpenUntil` is there while somebody asked for it to stay, and `lastMessage` is what its agent said last (at most 4000 characters, redacted), also after the close.

**Persistence.** `backlog.db` (SQLite, WAL) sits beside `desktops.db` and `projects.db` in the daemon's
data directory, and is loaded whole at start (`BacklogStore`).

- Each item is one JSON column. A later field is an additive change that needs no migration, and an
  older build ignores what it does not know.
- `user_version` moves only for a change an older build must not read. A database newer than the
  build is left on disk untouched.
- What somebody asks for (add, remove, move, edit, retry, pause, clear, a source added or removed) is saved
  or refused: the reply is `not-saved` with the reason ("Can't save the backlog: disk full"), and nothing
  has changed. What has happened anyway (a start, an exit, a renewed lease) stands in memory and is written
  as soon as the file takes it.
- An item is not started, and its task is not claimed, before that is on record. It stays queued with the
  reason `not-saved`. Every tick tries the file again, also one that could not be opened at the start.
- That its terminal is about to open is saved too, just before it does (`launching`). What became of the
  start may not get saved, and the next daemon must not take such an item for one that never began
  ([backlog-start](../../states/backlog-start.md)).
- A file that was deleted or emptied while the daemon runs is made again with everything the daemon holds. Only a daemon
  that takes over does not: the file was the other one's, so it says that the file is gone and changes nothing.
- A daemon that took over another's terminals and cannot read what that one wrote answers from what it
  has, takes no change and starts nothing until it can.
- The pause switches live in the same database, so a pause survives a restart.
- A test daemon keeps its `backlog.db` in its private temp root.

**Bounds.**

- At most 1,000 queued items per host.
- At most 200 ended items (`finished` / `failed`). Past that the oldest ended item goes, and its removal
  is logged.
- Nothing queued is ever dropped by age.

## 3. Ordering and fairness

The rule is decided in one place, `BacklogOrder.Next`, a pure function.

1. **Eligible** items are queued, not paused (globally or by project), and not held back after a failed
   start (`notBefore`).
2. **Within a project**: priority first (urgent > high > normal > low), then rank (the user's drag
   order), then age.
3. **Across projects**: take each project's head. The highest priority wins. Among heads of equal
   priority, the project that started something least recently goes first, so projects take turns.
   Fifty items in one project cannot starve one item in another. Ties then go to age.

Reordering puts an item just above another (`beforeId`) and takes that item's priority, so a drag lands
exactly where it was dropped. It can also send an item to the top or the bottom of its project. Ranks
are halved into the gap and re-spaced when the gap runs out.

Not in phase 1 (open decision 6): a per-project running cap and weighted shares.

## 4. Admission: the loop and the capacity seam

`BacklogService` runs a tick every 5 seconds, and at once on any change: an add, a resume, a reorder, a
retry, or an item's terminal exiting. Ticks never overlap.

1. **Reconcile.** A `running` item whose terminal is gone is `finished`. If it ran under an earlier
   daemon, it is finished with reason `interrupted` after a 30-second adoption grace, because a live
   upgrade hands terminals over and keeps their ids. It is never re-run on its own, since it may have
   done half its work.
2. **Running cap.** While fewer than `MaxRunning` items hold a slot, the loop considers the next item. A
   `starting` or `running` item holds one, unless its agent has finished and waits for the user (§5.2). `max-running "3"` in the host's `backlog.kdl` (READY.md, "Items of an older build") sets the cap, and counts at once when it is changed (`docs/design/live-settings.md`; `bctl backlog limit 3`): fewer than run now ends none, and none starts until there is room. Without it `BEAGLE_BACKLOG_MAX_RUNNING` does. With neither, two may always run, and more
   while the capacity provider can tell the machine's room and the AI accounts of the item's agent last until one refills (below), never more than 16
   (`BacklogService.Limit.cs`, open decision 2). Where nothing can tell the room it stays at two: without tman, with the
   fleet gate off (no start is booked then), and on an agents queue without slots. Threads of `/claude` chats hold slots of the same count (`docs/design/chat-threads.md` §3.8).
   "Start now" in a window lets that one ready item start although the cap is reached (`BacklogItem.MayPassLimit`; statewalk model
   `backlog-places`). It still needs the provider's room, its files free and no pause, and nothing else starts until the count is under the cap
   again. An agent's `bctl backlog start` only puts the item first.

   **What bounds the number that work at once.** An agent whose wait ended goes on without asking, and counts from the next tick, before
   any start is considered: it goes before every new start. So more than the cap can work for a while, namely those that hold a slot and
   those whose waits end together. Three things pull it back: nothing starts while the count is at the cap or over it; without a set
   number, no more than two agents run on AI accounts that would all run out before one refills; and an account's own limit stops its agents.
   There is no ceiling over the agents that wait: they are bounded only by the items that may run beside each other (each keeps its
   files, §5.1).

   **When an agent's AI accounts are short** (`AccountOutlookRules.ShortageOf`; the planner asks the same). All accounts of that agent this host is
   signed in to count together: what is left of each week, up to the user's cap (ai-usage's `claudeCaps`), is spent at the slower pace
   measured on those in use. They are short when that ends before the first of them refills, or when none has anything left. One
   that lasts by itself is enough for no. An account of another host, one whose sign-in has ended and one that could not be read now do not count,
   and not known is no. The wait names the accounts, how long they last and what the user can do.

   **Going from one account to the next.** Every new Claude agent (an item, a chat's thread, the planner) starts on the account that
   `ai-usage pace --agent --here` names, with that account's config folder, so new work moves on by itself while another account signed in on this
   host has room. A session that runs keeps its folder and is never moved. When its account is used up it stops, until the refill or until
   the user signs that folder in to another account (the Claude accounts card, one folder at a time) and presses Resume.
3. **Capacity.** Ask the provider about that item: `IBacklogCapacity.Check(item)` returns `free`, `full`
   (with a sentence) or `unknown`. `full` stops the tick, and the head waits with `waitingFor: capacity`.
4. **Book, then start.** Book the room with `AcquireAsync` (bounded to 2 minutes), mark the item
   `starting`, and start the terminal (§5). The booking is bound to the new terminal, or released if
   the start fails. No room in that time is no failed try: the item is in line again and waits with `waitingFor: capacity`, and the
   next tick asks once more.
5. Repeat until something blocks. One start runs at a time.

### 4.1 The processor

The cap counts agents, and one that only waits gives its slot up, so a cap alone lets new ones in for as long as others wait. Before the cap
each item is therefore asked what this host's processor can take (`BacklogCpuRoom`; states: [backlog-admission](../../states/backlog-admission.md)).
It is read at every look, at most every 10 seconds.

- **Pressure.** At 40 % CPU pressure over five minutes (`avg300` of `/proc/pressure/cpu`) nothing starts by itself any more, and it goes on
  once the pressure is under 25 %. The gap keeps starts from going on and off. Both are settings (`docs/design/live-settings.md`). A server
  that has just started waits for the lower level. Where the host does not tell its pressure (Windows), only the free cores count.
- **Young agents.** An agent that started less than five minutes ago counts at what agents usually use, whatever it uses so far. While there
  is one, the next starts only if the free cores less all of these still hold one more.
- **What agents usually use** is learned: what an agent and all it started have used, divided by its age, once it ran for 15 minutes. Each
  agent moves the figure by a fifth. Only on Linux: elsewhere the system forgets what ended programs used, and the start value stays. It starts at one core, is never under a quarter, and is kept in `backlog-agent-use.json` beside `backlog.db`.
- **Low priority means idle time.** Such an item needs a pressure under the lower level, and its usual use and a quarter of the cores free
  (on a small host: half of them). While it waits for that, others may start.
- **Who is exempt.** What the user started with "Start now", a plan the user asked for, and a chat's thread, before which the user sits. All
  of them count as young agents. Planners the server starts by itself wait like items. An agent that
  reopens a finished item is told no while the processor holds it back.
- **Said on every item it holds back**, not only on the head, with `waitingFor: capacity`: "waits: this machine is short of CPU", or for low
  priority "waits: low priority starts when this machine has CPU to spare".

Nothing that runs is paused or stopped for it, and memory is not looked at. A server of the tests, and the E2E backend
(`BEAGLE_BACKLOG_CPU_STOP_AT=off`), do not ask the processor: other tests keep it busy.

The seam, in `Backlog/BacklogCapacity.cs`:

```csharp
interface IBacklogCapacity {
    string Name { get; }
    BacklogRoom Check(BacklogItem item);                                 // cheap, every tick
    Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct); // book before start
}
interface IBacklogGrant { void Bind(string processId); void Release(string why); }
```

The core owns the mechanism: the loop, the order, the pause, the cap, re-queueing and the reasons. The
provider owns the resource decision, as in the plugin design's spawn admission hook
(`docs/design/plugin-architecture.md` §4.4).

**The fleet provider** is `Fleet/FleetBacklogCapacity.cs`. It registers on the seam from the fleet
wiring.

- Room means a free slot in this host's tman `agents` queue with **nobody already waiting**, so a
  backlog item never jumps ahead of an agent terminal the user started.
- On a tman that budgets the queue by cores and memory instead of slots, room means the item's
  `estimate` fits what the queue has free.
- No tman, or a machine that has not been polled yet, answers `unknown`, and the running cap decides.
- A start books the agent slot exactly as a user-started agent terminal does
  (`FleetAllocations.AdmitAgentAsync`, the `HandedAgentSlot` path). The hold is bound to the started
  terminal, so the fleet panel, `fleet status` and the over-use checker see it like any agent.

When the fleet becomes a plugin process (plugin-architecture phase 4), this class becomes the plugin's
answer to a `plugin.backlogCapacity` call over the same seam. Core does not change.

## 5. What a started item becomes

`ProcessRpcHandler.StartBacklogItemAsync` starts an **ordinary agent terminal**. Nothing about it is
special once it runs.

- **Program and folder.** It runs `claude "<prompt>"` or `agy -i "<prompt>"`, with `--model` and `--effort` when the item has them, in the folder §5.1 chose:
  the item's checkout, or a worktree of it.
- **Session manager.** It starts unheld in one of the daemon's live session managers, like "New
  terminal here". No client's disconnect ends it.
- **Tokens.** It gets its `BEAGLE_PROCESS_TOKEN`, its question token and the agent plugin directory, as
  every spawn does.
- **Name** (#149). It is titled `<projectName>: <title>`, so the rail, the dock's Unplaced list and the
  Projects lens all lead with the project. It is tagged `backlog:<id>`.
- **Placement.** With a `desktop`, the windows are asked to place it there. Without one, it waits in the
  dock's Unplaced list and the Projects lens, which is where background work already goes.

**A failed start goes back to the backlog with its reason.**

- A spawn error (`spawn-failed: …`) re-queues the item with `notBefore = now + 30s × attempts`. After 3
  attempts it is `failed` until the user presses Retry.
- A start that can never work fails at once, with no retry: `no-folder` (the project has no folder on
  this host) or `agent-not-found` (`claude`/`agy` is not installed there).
- A start that fails so that **nobody can tell whether its agent runs** (`start-unsure`: the program was started, and its
  terminal can be neither used nor ended) fails at once too. It is never tried again by itself, for that could put a second
  agent on the work, and its worktree is left alone. Its folder counts as taken, so another item there gets a worktree, and
  neither "Clear finished" nor the limit on ended items forgets it. Its lease in the source is neither renewed nor given
  back until the user presses Retry, or removes the item or its source. The lease itself may run out in the source before
  that, and another host may then take the task: a Retry finds it taken, and the item leaves the backlog as any import does
  whose task went to somebody else.
- A start that **could not be tried** for a reason that is not the item's does not count as an attempt.
  The item stays queued with `waitingFor: no-session` ("Waiting for a session on this host (open
  BeagleTerm)") when the host has no live session manager to start it in.
- A restart that catches an item `starting` puts it back in the queue, with reason `interrupted`, and this is no counted try. One whose
  terminal was already opening counts as `running` under the earlier daemon: its agent may have done some of the work, or
  still be at it. Its terminal's id was saved before the terminal opened, so step 1 above finds it or ends the item.
- A start that fails after its terminal opened has been made: the item is `running`, and no second agent is started.
  A live upgrade waits for the start instead, and starts nothing until the new daemon serves
  ([live-upgrade.md](../live-upgrade.md) §5.6).

**The end.** When the terminal exits, its item is `finished` with the exit code. The exit frees its
place, and the next item is admitted at once. An agent that is done but whose terminal is still open gives
its place up earlier (§5.2).

### 5.1 Worktrees: only when somebody already works in the folder

Two agents editing one working tree trample each other, but a worktree for every item would leave a
folder per task and hide the work from the user's own checkout. The rule (decided by the user) sits
between: **an item uses the checkout when nobody works there; one that starts while another item or any
agent still works in that checkout gets a fresh worktree.**

- **Decided by the service** (`BacklogService.TryStartNextAsync`, `Taken`) last, once capacity is booked and the
  item's source has answered, just before its terminal starts. Its checkout is its `cwd`, else the project's root on
  this host: the repository's main working tree, never a linked worktree somebody made, whose folder they may remove
  with all that is beside it (only a bare repository has no other). It needs a worktree when somebody else works in that same working tree (a folder inside a tree is in it):
  another `starting` or `running` item of any project (`WorksIn`: its worktree, else its checkout), or **any agent on
  the host, whoever started it** (`AgentFolders`: agents in terminals, `/claude` and `/acp` chats, threads). An idle
  agent counts: it may have unsaved work there, and its user may have another word for it. An item already in a
  worktree does not hold the checkout, so once the checkout is free the next item is back in it. A root that is itself
  an item's worktree stands for the checkout that worktree was made from, and a thread's worktree is never a
  project's root.
- **Made by `IBacklogWorktrees`** (`GitBacklogWorktrees`, over the host's `git`):
  `git worktree add -b bl/<id> <parent>/.worktrees/<repo>-bl-<id> <HEAD>`, from and beside the repository's main folder.
  `<HEAD>` is that of the item's checkout, or the commit its plan was checked against. A checkout that is a linked worktree gives
  the commit only: it may be removed while the item runs. Only a bare repository and a submodule, which have no such main
  folder, get theirs from and beside the checkout. Not inside the repository, and all in one folder beside it, so the folder that holds the user's
  projects does not fill with them. One made elsewhere by an earlier version stays where its item says it is. Where an earlier start still has that folder or branch, the next free name is taken (`-bl-<id>-2`, `bl/<id>-2`, …).
- **On record before it is made** ([backlog-worktree](../../states/backlog-worktree.md)). The item says which worktree it is
  about to get (`worktree {path, branch, baseSha, checkout}`, state `active`), so a daemon killed in between leaves nothing
  that nobody knows of. If that cannot be saved, nothing is made and the item waits (`not-saved`). The terminal starts in
  it. A checkout that is not a git repository cannot be copied, so (asked before anything is booked or claimed for it, and
  again at the end) the item goes back to the queue, says why, and is tried again every 30 seconds (not counted as an
  attempt); other items go on. A failure to make one is an
  ordinary failed start (`worktree-failed: …`, retried with backoff).
- **What this does not stop.** The user may open an agent where an item already works, and an agent may edit
  outside its own folder; the daemon refuses neither. An agent whose folder the host cannot say is not seen.
- **Model:** `tests/Statewalk/models/backlog-folder-race.kdl` (`docs/states/backlog-folder-race.md`).

**Cleanup when the item ends** (exit, a start that did not happen, or a restart that found the terminal
gone). Keep work, never keep clutter:

- uncommitted changes, untracked files included (`git status --porcelain --untracked-files=all`) →
  **kept**, `kept: uncommitted changes`;
- commits that neither the base it was made from nor main has → **kept**, `kept: N commits not on main`. Pushed is not
  merged: it goes with its branch once its work is on main (§11);
- otherwise → `git worktree remove`, run in the repository's own git folder as the worktree names it
  (`git rev-parse --git-common-dir`), so it works when the checkout the worktree was made from is gone, and `git branch -D bl/<id>`; the item says `removed`.

A check that fails keeps the worktree (`kept: its state could not be read`): "could not tell" is never
"nothing to lose". A kept worktree is brought to main or dropped (§11); until then its item can't be removed or cleared. Retry starts in a worktree of its own (or in the checkout, if that is free by then), and the item
keeps naming the earlier one in `keptWorktrees`. Where git had made the branch but not the folder, the branch is deleted if it
still points at the commit it was made from. Cleanup runs off the admission loop and announces the item again when it
settles.

### 5.2 An agent that uses nothing here gives its slot up

An agent that has done its work sits at its prompt until the user closes its terminal. Its slot used to be held
until then, so two finished agents could keep every queued item waiting for as long as nobody looked.

**The rule** (`BacklogSlotRule`, decided by the service on every tick): an agent that is done, and stays so for
`BacklogService.IdleGrace` (2 minutes), stops counting towards the running cap. The item stays `running` and is
shown as **"finished, waiting for you"**. Its terminal goes on until nothing needs it (§5.4), and until then it keeps its worktree or checkout: the
user may still have a word for it, so a new item of the same project gets a worktree (§5.1). An
item that names no folder is placed against the project's main checkout, never in such an agent's worktree.

**When it works again** it counts again, from that tick. That can put the host over its cap: nothing running is
stopped, and new items wait until the count is back under it.

**Idle is not done.** An idle agent is done only when all of this is known:

| Fact | From |
|---|---|
| its turn ended, by its own word and not by its screen | the `Stop` hook; an interrupt, an API error or usage limit (`StopFailure`) or the idle reminder alone is not that word |
| nothing runs behind its turn | `background_tasks` on the hook, and its subagents and tool calls |
| it did not schedule itself to go on | `session_crons` on the hook; and the daemon is not about to continue a turn that a restart cut |
| it asked nothing | its closing message (`last_assistant_message`) does not end on a question, no question or review of its is open, its state is not `needs-input` |
| no terminal it started still runs | who started each terminal: the program whose token came with the spawn, split, new window or respawn |

**A slot counts work that uses this host** (added 2026-12-24: two agents that waited for runs on other machines, one of
them for a job that never ended, held both slots for hours). An idle agent that is not done gives its slot up too when:

| It waits for | After |
|---|---|
| the user: a question, a permission prompt | 15 minutes (`BacklogSlot.AnswerGrace`) |
| a shell, a monitor, a terminal it started or a wake-up it scheduled | 1 minute (`QuietGrace`) |

An agent whose turn is over with a question it posted still open (a card) gives its slot up at once.

**An agent that is known to only wait gives it up on the first look** (`BacklogWaitRule`, added 2026-12-28), without the minute
of quiet, and also while its turn is still open. The process tree says so:

- Everything alive behind it is a command that waits: `fleet-run … -- …`, a run through tman's queue, `gh pr checks`, `gh run watch`,
  `sleep`, `tail -f`, or a loop over these; or, with its turn over, nothing but a wake-up it scheduled. The shell around the wait and
  what reads its output (`tail`, `grep`, `tee` and the like) belong to it. What the awaited run prints or uses is not the agent's activity.
- In an open turn, every open tool call is such a command. A second call of another kind keeps the slot.
- No subagent, teammate or other agent of its works. Its own helpers (MCP servers) are idle, and so is every job it let go of
  (`nohup … &`): that has left its tree, and is found by the terminal's `BEAGLE_PROCESS_ID` in its environment. Idle is less than
  10 % of a core between two looks 30 seconds apart, so the slot of an agent not looked at before comes free at the second one.
- Anything not recognised keeps the rule and the graces above. That includes `ssh` to another machine, a script of the
  repository that polls inside itself, and a run that joins no queue (`fleet-run --unbooked-ok`, `tman run --no-queue`): it has no
  room of its own. An alias of tman that joins no queue by its own settings is not told apart, and counts as a wait.
- A loop that asks something between two sleeps goes on counting as a wait for 20 seconds of that (`BacklogWaitWatch.PollGrace`),
  as long as the command uses next to no CPU beside its waits. A loop that builds between its sleeps keeps the slot, and a
  command that worked here before it waits (`pnpm build && fleet-run …`) gives it up some 30 seconds into the wait.

Linux only: where the process table has no command lines (macOS, Windows) the graces above decide. A command line is only
compared, never logged or shown; the slot's text names the kind of wait. An item whose agent waits within its turn keeps
its files, as its work is under way.

`free-waits "when-quiet"` in the host's `backlog.kdl` brings back the rule without this, for the backlog, chat threads and the fleet's booking of agents alike;
`"at-once"` is the default. What it frees: [SLOT-REPLAY.md](SLOT-REPLAY.md). Model: [backlog-slot](../../states/backlog-slot.md).

In both cases of the table whatever still runs behind it must have been quiet for a minute: `HostUse` reads the CPU of the process
trees of its terminal and of the terminals started from it, at any depth, every 30 seconds and only while it rests, and
calls less than 10 % of one core quiet. An agent can go on working beneath a question it asked, so while one is open its own
terminal is measured even when nothing is known to run. What a job's command says is never the evidence. The slot is kept:

- while a subagent, a teammate or another agent of its works: agents use next to no CPU. A cloud session works elsewhere, and an
  agent in a terminal it started that only waits for a job is judged by what the job uses;
- while something runs behind it and the host cannot say what that uses: no process table (macOS), or processes that left the
  tree with more than half a second of CPU. Where there is no process table and nothing is known to run, a question still frees
  the slot after its 15 minutes;
- while the daemon is about to continue it.

Such an item is not finished: it stays shown as waiting, with what it waits for and since when ("it waits for “suite on
another machine”; its slot is free"), `slot.held` is false and `slot.finished` is false, and no run length is recorded. The name is
the agent's own description of the job, with what has the shape of a credential masked. As above, the agent counts
again when it goes on or its job uses this host again, also over the cap, and nothing is stopped. It does not count again
because the same rest goes on for another reason (the question was dismissed, the job ended). A chat's thread gives
its slot up the same way and keeps its program running. An agent that waits inside a tool call of its turn, with no question open, counts as working unless the wait is a known one (above). What a container or a service
does for the agent outside its process trees is not seen, nor is the CPU of children that began and ended between two looks on Windows.

**agy** has no hooks here, but it says its state in the terminal (OSC 7501), and that is its account: `done` is a turn that ended
with nothing left running, while an interrupt leaves it `idle` and background work keeps it `working`. What `done` does not say is
whether its closing message asked something, so it is not taken for finished: its slot is given up as for a question, after 15
minutes with nothing busy behind it. Models: [backlog-slot-agy](../../states/backlog-slot-agy.md).

An agent that does not say how its turn ended (after `/clear`, or read off its screen) gives its slot up once its files are free
([READY.md](READY.md)): it has rested for 15 minutes and all it did is on main, or the user said what became of its work. This is on record, so a
live upgrade does not take the slot back.

Any other idle agent keeps its slot. Where the reason is known, `slot.text` names it ("a background job of its
still runs"). Where the daemon cannot tell (an older Claude Code that leaves a field out,
an agy that says nothing of its state), the slot is kept too and the text says what is missing. The item waiting for the cap names the
holders and since when: `2 of 2 backlog agents running; “Port the parser” idle since Dec 21 14:05: only its screen
says that its turn is over`.

- `bctl` sends the counts and the closing message's tail (at most 8 KB) with a `Stop`; the prompts of scheduled
  wake-ups are not sent. The daemon reads the tail for a question and keeps only the answer.
- Only a `Stop` gives an account, and each one replaces the last, with "did not say" where it carries nothing. It is
  one report with its background list, applied whole or not at all. Hooks land out of order, so they are ordered by when
  they fired (`at`): one from before the turn's newest report is ignored. The idle reminder does not count as newer, as
  it only repeats that the turn is over: a `Stop` that lands after it still gives its account. A `Stop` gives none
  when a subagent that stopped after it saw work still running: the `Stop` did not know of it.
- A Claude that the agent runs itself (`claude -p` in a tool call) inherits the terminal's identity and its hooks. The
  hooks name their session (`session`), and while the terminal's own session works, or has work behind its turn, another
  session's hooks are ignored. Otherwise a new session takes over. One the user starts at the prompt (`/clear`, or
  `/resume` with no tool call running: `sessionSource`) takes over even then, as the end of the old one may be lost.
- Taking a slot takes a while (room, the source's lease, a worktree). The cap is checked once more just before the
  terminal starts, and an item whose slot went back to its agent meanwhile waits on, with no attempt counted. Its lease
  is given back first: until the source has answered, the item is not claimed again.
- A restart changes no slot. `backlog.db` (`slots`) keeps each agent's rest: what it is, since when, and whether its slot is free.
  The next daemon counts from there at once, and a grace under way goes on. What the agent's processes had used of the host goes with its
  terminal (`HandedRest`), as do the account and who started what, so one that worked meanwhile is seen to have. An agent whose state
  the next daemon can't establish holds its slot, and so does one whose terminal is taken over late, until then. What is kept is dropped
  when an older build ran since: the row names the daemon that had the item.
- The fleet's `agents` booking (§4) follows the same rule, for every agent terminal and not only the backlog's:
  [fleet-allocation](../../features/fleet-allocation.md), "A resting agent books nothing".
- The lifecycle is modelled in `tests/Statewalk/models/backlog-slot.kdl`; its unprotected variant frees the slot of
  any idle agent, and the check on it fails. `checked/backlog-places.kdl` covers several agents that go on at once while
  another starts, and a job that never ends; its variant starts without counting again. A restart is an action of
  `backlog-slot`, and the variant that starts the grace afresh fails.

### 5.3 agy asks only before what is risky

Every item of agy, from a source or not, starts in a worktree of its own with permission rules like Claude's auto mode
(`AgyAutoRules`), given for that session with `--settings`; no config file of agy's is written. Before, it started with
`--dangerously-skip-permissions`, which left no check at all.

- **Unasked:** any command or script, and reading and editing in the worktree.
- **Asked:** administrator rights; a push that forces, deletes or prunes; publishing and deploying; a recursive delete of a path
  outside the worktree, or that starts with `~` or a variable or has `..`; the user's keys and showing an `.env`; git's hooks and the settings of agents.
  A write of its file tool outside the worktree is asked about by agy itself, but not one in `/tmp` (measured with 1.6.5).
- **A guard, not a sandbox.** agy compares the words of a command. It does not see what a script does, nor where `>`, `cp` or `mv`
  write, and of what `bash -c` is given only the plainest cases are known.
  Its read tool is asked about an `.env` at the top of the worktree only. `docker buildx build --push` passes, although a rule fits it. Whoever needs a limit needs a container or another account.
- **The user's own rules stay.** agy takes the rules it is started with instead of those in the user's `settings.json`, so the user's ask
  and deny rules are read there and passed along, on the command line. When they can't be read, or the folder's name can't stand in a
  rule, agy starts without ours and asks, and `permissions` says so.
- **Not agy's own Auto mode** on Linux and macOS: it needs user namespaces, which Ubuntu restricts, and asks before every command without them.
  **On Windows** it is used, because agy's documents say a rule there takes a whole command line only; where it is not to be had, agy asks.
- Measured with agy 1.6.5 on Linux: ask wins over allow, also over `command(*)`; a `regex:` rule is one pattern for each word, from the
  first; every part of a pipe or `&&` is compared, behind `timeout` and `env` too. **A command with `$(…)`, braces or a redirect to a file
  passes every rule of several words**, and `command(*)` allows it; a rule of one pattern is compared with its whole line. So each risk is
  said twice, and the user's own ask and deny rules get such a second rule too.
- **Only in a worktree of its own.** Such an item gets one even when nobody works in the checkout. Where none can be made (no git,
  a failure), it starts in the checkout **without** the rules and asks each time, and `permissions` says so to every client. So does one
  that settles a branch in that branch's own folder, which the daemon did not make for it.
- **Whoever can write a task decides what such an agent does**: the writers of a connected tracker, and any agent that can add an
  item, rewrite a waiting one or change a source.
- **A source can have its agy ask** (`skipPermissions: false`, kept as `AsksPermissions`; the checkbox in the window,
  `--ask-permissions` in `bctl`). It counts at once for what the source imported before and has not started. Anyone may turn it
  on. Only a window ends it (`window-only`), and only a window removes such a source; one that an agent adds of the same kind in
  that project asks too. It covers the source's items, not one an agent adds itself with the same task.
- agy also asks whether it may trust a folder it has not seen, with the rules or without. For a worktree the daemon made for the
  item, that folder alone is passed as trusted, for that session (`--settings`). In the user's own checkout the question stays.

### 5.4 A finished session closes itself

A terminal whose agent was finished stayed until somebody closed it, and its worktree with it. Now the daemon closes it
(`BacklogService.CloseFinishedAsync`, once a minute) when nothing needs it any more. It looks only at an agent that is finished by §5.2:
an open question, a running shell, a fleet run or a wake-up of its own keep it from being that, and `slot.text` says which.

What keeps a finished one open is on the item (`close.reason`), and every client shows `close.text` as it is:

| Reason | What it is |
|---|---|
| `unsolved` | it was said that its task is not solved |
| `word` | its agent has not said how it ended, and is being reminded; or a step of its was refused, and nobody has said since how it ended |
| `stay` | somebody asked for it, until a time |
| `needsInput` | its agent said that it needs the user to type at its prompt |
| `mail` | a message it has not read |
| `typing`, `window` | the user has begun a line in it, or a window holds it |
| `conversation` | its conversation is not known, so it could not be opened again |
| `request` | an open pull request of its branch, a draft too |
| `work` | commits of its branches that are not on main, or files nobody committed |
| `untold` | git or GitHub gave no answer; it is asked again |

- **Its work is more than its own branch.** What was committed in its folder since it began counts, by git's record of that folder (the reflog): every branch that has such a commit,
  also one it has left again, and a commit on no branch. So does every branch its agent was seen on, and every one named for the item, wherever it was made: `bl/<id>`, `bl/<id>-…`, `bl/<id>/…`.
- **And only its own.** A branch named for another item is that item's alone, also when this agent had a look at it. Nobody records who made a worktree elsewhere, so a branch there that is
  neither named for an item nor known to be an agent's has no owner that can be told: it is listed with the project's branches (§11) and holds no session. What is in the project's own folder
  is the user's; for an agent that worked there itself, what was committed there and it was not seen on counts for an hour after it finished.
- **An item that settles old branches** stays open until each that was left over at one of its starts, or is now, is on main or dropped; one that is only proposed is not.
- **When it can't tell, it stays open**, also where the repository has no main branch. Only a repository that is not on GitHub, or a host that is not signed in, counts as one without requests.
- **On record first.** The step `closing` is saved before the program is told to end, and everything is looked at once more just before. Whoever turns to
  the terminal in between keeps it open, and a word to stay open that comes after that step is refused. That the task was not solved can be said at any time: after that step it no longer keeps the terminal, but the task is not completed. A daemon that ends in between finds the item `closing` and counts its end as the close it was.
- **What stays.** The item is `finished` without an exit code, since the program was ended from outside, and its task is done, unless it ended without closing. It keeps its last message, its
  conversation, its agent and the folder it ran in. The conversation itself stays on disk. The worktree is cleaned up as after any end (§5.1).
- **To keep one open:** `backlog.stayOpen {id, minutes}` (`bctl backlog stay-open`, `backlog_stay_open`), at most 1440 minutes. It ends with its time or
  with the agent's next turn; 0 takes it back.
- **An agent that needs words typed at its own prompt** says so with the state it has for that: `bctl activity report --state needs-input` from its own terminal, or `blocked`
  (OSC 7501) from a program in it. The activity state shows that report until the next output or hook. The word itself is kept beside it (`PromptHold`), over the end of the turn and a live
  upgrade, until the user's own next prompt. A line the daemon typed, an answered card, or the hook of a permission dialog neither makes nor ends it. What the closing message says is never read for this.
- **Reopen:** `backlog.reopen {id}` ("Reopen" on the finished item, `bctl backlog reopen`, `backlog_reopen`) has a finished item go on in the conversation it had, in a new terminal and the same
  folder. A worktree that was removed is made again at the same path, on a branch from main as it is now. In a window it is the user's act, so it waits for no room and no pause; from anybody else it is refused while
  the backlog is paused or full. The item runs again and has a word to stay open for a day, or until the user's own next prompt: a turn for a waiting message does not end it. Until that prompt its agent counts as at rest,
  so it holds no place. Nobody can remove, clear or retry the item meanwhile (`starting`). The wire's `canReopen` says whether it can: the conversation is known, and the agent can go on with one by its id (Claude). It is refused while
  that conversation is open in another terminal, or another agent works in that folder. A reopen that fails leaves the item as it was.
- **Why and when:** the window and `bctl backlog` show `close.text` with the time of the close.
- **A worktree kept with "its branch could not be read"** is looked at again, up to five times while the daemon runs, each time a minute later than the last: a git that gave no answer says
  nothing of the worktree.
- **Silence is not done.** An agent says how its item ended with `bctl backlog done ID`, or `--given-up` (the closing word; its start note says so, with a tracker or without one).
  An exit code of 0, or a session the daemon closed, says nothing of the task. The one other proof is work of the item's own that is on main, and not while a question of its is open or a step of its was refused.
- **A refused step may still be to do** (`refusedStep` on the item). Merged work used to speak for an agent whose next step, pushing a release's tag, Claude's own permission check had refused: its
  session closed and its task was told as done. That check's refusal (the `PermissionDenied` hook, of the agent itself and not of a subagent) now takes the word of merged work away, whatever the agent
  ran afterwards. It is reminded like any other, and its session stays open also after the second reminder, until a closing word or the user's own next prompt. A line the daemon types settles nothing.
  A refusal by the user at a dialog, or by another hook, is not told of and does not count.
- **It is reminded** (`BacklogService.Reminders.cs`) once it has finished without a word: a line typed at its idle prompt, as BeagleTerm's notes are, never into what the user is writing.
  Not while something in the table above goes on (a window on it is no reason, an open pull request is), while the backlog is paused, or at its account's usage limit. agy never says whether it
  asked something, so it is reminded after five idle minutes. Twice at most: the second after its next turn, or five minutes. A turn it has by itself, for mail or for the reminder, does not begin
  the count anew; the user's own prompt and a closing word do. The count is on the item (`silence`), on record before the line is typed, so a daemon that takes over repeats nothing.
- **Then it ended without closing** (`unclosed` on the wire, words to show). The session closes like any other, unless a step of its was refused. The task keeps its lease, neither done nor offered to anybody, until its agent or the user
  says how it ended, its work gets to main, or it is reopened. Nothing forgets such an item by itself, and `bctl backlog list` shows it without `--all`.
- **A closing word outlives a turn the user did not begin.** A message that came after the word used to take it back for good, and the item held its files until somebody said it again. Now it holds
  them for that turn; when that is over and left nothing new in its folder, the word counts again. The user's own prompt takes it back.
- The models: [backlog-close](../../states/backlog-close.md), and `checked/backlog-close-race.kdl` for who turns up in the last moment.

### 5.5 Claude's trust in its worktree

Claude Code asks whether it may trust a repository it has not seen, and has no option to say so for one session. Its documentation
names the record: `projects["<path>"].hasTrustDialogAccepted` in `.claude.json`, of the account it starts on.

- Before Claude starts in a worktree the daemon made for the item, the daemon sets that one value for that one folder
  (`ClaudeWorktreeTrust`). The repository's main checkout is not trusted by it, and is asked about as before (tried with 2.1.358).
- Running sessions write the same file. The daemon takes Claude's own lock (`.claude.json.lock`), reads the file under it and
  replaces it whole. A file it does not understand, or whose lock stays held for 15 seconds, is left as it is: Claude asks.
- **A question can remain.** Where the repository's own Claude settings allow tools or add folders beforehand, Claude wants the
  main checkout trusted, whatever the worktree's record says. Only the user gives that. A project's `.mcp.json` servers are asked
  about too, as in any folder.
- Claude's permission questions are its own setting's, in a worktree as elsewhere.

**An account folder other than the default** (`ClaudeAccountSetup`, added 2026-12-30: ten agents stood at the first-run page of a new account
for hours). Under the same lock and in one write, the daemon also sets there what the user said yes to in `~/.claude.json`:

| Value | Taken over when |
|---|---|
| `hasCompletedOnboarding` | it is true there |
| the folder's `hasTrustDialogAccepted` | it is true there for the folder or one above it, or the daemon made the folder (the item's own worktree, or that of the branch it settles) |

- The folder is looked up by its real path, as Claude names it.
- The account may also be the daemon's own, when it was started with `CLAUDE_CONFIG_DIR`.
- The file is kept at mode 600, and made, under the lock, when the folder has none. No other file of the folder is opened, its credentials least of all.
- Where the user has not said yes, nothing starts: the item fails as `account-not-ready` and says what to do. A file that stays locked is
  a failed try like any other, and is tried again.
- A chat's thread is prepared the same way. The folder the user works with is not: there Claude asks as before.

### 5.6 An agent that never begins

A started agent counts as begun once it reports work itself (`BacklogBegin`). Its screen never says so: a page this build does not know
would pass for work.

| Agent | Has begun | Has not | Cannot be told |
|---|---|---|---|
| claude (hooks) | a tool call, a subagent, a permission question, the end of a turn; a submitted prompt it has worked on for a minute | no hook at all; only `SessionStart`; a prompt that ended in `StopFailure` | a prompt was submitted less than a minute ago; no hook, and it stands at its own prompt |
| agy (OSC 7501) | `working` or `done` | it asked what the terminal understands, or said `idle` or `blocked`: its trust question is a `blocked` | it never spoke of these records |

- After 3 minutes (`BacklogBegin.Limit`) without having begun, the item is marked **not begun** and one notice is posted for that start. Both name what
  the screen waits for: the first-run page, the trust question, the sign-in or the used-up limit; of any other page they quote the last lines, redacted.
- A used-up limit counts although the prompt was submitted, as long as the screen shows no work.
- The state stays `running` and the item keeps its slot, also past the time a question gets (§5.2): the next agent would most likely stand at the same page.
- The mark and the notice go when the agent begins. The notice also goes when it ends.
- When another page follows, the item and the notice say so; that is no new notice, and one the user dismissed stays away.
- Not judged: a claude whose terminal was not given BeagleTerm's plugin, and a reopened item.
- A claude whose hooks do not come although it has the plugin (switched off within Claude, a policy, an old version) is judged no more once its
  busy marker has been seen without them; a mark it had goes. **Known limit:** if that work was too short for a tick to see and it then asks something, it is marked until it works again.

## 6. Pause

| State | Effect |
|---|---|
| Global pause | Nothing new starts on this host. Queued items say `paused`. |
| Project pause | Nothing new starts in that project. Other projects continue. Its items say `project-paused`. |
| Resume | Clears the switch and runs a tick at once. |

- Pause never stops, signals or detaches a running agent. Running agents finish.
- An item that is still getting ready (waiting for room, its tracker or its worktree) goes back to the queue, gives back
  what it took, and this is no counted try (`tests/Statewalk/models/checked/backlog-pause.kdl`).
- A session server that is stopping starts nothing either, and puts an item that is still getting ready back the same way;
  it still records what ends (`tests/Statewalk/models/checked/backlog-ending.kdl`).
- Both switches persist in `backlog.db`.
- Any client may pause and resume, including an agent: pausing starts nothing, and "hold the queue
  while I fix the build" is a reasonable thing for an agent to say. See open decision 5.

## 7. Questions first

A started item is an ordinary agent terminal, so everything it asks reaches the user through the existing
question UI:

- Claude's permission prompts and notices.
- Program Question rounds (`docs/protocols`).
- `surface_ask` / `notice_post` cards.
- The Inbox, via `needs-input` activity and attention escalation.

The backlog adds no second channel.

- A running item's `activity` comes from the terminal's live classifier. The panel draws it with the
  same `StateRing` as everything else, so a backlog agent waiting on the user shows `needs-input` in the
  backlog, on its dock card and in the Inbox at once.
- The row then shows what is asked, from `why`, and its button reads "Open its terminal". The button
  shows the terminal wherever it is: a terminal no desktop shows goes on the desktop in front.
- The Inbox lists a waiting terminal that no desktop shows, so a backlog agent stopped at a start-up
  question ("trust this folder") is raised there as well. The backlog never answers one; it only spares an agent the question
  about the worktree made for it (§5.3, §5.5).

## 8. Source adapters: integrations (phase 2: the interface and worktrack built)

An adapter turns another system's ready work into backlog items, holds that work's lease while the item
runs, and settles it when the item ends. The core decides everything else: when an item starts, what
order, what a refusal means. The adapter only speaks its system's protocol.

### 8.1 The interface (built: `SessionServer/Backlog/BacklogSource.cs`, `BacklogSources.cs`)

Adapters run on **each host's own daemon**, beside that host's backlog (one backlog per host, decision
of 2026-12-08), and reach their system with that host's own client (worktrack: the `worktrack` program
installed on the host, under the user's own worktrack configuration). The earlier draft put them all on
the local daemon beside the secrets vault; no adapter built so far needs a secret of BeagleTerm's, so
that waits for the first one that does (Linear, Jira).

```csharp
interface IBacklogSource
{
    string Kind { get; }                                   // the item's source.kind; "worktrack"
    IReadOnlyList<SourceSetting> Settings { get; }         // what a source of this kind is configured with
    string? CheckSettings(IReadOnlyDictionary<string, string> settings);   // null when they will do

    Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct);   // ready work, no lease taken
    Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct);
    Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct);
    Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct);
    Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct);
    string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease);  // appended to the first prompt
}
// SourceClaim: Claimed(lease, item: the task as it is now) | Taken(why) | Unreachable(why, mayHoldUntil).  SourceRenewal: Renewed(lease) | Lost(why) | Unreachable(why).
// SourcePull: (items, complete) - complete when the pull saw everything ready, so an absent ref is no longer ready.
```

**A source** is one adapter kind bound to one project on the host: `{id, kind, project, settings, agent, model, effort, rules, skipPermissions}`,
kept in `backlog.db` (`sources` table). At most 50 per host; settings are at most 16 strings of 512.

**What its items start** is decided once, at import (`BacklogSourceConfig.StartFor`): the first of its `rules`
`{tag, agent, model?, effort?}` (at most 20) whose tag the task has (letter case counts), else the source's own agent,
model and effort. `backlog.updateSource` changes them for later imports; what waits already keeps its own. It exists because
removing a source and adding it again would drop its queued items with their plans.

**The core's rules** (`BacklogSources` and the `Claim` / `LeaseEnded` / `StartNote` / `Dismissed` seams on
`BacklogService`):

- **Pull** every 60 s (`backlog-source-poll-seconds` in `server.kdl`, 15-3600), and at once when a source is added.
  Each ready ref becomes an item once: `(kind, ref)` is its identity across every state, so a pull never
  re-adds an item that is queued, running or ended. A queued item whose ref a *complete* pull no longer
  returns (closed, or taken in the source) leaves the backlog. At most 50 imports per pull. Titles are
  cut to 120 characters, prompts to 16000, and only http(s) links are kept.
- **What waits follows its task** ([backlog-source-text](../../states/backlog-source-text.md)). A pull brings the title,
  prompt and priority of a waiting item up to what the source says now. The item records what the source said last
  (`sourceSaid`), and only a field that still equals that is replaced: what was changed in BeagleTerm stays, also when the task
  changes again. Another prompt is another task, as when the user edits it: the plan, its answers and "Start now" go, a
  Ready item is Entered again, and a move under way counts as edited. Another title or priority alone keeps the plan. The worktrack
  prompt holds the task's title and web address, so a change of those is a change of the prompt. An answer changes
  nothing on an item that changed since the source was asked; the next pull says it again. An item an older build
  imported has no record: a field that differs from the task may be the user's, so it stays, and the others follow from
  then on. What the item starts (agent, model, effort) stays as it was at import.
- **What left unfinished stays out** ([backlog-removed-import](../../states/backlog-removed-import.md)). An import
  that leaves the backlog while its task is not known to be completed (removed, cleared with "Clear finished", or
  over the limit on ended items) is ready again in its source as soon as its lease is given back. Its ref goes
  on the dismissed list of every source of that kind, in the same write, so that no pull starts a second agent
  on it. The list keeps the last 500 refs. To run such a task again, press Retry instead of removing the
  item. After a removal, add the work by hand. A source added later starts with the list of the others of its
  kind; it is forgotten when the last source of that kind is removed. An item removed while its
  kind has no source is not noted anywhere.
- **Claim just before the start, never earlier.** The admission loop books capacity first, then claims,
  then starts the terminal. A queued item holds nothing in its source. The claim is not attempted when
  the host has no session to start in (`no-session`), so a daemon with no window open does not churn
  leases.
  - `Claimed` brings the task as it was read under the lease, and the item follows it as after a pull: the agent never begins
    with older text than that. Where plans come first and the prompt is another one, nothing starts: the lease is
    given back, and the item goes from `starting` to `entered` for a new plan, no attempt counted.
  - `Taken` → the item leaves the backlog **without a word to the user**; the log and the source's
    `skipped` / `lastSkip` counters say so for whoever asks (`backlog source list`).
  - `Unreachable` → the item stays queued, its attempt not counted, `retry-later` for 30 s. A claim that was sent and not
    answered may have been granted: the item keeps it as a held lease, which is given back like any other.
  - The item has that lease on record **before** the claim is sent. A daemon stopped between the source's grant and its answer
    then leaves an item that gives the work back, not work that is taken by nothing. A refusal puts back what it had before.
    When the record cannot be saved the claim is not sent: the item stays queued as `not-saved`, its attempt not counted.
    What this cannot tell apart: a daemon stopped after the record and before the claim, and a person who marks that same
    task as being worked on, without a lease, before the next daemon looks. The task then goes back to ready, with a note.
  - A queued item that still has a held lease stays in the backlog whatever a pull says, and a claim is told of that lease.
- **Holder.** `beagleterm@<host>/<item id>`: one holder per item, so two BeagleTerms (or a drain and
  BeagleTerm) contend through the source's own lease, never through each other.
- **Renew** every 15 s tick, each lease at its own cadence (the source says how often; clamped
  60-600 s), side by side, so that a slow source holds up nobody else's. `Lost` marks the lease lost with why and leaves the agent running; a lost lease is not
  completed or released at the end. A held lease on an item that is no longer active (a restart cut off
  its start) is released by the same sweep, except where an agent may still be at work (`start-unsure`, §5).
- **End.** Exit 0 → `CompleteAsync`, unless its agent or the user said that it is not solved (READY.md); that, a non-zero exit, a failed start, removal, or a restart that
  interrupted it → `ReleaseAsync` with why. Both run off the admission lock and record the outcome on
  the item's lease (`completed: done`, `released: back to todo`). An exception leaves the lease to lapse
  in the source and says so.
- **Wire.** Items carry `source {kind, ref, url, sourceId}` and `lease {state, holder, expiresAt,
  renewedAt, note}`. The lease's *grant*, where a source has one (worktrack has none), goes only to the agent,
  through `StartNote`, never to a client. A client cannot set `sourceId`.
- **Removal.** A source is refused removal while one of its items is starting or running (`source-busy`);
  otherwise its queued items go with it and ended ones keep their badge and link. What they still hold is given back once.
- **An end waits for a renewal under way**, which may take a lapsed lease again.

**RPCs**: `backlog.sources` → `{sources, kinds, host}`, `backlog.addSource {project, kind, settings,
agent?, model?, effort?, rules?, skipPermissions?}`, `backlog.updateSource {id, …the same}` (what is left out stays; null or
empty is the CLI's own; another agent drops the model and effort of the one before), `backlog.removeSource {id}`; subscribers hear `backlog.sources {sources}` when a source or its
status changes. The GUI relays them as `backlog:listSources` / `backlog:addSource` /
`backlog:updateSource` / `backlog:removeSource` / `backlog:sources`.

**Surfaces.** A project's page shows its trackers under "Imported from" (list with last-pull status, add form built from
the kind's settings, remove) and badges an imported item with its kind and ref, linking back to it; the
row's meta line says the lease. `bctl backlog source add KIND [--project P] [--agent A] [--model M] [--effort E] [--rule TAG=AGENT[:MODEL[:EFFORT]]] NAME=VALUE…`
/ `set ID` / `list` / `remove ID`; MCP `backlog_source_add` / `backlog_source_update` / `backlog_source_list` / `backlog_source_remove`. Pause,
priority, reorder and removal apply to imported items as to any other.

### 8.2 worktrack (built: `WorktrackSource.cs`, `McpStdioClient.cs`)

The adapter speaks worktrack v2's own MCP server over stdio (`worktrack mcp`, resolved on the user's shell PATH;
`BEAGLE_WORKTRACK_MCP` names another program). The server's address comes from that host's worktrack configuration and
the login from its token file, of which BeagleTerm passes the path and never reads the content. Worktrack v1
(`worktrack-mcp`) is no longer spoken.

**Worktrack's lease model.**

- `task_claim {workspace, id}` takes the chosen task: it becomes `doing` and the MCP session holds its lease. Without
  `id` the server hands out *some* task, and a server from before `id` does that even when asked for one. The adapter
  compares the task it got: another one is put back to `todo` and released at once, the source says that worktrack must be
  updated, and nothing is claimed for half an hour.
- A claim the server refuses because someone else has the task, or it is closed, is `Taken`. One refused for a reason
  that passes (an open blocker, open children) keeps the task out of the pulls for ten minutes.
- The same refusal can meet a run whose lease went with its session. Nobody else has that task, so the run keeps it, and its
  end is written without a lease, at the version that was read.
- The workspace says the cadence: `leaseTtl` (2 minutes) and `heartbeatInterval` (30 seconds), from `workspace_list`.
- The lease belongs to the MCP session, and the adapter keeps **one long-lived session** per daemon. When a session ends in
  order, worktrack releases every lease it holds and leaves the tasks `doing`, free for anyone. When it is killed, worktrack
  is not told: the task is refused as `leased` until that lease runs out. The renewal pass claims the task again, unless its
  status shows that it was closed or put back meanwhile. Until the old lease has run out (its last known expiry plus 30
  seconds for the clocks), `leased` means "ask again", and only after that "someone else has it".
- A claim whose answer is lost may have been granted. The item keeps the lease it may have, and asks again: `task_heartbeat`
  shows whether this session holds it.
- A status change does not touch the lease: it is released by its own call, after the change.
- A task is moved to `done` only when it has a workflow whose steps have all ended. One without a workflow is closed with
  `task_close` and a reason.
- Writes carry the version that was read before the lease was proved. Another worker's claim makes a new version, so a write
  that comes after it is refused.

| Step | Call | Notes |
|---|---|---|
| Pull | `task_search` (status `todo`, the source's tags) | At most 1,000 tasks read, the 50 most urgent imported; one imported before is followed wherever it stands. `critical` → urgent, `high` → high, `low` → low, else normal. The prompt is the title, the body, and the task's id, workspace and web link (`<server>/ui/t/<id>`, or under the `web` setting). |
| Claim | `task_claim {workspace, id}`, then `task_get` | The second reads the text the agent starts with; when it fails, the item waits, and the lease is given back like any other. Then a comment naming the host and item. |
| Renew | `task_heartbeat` at min(heartbeatInterval, leaseTtl/3) | Lost → claimed again if the task is still `doing`; someone else has it → `Lost`. |
| Complete (solved, §5.4) | `task_close {reason}` without a workflow, else `task_update {status: done}`; then `task_release` | If the agent moved the task itself, its status is kept and only the lease goes. An unfinished workflow → a comment saying why, `blocked`, and the lease goes. |
| Release | `task_update {status: todo}`, then `task_release` + a comment | The comment says why (the exit code, removal, an interrupted start). |

A run's end that worktrack could not be told of, for whatever reason, is told again: after 30 seconds, then at doubling
intervals up to ten minutes, for a day. The item says so, keeps its lease record, and "Clear finished" leaves it until then.

The agent's first prompt ends with a note naming its task and saying that BeagleTerm keeps the lease, so it can comment
on the task or change its status through its own worktrack connection, and does not claim it a second time.

The lifecycle is modelled in `tests/Statewalk/models/checked/backlog-tracker-lease.kdl`.
A lease is given back once, although a run's exit, the renewal pass and the user's removal can each ask for it
([backlog-lease-end-race](../../states/backlog-lease-end-race.md)): a removal asks in the step that takes the item out, and
everybody else looks at the item again first, so an item that is gone, or was started again meanwhile, is left alone.

### 8.3 Linear (researched 2026-12-08: linear.app/developers, pages undated)

- **API.** GraphQL at `https://api.linear.app/graphql`.
  - A personal API key goes in `Authorization: <key>`. OAuth2 uses `Bearer`.
  - Pagination is Relay-style (`first`/`after`, `pageInfo.endCursor`).
  - A 200 response can carry `errors`, so check for them.
- **Pull.** Issues filtered by team and label (`agent`), or by **delegate**, in an unstarted state,
  ordered by `updatedAt`. Updates go through `issueUpdate(id, {stateId})`.
- **Agent mode.** Install an OAuth app with `actor=app` and scopes `app:assignable` / `app:mentionable`.
  - Delegating an issue to the app makes it the **delegate**; the human stays the assignee. This raises
    an `AgentSessionEvent created` webhook with a `promptContext`.
  - The receiver must answer within 5 seconds, and must emit an activity or set an external URL within
    10 seconds, or the session is marked unresponsive.
  - Progress is reported with `agentActivityCreate` (`thought` / `action` / `elicitation` / `response`
    / `error`) and `agentSessionUpdate` (`externalUrls`, plan).
  - These map cleanly onto the backlog: queued → `thought` "Queued on <host>". Started → `action` plus
    an external URL. `needs-input` → `elicitation`. Finished → `response`. Failed → `error`.
- **Webhooks.** Signed with `Linear-Signature` (HMAC-SHA256 of the raw body), with replay protection via
  `webhookTimestamp` (±1 minute). Retries come at 1 minute, 1 hour and 6 hours.
- **Rate limits.**

  | Credential | Requests per hour | Complexity points per hour |
  |---|---|---|
  | Personal API key | 2,500 | 3,000,000 |
  | OAuth app | 5,000 | 2,000,000 |

  A single query is capped at 10,000 points. Over a limit, the API answers 429 `RATELIMITED` with
  `Retry-After`.
- **Constraint.** Agent mode needs a reachable webhook endpoint and a 10-second acknowledgement. A
  desktop app has neither on its own. Phase 2 starts with **polling under a personal key** (delegate or
  label filter, comments for status), and adds agent sessions only with a relay (open decision 9).

### 8.4 Jira Cloud (researched 2026-12-08)

- **Search.** `POST /rest/api/3/search/jql`, paged with `nextPageToken`. The old `/rest/api/3/search`
  was removed in 2025. There is no total count, and JQL must be **bounded**, for example
  `project = X AND labels = agent AND statusCategory = "To Do" ORDER BY Rank`.
- **Claim and report.** Claim by transitioning to In Progress (`GET`/`POST /issue/{key}/transitions`)
  and assigning. Report with comments in ADF and a final transition.

  > The transition and comment shapes are from the long-standing v3 reference. They were not
  > re-verified for this design; re-check them before building.
- **Rate limits** (atlassian.com rate-limiting page, updated 2026-12-08).
  - Points-based quotas have applied to OAuth and Forge apps since 2026-03-02. API-token traffic is
    excluded from the points quota, but the burst limits still apply: GET 100/s, PUT 50/s, and 20
    writes per 2 seconds per issue.
  - Back off by reading `RateLimit-Reason`, then honour `Retry-After`.
- **Credentials.** Start with an API token held in the vault.
  - Scoped tokens have a reported `/search/jql` failure (JRACLOUD-96181), so test them before relying on
    them.
  - Webhooks registered through the REST API expire after 30 days unless refreshed, so polling stays the
    primary path.
- **Agents in Jira.** Atlassian announced them on 2026-02-25 (open beta, with GA reported in May 2026).
  They appear in the assignee list, and their extensibility is MCP. No Linear-style agent-session API
  was found, so Jira stays poll + transition + comment.

### 8.5 How comparable products queue agent work (as of 2026-12)

| Product | How work enters | Concurrency and queue controls | Status back |
|---|---|---|---|
| GitHub Copilot coding agent (docs.github.com) | Assign an issue to Copilot, the Agents tab, schedules, Slack and Teams | One branch and one PR per task. Each Actions session is capped at 59 minutes. No user-visible queue or pause. The April 2026 incident put session-start delays at about 54 minutes. | Session log and a PR |
| Cursor cloud agents (cursor.com docs) | Delegate in Linear, or @Cursor | Users report roughly 8-10 simultaneous agents, with no official number | Linear comments and PRs |
| OpenAI Codex in Linear | Assign, @mention, or a triage rule | No published concurrency | Linear activity and a summary |
| Devin (docs.devin.ai) | Assign a ticket (Linear or Jira playbooks), or @mention | Usage-metered (ACUs). No queue control. | Session link |
| Claude Code GitHub Actions | @claude in an issue or PR | GitHub concurrency groups | Comments and commits |
| Linear delegation | Delegate to any agent app | Left to the agent | AgentSession activities |

None of them gives the user a visible, reorderable queue gated on their own machines' capacity, with
pause. That gap is what this feature fills. Their common entry point, assign or delegate an issue, is
exactly the source-adapter pull, so adapters should accept "delegated to BeagleTerm" as a filter.

## 9. Surfaces (phase 1)

**Daemon RPCs.**

| Method | Params |
|---|---|
| `backlog.add` | `{project?, cwd?, agent?, model?, effort?, prompt, title?, priority?, estimate?, desktop?, source?, held?, answers?, unassignedHost?, projectName?}`: `unassignedHost` with a project this host does not have takes its key and `projectName`; `held` keeps it from starting until it is let go; `answers` are the user's to a plan's questions on another host, from the window only; `moved` with `heldByUser` says that it comes from another host, and whose hold it is; `move` names that move, and for 75 seconds nobody else removes the item |
| `backlog.list` | `{project?, subscribe?, window?}` |
| `backlog.remove` | `{id, ifHeld?, move?}`: `ifHeld` only one that is still held back, `move` only while it is held for that move and for 60 seconds after the hold (`late`), or the copy that move brought |
| `backlog.reorder` | `{id, beforeId? \| position?, priority?}`, or `{id, priority, rank, from}` from an `undo`; `order?` |
| `backlog.graph` | `{project?}` → every item with its state, kind and place, what it waits for, and the chain that holds up the most |
| `backlog.plan` | `{project?, move?: {id, beforeId? \| position?, priority?}}` (§9.1) |
| `backlog.update` | `{id, priority?, title?, prompt?, agent?, model?, effort?}`: null leaves the agent, the model or the effort open; another agent drops the model and the effort |
| `backlog.unassigned` | `{}`: the items without a host, the first to give away first, at most 10 of one project and agent: `{items: [{id, project, agent}]}` |
| `backlog.takeHere` | `{id}`: this host takes one of them; refused as `moving` while it goes to another |
| `backlog.pause` / `backlog.resume` | `{project?}` |
| `backlog.limit` | `{most}`: the most agents at once, 1 to 64, written to `backlog.kdl`; replies `{maxRunning}`. Same callers as `backlog.pause` |
| `backlog.retry` | `{id}` |
| `backlog.reopen` | `{id}`: §5.4; refused as `not-reopened`, with the reason in words |
| `backlog.clear` | `{project?}`: forgets ended items ("Clear finished"); replies `{removed}` |

- An item whose agent has not begun (§5.6) carries `notBegun {since, text}`; every client shows "not begun" with that text instead of "running".
- Subscribers hear `backlog.changed {item}`, `backlog.removed {id}` and
  `backlog.state {paused, maxRunning, settingsProblem, running, finishedWaiting, capacity}`. `running` counts the slots held (§5.2),
  `finishedWaiting` the agents that finished and wait for the user.
- Refusals carry `data.reason`: `bad-request`, `not-found`, `unknown-project`, `ambiguous-project`
  (with `candidates`), `bad-agent`, `bad-model`, `bad-rules`, `window-only`, `bad-cwd`, `too-many`, `starting`, `not-queued`, `not-ended` or `not-saved`.
- None of the methods starts work on the request path: admission starts work on its own loop.

**GUI relay.** `BacklogMessageHandler` bounds each `backlog:*` message and relays it to the routed host.
`SmHandler` forwards `backlog:changed`, `backlog:removed` and `backlog:state` host-wide, with
`sessionManagerId` injected.

**`bctl backlog`** has the verbs `add`, `assign`, `list`, `remove`, `move`, `pause`, `resume`, `limit`, `retry`, `reopen` and `clear`.
The MCP tools are `backlog_add`, `backlog_assign`, `backlog_list`, `backlog_remove`, `backlog_reorder`, `backlog_plan`, `backlog_pause`,
`backlog_resume`, `backlog_limit`, `backlog_retry`, `backlog_reopen` and `backlog_clear`. The agent-plugin skill `beagleterm-backlog` covers them. With no
`--project`, the caller's cwd decides the project.

**The window.** The rail has a **Backlog** lens. It shows:

- a global pause toggle, and "running N of M" (with "K waiting for you" for finished agents) and the capacity
  sentence;
- one section per project, each with its own pause toggle and an Add form (prompt, agent, model, effort,
  priority, title);
- the Add form opens with the host, project, agent and priority the user last chose. The daemon remembers them
  (`BacklogChoices`, `backlog-choices.json` beside `backlog.db`; `choices` in `backlog.list` and `backlog.state`), from
  adds made in a window only. Which host was last added to is kept by this computer's daemon (`backlog.choseHost`); a
  host that is away stays chosen and says so;
- rows with a `StateRing`, the title, a priority badge, why it waits or why it failed, and actions to
  move up or down, remove and retry, and "Clear finished" for the host;
- for a running item, a link that focuses its terminal.

### 9.1 The plan: when items start and end, and what a move changes

`backlog.plan {project?, move?}` plays the queue through 400 times and answers when each item is likely to start and
end, as a range: half of the time by one moment, 8 in 10 by another. It changes nothing.

- **Order.** The rule of §3 itself (`BacklogOrder.Sequence`), over the places held now and `maxRunning`.
- **Length.** Never a made-up number. When a started item gives its place up (§5.2) or its terminal ends normally, the
  time it held the place is kept in `backlog.db` (`runs`, the last 500), with how much of it the agent waited for the
  user. A simulated item takes the length of one of those runs, drawn at random: those of its own agent in
  its project when there are 3 or more, else that agent's in every project on this host; never another agent's. A
  running item is compared only with runs longer than it has taken so far, and with fewer than 3 of those it has no end
  time. Failed and interrupted runs are not kept. The time ends when the place could be given up (the agent done plus the
  grace of §5.2), so a session server upgrade in between adds nothing.
- **A missing time says why**: `paused`, `no-basis` (fewer than 3 runs), `longer-than-measured` (fewer than 3 longer runs), `no-place` (what is
  ahead has no measured end).
- **A move** (`{id, beforeId | position, priority?}`) answers with the queue after it: an item it affects has `effect`
  (`earlier` or `later`) and `was`. An item draws the same runs before and after, so the two differ only by the move.
  With a `project`, `affectedElsewhere` counts the affected items of others.
- **`assumptions`** says in words what the ranges rest on, among them a machine that is full now.

`backlog.reorder` moves queued items only and answers with `undo` (`{id, priority, rank, from}`), the move that puts the item
back. It is the place itself and not a neighbour, which may have moved, changed its priority or started by then. `from`
is where the move put the item: once somebody else has moved it, the undo is refused with `changed` and their move stands.

A plan answers with `order`, a short text that names the queued items' places. A move that passes it on is refused with
`changed` when they are no longer the ones the preview was made from.

### 9.2 Work without a host

The Add work form opens with no host and no agent, with the project and the priority last chosen. Such an item is kept by the session
server of the user's own computer, since hosts never speak to each other. The window's backend (`BacklogHostAssigner`) looks every 15
seconds: it asks each connected host with `backlog.fit`, and gives the item to the best one that has the project, an agent and a free
place that its own waiting work will not take (`isFree`). This computer takes it in place (`backlog.takeHere`); another host gets it by
the same move as "Run on another host" (state model `backlog-rehost`). A host gets one a round, and one that refused an item is not
asked for it again for five minutes. The user can choose the host and the agent in the item's detail at any time before it starts. An
older session server answers no `isFree` and is given nothing by itself; one here that does not say `takesUnassigned` gets the form as it
was, with a host and an agent. Nothing is given away while no window is open.

## 10. Decisions (resolved 2026-12-08)

1. **When a running item stops counting against the running cap:** when its terminal exits, or when its agent uses
   nothing of this host (§5.2): it has finished (added 2026-12-22: finished agents held every slot for a day), or it has
   waited for the user or for work elsewhere for a while (added 2026-12-24). A capacity
   provider's booking still ends with the terminal.
2. **Default running cap with no capacity provider:** 2 per host (`max-running` in `backlog.kdl`). With one, its room and the AI accounts decide
   (changed 2026-12-28: a fixed number held back work the machine had room for).
3. **Scope:** one backlog per host. A cross-host "next free host" dispatcher can come later, on the same
   seam.
4. **Who may pause, remove and reorder:** any client, agents included.
5. **Fairness:** priority, then round robin by last start. Per-project caps and weights can come later.
6. **Worktrees:** not for the first item; only for an item that starts while another item of the
   project is still working in the checkout (§5.1). A finished item's worktree is removed unless it
   holds work that is not on main, in which case it is kept and the item says why (§11).
7. **Ended items:** the last 200 are kept (and any whose agent may still be at work, §5), with Retry, plus "Clear finished" (`backlog.clear`,
   `bctl backlog clear`, `backlog_clear`, the lens button).
8. **First adapter:** worktrack (§8.2), claiming the task's lease just before the item starts (phase 2).
9. **Linear:** polling with a personal key first; agent sessions (a webhook answered within 10 seconds)
   only through the web host or a relay.

## 11. No work is left on an unmerged branch

Decided by the user on 2026-12-27: every branch of a project ends as merged, or as dropped on record. How it lives:
[branch-lifecycle](../../states/branch-lifecycle.md), a model that is driven against the service and a real repository.

- **One owner** (`Branches/BranchLedger.cs`, over `BranchReader`): which work of a project's repositories is not finished. It
  reads every local branch, every worktree, and the remote branches this machine pushed. A squash and a commit of the same
  title count as merged (`BacklogMain.HasLandedAsync`). Where GitHub answers, a branch has its pull request too; without it, a
  branch is on main or not. What could not be read is said (`untold`), never taken for merged.
- **A merged pull request finishes its branch**, whatever branch it was merged into: all up to the commit that was merged is done, by a merge,
  a squash or a rebase alike (`Branches/MergedBranches.cs`). A commit or an uncommitted file after it is work again. Each merge heard of is kept in `branches/merged.json`,
  since GitHub's list holds the last 50 only; it goes 90 days after its branch did, and at once when the branch has an open request again. A merge counts for the
  branch of that name only. An open request, a closed one, one that could not be read, a merge heard while not all open requests are listed, and a merged commit that can't be fetched finish nothing.
- **What work is counted against** (`BranchFacts.Target`): the branch its pull request goes into, else its item's base branch, else main. Messages, notices, `bctl branches` and the
  project's page name that branch. Work that is on the item's base branch or on main is finished all the same.
- **A base branch is no leftover** (`BranchLedger.BasesOf`), and can't be dropped, while the project or an item the backlog still knows names it. An item's
  branch is merged once it is on that item's base branch; one that is no item's, once it is on main or any of them. One that is gone from the remote holds nothing.
- **Pictures are no work**: a branch that shares no commit with main, has nothing uncommitted, and whose commits touch only pictures and
  videos (those a pull request shows) can never be merged. It is not listed and holds nothing up, whatever its name. One with any other file is a branch like any other.
- **Left over**: work that is not finished, that no agent is at, and that nobody has touched for `leftover-after` hours
  (`backlog.kdl`, default 24): since its last change, and since the last agent left it. One that only came to settle it doesn't count. An open pull request counts as touched when it was last updated, so one that is green and that
  nobody merges is left over as well.
- **It holds new work**: no new item of the project starts, and each says for which branches it waits
  (`waitingFor: leftovers`). Until this server has looked at a project once, its items wait too.
- **Who settles it.** An agent whose terminal is still open is asked, once for each commit it got to. Else an item is queued at
  the front, in the branch's own worktree, that merges or drops it. It needs no plan and waits for no leftover, its own or
  another's. There is one for each commit the branch is at: if it ends with nothing done, the user is told and no second one is sent.
- **What is merged goes by itself** once its item or thread is over: worktree, branch, and the copy on the remote, on record and with a way back. That covers every branch the
  item's agent made, and what an agent asked for elsewhere; a branch of the user's stays. What keeps one, and the switch: [merged-cleanup](../../features/merged-cleanup.md).
- **Only for branches BeagleTerm made** (`bl/…`, `thread/…`) does an item come by itself. A branch made by hand is listed and
  holds new work, and waits for "Merge it" or "Drop it". A first look at an old repository would otherwise start an agent for each.
- **One item for all of them** (`settlesBranches`): "Settle them all" in the project's page (`backlog.settleBranches`),
  `bctl backlog add --settles-branches`, or `backlog_add` with `settles_branches`. No leftover holds it, it needs no plan, and it works in a new worktree of
  its own. A project has one at a time. It takes the place of the waiting items for one branch each, and while it waits or its agent is there none is queued by
  itself. Its agent is asked to go on when it rests with branches left over. If nothing is left over any more before it starts, it goes. A branch still ends in one of
  the two ways only: there is no third "keep it".
- **The first look at a project** queues such an item by itself when something is left over, whoever made the branches; the other items wait until they are settled. It happens
  once for a project (`branches/told.json`), so also once after the update that brought this.
- **Dropping** (`Branches/BranchDrops.cs`) takes a reason and the commit the caller saw. Files nobody committed are committed first.
  Then a bundle of the commits is written and verified, then the record, and only then does the branch go. While somebody has its folder open or
  its remote does not answer, that waits for a later look, which checks the bundle again first. A dropped branch that somebody brings back is
  a branch like any other. Files git ignores are not in the copy, and a folder with another repository in it can't be dropped. The bundle is kept for 90 days in the server's data folder; to read one
  back: `git fetch <bundle> <branch>`.
- **Refused meanwhile**: `backlog.remove`, `backlog.clear` (which keeps such items and clears the rest) and closing a chat's thread.
  The refusal names the branch and both ways on. Force is no way around it.
- **Followed**: the projects the backlog has items or sources for, and those the user pinned; looked at every five minutes, when an
  item ends, and when somebody asks.
- **What a look costs**: the references are read once for all worktrees of a repository, together with the backlog's watch (`Branches/RefsReading.cs`), and again when one moved. The
  files of a worktree are read by one reader for both (`Branches/WorktreeFiles.cs`): what one of them read, the other goes by. This list reads them again when its commit or index moved, when an agent was at work in it, and when somebody asks for the list; else the last answer
  stands, with its time (`BranchFacts.FilesAt`). So a file that a person changed by hand shows when somebody asks. Tidying, dropping, closing a session and removing a worktree always read them
  then, and so does a look for what would end an item or count as left over. Each look writes a line in the server's log: folders, git processes, milliseconds.
- **Surfaces**: "Not on main" ("Not merged" where one belongs elsewhere) in a project's page, a line in All projects, one notice when a branch becomes left over (never again for the same
  commit), `bctl branches`, and the MCP tools `branch_list`, `branch_merge` and `branch_drop`. A paired device can look, and not merge or drop.

## 12. How main gets here

What a plan was written for, what has landed and what a worktree starts from are read from this host's copy of the remote's branches. `BacklogFetch` keeps
that up to date in the background, at most once a minute for each branch. How it lives: [backlog-fetch](../../states/backlog-fetch.md), a model that is driven
against it.

- **One fetch for a repository.** A second caller joins it, or waits for its turn with another branch.
- **An answer after 25 seconds, and the fetch goes on.** Ended by that clock, the fetch of a folder far behind would begin from nothing each time and never
  be done. Until it is, its branch counts as "still being fetched".
- **What ends it**: git has written nothing for 5 minutes, or 2 hours have passed. It is asked to stop first (SIGTERM, its children too), and killed after 3 seconds.
  On Windows it is killed at once: a console's break event does not reach a git with a console of its own, and one it does reach dies without cleaning up.
- **Nothing of a failed try stays.** Git leaves `objects/pack/tmp_pack_*` behind however it ends: asked, killed, or cut off by the remote. `GitTempPacks` notes what is there
  before a try, and removes the packs that came since and nobody has open. Not while another git packs there: that closes its files before it names them. Files older than a day that nobody has open are removed once a day, before a fetch.
- **After a failure** the next try waits 1, 2, 4 … minutes, at most an hour. It does not wait when the user starts, retries or plans an item there, when somebody
  else fetched, or when a merge was heard of.
- **Shown**: a branch that failed twice in a row, on the project's page (`fetchTroubles` of `backlog.list` and `backlog.state`).

The Git panel's fetch and pull are asked to stop and cleaned up after in the same way (`GitServiceBase`), and they and its push end
after the same 5 minutes or 2 hours.
