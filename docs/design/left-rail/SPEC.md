# BeagleTerm left rail — design spec v11

Status: design only. No source file is changed by this document.
Companions: `mockup.html` (self-contained; `?view=lenses|app|widths|states|legend|motion&theme=dark|light`, `&dormant=1`),
renders `mockup-<view>-<theme>.png`, and `CHANGES-v11.md` (every round-10 MUST-FIX and amendment mapped to a change, with evidence, plus what was rejected and what was not verified). `CHANGES-v7.md` to `-v2` are the earlier rounds.

Paths are relative to `src/BeagleTerm.Frontend/src/` unless they start with `src/` or `tests/`.
Line numbers were read on branch `feat/remote-browser-open` at `ff0ad3c` and will drift.

---

## 1. What changed since v10

**One user, no old data** (unchanged). No path exists only for records an older build wrote; a stored record that lacks what this spec requires is ignored or dropped at load. A failed reattach of a **live** session still never deletes state.

**The rule this round adds: the count does no I/O, and it never guesses.** v10 held the turn-state lock across a blocking write, which can deadlock a chat, and it let an earlier prompt's result report a later prompt finished. v11 keeps every v10 contract that held (one `apply`, `stateVersion`, reconcile against both ordinals, the visible refusal) and changes these.

| Area | v10 | v11 |
|---|---|---|
| The turn-state lock | held across the `/claude` stdin write; taken by the stdout reader and by every snapshot | **fields only, never I/O.** A pending-start flag covers the write; a result that arrives during it is kept and applied after (3.7) |
| A prompt sent while a turn is open | joined the open turn; the earlier result ended it, so the later work could read "finished" early | still always delivered. The earlier result ends the earlier turn and **begins the later one marked `uncertain`**: "can't verify" with Open, and "may have finished" if a result ends it. Kept in daemon state across attach, list and reload (3.2, 3.7) |
| An over-long `/claude` line | its own `unknown` state and a reset rule | the same `uncertain` flag; the reset rule is deleted (3.7) |
| A write that fails part-way | not specified | never retried; the turn is `uncertain` (3.7) |
| `process.turn` ordering | "queued under the lock", send path not designed | a per-process outbound chain, enqueued under the lock, written outside it (3.7) |
| ACP idle | raised after `End`, outside any hold | `End` and the queuing of the idle are one hold, so a `turnBegan` cannot overtake it (3.7) |
| Per-desktop derivations | read desktops, tasks, panels, interruptions and hosts through stores that replace whole collections | read **structural cells** written by one splitter per store; every input in 2.3 audited (2.5) |
| A Copilot turn that errored and never went idle | plain Working | "error reported · still open" in the failed colour, then stalled after 20s (3.2) |
| A running turn known only from a snapshot | looked like any Working row | says in its tooltip and accessible name that it will not be listed when it ends (3.2) |
| Appearance | only the hung backslash muted; Open row without its desktop; two-line Abandoned header | every continuation backslash muted; 1px more room at 180; "can't verify · web"; Abandoned is one line with its sentence in the tooltip; the refused-message line is drawn (mockup) |

## 2. Model

### 2.1 Three lenses, one set of objects

| Lens | Question | Grouping | Default |
|---|---|---|---|
| **Inbox** | What is waiting on me, and what ended while I was not looking? | by what I owe it | no |
| **Sessions** | Where is my work? | desktop → its terminals, agents, tasks | yes |
| **Projects** | What is happening in this repository? | repository → checkout → the same rows | no |

Switching lens changes grouping only. The right rail (`DockSidebar`) stays "this desktop"; the left rail is "everywhere that is open here". That last qualifier is deliberate and is shown in the UI (4.3).

### 2.2 Vocabulary (one word per thing, in every lens, menu, tooltip and announcement)

| Word | Meaning |
|---|---|
| Desktop | a tab's worth of work |
| Terminal | a shell or PTY: a desktop process, a PTY tile, an inline PTY block |
| Agent | a `/claude`, `/acp` or `/copilot` chat |
| Task | a `taskStore` task: branch + worktree, optionally a worker |
| Needs you | blocked on the user: approval, question, input, credential, decision |
| To review | ended, failed, was lost, or could not be verified while you were not looking |
| Working / Stalled | busy; stalled = busy and silent for `STALL_AFTER_MS` (20s) |
| Lost | the daemon that owned it restarted (`daemon-restarted`) |
| Can't verify | `unverified`: it may still be running; the act is Retry, or Open for an agent whose daemon has no turn state |
| Not open here | a desktop that exists but is not a tab in this window |
| Settle | "I'm done with this Inbox row". Never destructive; the work stays where it is |
| Close / Shut down | Close detaches a desktop (work keeps running). Shut down ends its work |
| Reconnect / Reconnect now | Reconnect when down; Reconnect now while the loop is already retrying |

"running" is never used for something not verified live.

### 2.3 Node model (`lib/utils/rail-nodes.ts`, pure)

```ts
type NodeKey = string;                       // `${kind}:${id}`
interface RailNodeBase {
  key: NodeKey;
  desktopId: string;
  hostKey: string | null;                    // connection key; 'local'; null = unknown
  title: string;
  detail?: string;                           // "Claude", command line
  status: LeafStatus;                        // 2.4; no clock in it
  blockedSince?: number;                     // stamped by the reporter
  startedAt?: number;
  project: ProjectRef;                       // section 6
  activate: ActivateRef;                     // data only
}
type RailNode =
  | (RailNodeBase & { kind: 'process';  processId: string; tile: boolean })
  | (RailNodeBase & { kind: 'terminal'; executionId: string; ownerProcessId: string; pty: boolean })   // inline PTY or a running command turn
  | (RailNodeBase & { kind: 'agent';    threadKey: string; slotId: string; provider: 'claude'|'acp'|'copilot'; ownerProcessId: string | null })
  | (RailNodeBase & { kind: 'task';     taskId: string; worker: 'none'|'live'|'ended'|'unknown'; changed?: number })
  | (RailNodeBase & { kind: 'panel';    panelId: string; repoPath: string });                           // widget panel: a project binding, Projects lens only
```

**How long an ended turn stays in the tree.** A `terminal` node exists only while its turn is live. When a command turn or inline PTY ends, its row leaves the tree; if it **failed** (lost, failed to start, or an outcome the session daemon says alerts — a missing program, a kill, a lost link; see `RunOutcome`), the owning shell's row shows a meta line "last command failed to run · exit 127" until the next command starts on that process. A command that ran and exited non-zero — failing tests, a lint finding — delivered its verdict: that is a finding shown on its block, never a failure of the terminal, and leaves no row. That is one cell per process (`turnIndex.lastOutcome(processId)`), overwritten by the next `started`, so it is bounded and it is what keeps a failure you watched visible where it happened (3.1). A success leaves nothing.

There is no `casualty` node any more. An interruption **overrides the status of the node it is about** (matched by session id / `ownerProcessId`); only when no node matches does the Inbox show it as a standalone return record. One fact, one row.

Inputs, each with one owner:

| Input | Source | How it reaches the rail |
|---|---|---|
| processes | `desktopStore` desktops → `processes` | the `structure` cell (2.5) |
| live command turns and inline PTYs | **`lib/stores/turn-index.svelte.ts`** (new, 2.5) | per-desktop `SvelteMap`; holds live turns only |
| chats | `overlayManager.overlayStates` | registered through `rail-sources.ts` with a disposer; membership made reactive (a `SvelteMap`, or a version counter bumped on slot add/remove) |
| tasks | `taskStore` | the `tasks` cell (2.5) |
| widget panels | `widgetPanelStore` | the `panels` cell (2.5); Projects lens only |
| interruptions | `interruptions` | the `interruptions` cell (2.5); status override |
| activity | `processActivity`, `AiChatSession` | per-id cells, two granularities (2.5) |
| hosts | `connectionStore` by connection key | the `host` cell (2.5). The node's `disconnected` comes from **`connectionStore`**, not `sessionManagerStore` |

Rules:
- A chat with `ownerProcessId: null` is a child of the desktop.
- A task with a live worker shows the worker's state on the task row; the worker's terminal is not listed twice. A restored task whose `workerKey` resolves to no turn and no thread row is `worker: 'unknown'` ("worker unknown"), never "ended".
- A detached desktop's chats and tasks are not in memory. Its row shows the state recorded when it was closed (4.3); the Inbox cannot contain its threads until B6b.

### 2.4 State and predicates

```ts
type LeafStatus = 'disconnected' | 'needs' | 'working' | 'quiet' | 'done' | 'failed' | 'exited' | 'lost' | 'unverified';

type InboxItem =
  | { kind: 'thread';  key: string; node: RailNode }                                   // agent, task, terminal
  | { kind: 'request'; key: string; request: 'credential' | 'replace' | 'held'; requestId: string; hostKey: string | null; deadline?: number }
  | { kind: 'host';    key: string; hostKey: string }                                  // connection incident
  | { kind: 'return';  key: string; record: ReturnRecord }                             // 3.7
  | { kind: 'notice';  key: string; notice: 'daemon-stopped' | 'older-server'; hostKey: string | null };

// The predicate is defined over primitive facts, so callers that have no RailNode can use it.
export interface BlockFacts { chatBlockedOnUser?: boolean; activity?: DaemonActivity; interruption?: InterruptionReason }
export function isBlockedBy(f: BlockFacts): boolean;          // chatBlockedOnUser || activity === 'needs-input' || interruption === 'held-elsewhere'
export function isBlockedNode(n: RailNode): boolean;          // builds BlockFacts from the node and calls isBlockedBy
export function isBlocked(item: InboxItem): boolean;          // thread → isBlockedNode(item.node); request → true; host → needs a credential; else false
export function isEligible(item: InboxItem, marks: Marks): boolean;   // isBlocked && not snoozed. Pulse, Inbox count, Ctrl+Alt+J, attention
```

- `isBlockedBy` reads primary state only. `gotoStateOf(process, activity, interruption)` (`goto-entries.ts:84`) and `DockCard` have those three values and no node, so they call `isBlockedBy` directly; `isBlockedNode` is the rail's wrapper. All three land in the same phase (1c-ii), so they cannot disagree.
- **The desktop's `.state-indicator` keeps reading `desktopStore.isDesktopExecuting`, permanently.** The turn index does not become a second definition of "this desktop is executing".
- **`unverified` is not blocked and is not lost.** `interruptions.svelte.ts:20–36` says the session is very likely still running and the user retries. Status `unverified`, orb "?", copy "can't verify — may still be running", act **Retry** (re-runs the reattach). It appears in To review. `gotoStateOf` and `DockCard` stop reporting it as needs-input.
- **`daemon-stopped`** is a daemon-wide statement with no session ids: one `notice` item per host ("The session server on devbox was stopped"), not a row per session.
- Leaf priority is `resolveActivityState`'s: disconnected > blocked > busy. A prompt on a disconnected child is not actionable; it is counted under the host card ("1 question waiting on prod-db").
- `stalled` is not a status; the leaf row computes it from its last output time and the shared clock.
- `nextNeedingInput` is **rewritten**: today it keys on `processId`. It becomes "next eligible `InboxItem` after the cursor in Inbox order", with the cursor a thread key held in `inboxStore` (so it survives the rail being collapsed or on another lens).

Reporter fields (stamped on the transition, cleared on the way back): `AiChatSession.blockedSince`; `processActivity`'s per-id cell carries `since` (2.5).

Parent aggregate (desktop tile badge, project tile badge, collapsed rail, pips), one function: `eligible needs-you` > `failed / lost` > `disconnected` > `unseen return` > `working` > none. A snoozed block still shows its own orb on its leaf, and the parent shows the next-ranked signal; the Snoozed header says "1 waiting on you".

### 2.5 Rune wiring: one writer for an ending, and what is allowed to re-derive

Deriving live terminals from `executions` is wrong: `appendOutputToExecution` replaces the `TabState` on every output chunk (`desktop.svelte.ts` ~481) and `findDaemonProcessOwner` (~507–520) is a private closure that scans `outputs`. So the rail reads a small index written at transitions. v3 said that index had three writers. Creation and binding do have one site each. **Ending does not: `endTime` is written in 14 places in five files.**

| File | Lines (at `ff0ad3c`) | What ends there |
|---|---|---|
| `stores/execution-actions.svelte.ts` | 494, 569, 806, 1118, 1187, 1230, 1260 | assignments: failed starts, routing failures, cancelled pending, ordinary completion |
| `stores/execution-actions.svelte.ts` | 517, 764 | object literals: executions **created already ended** |
| `stores/execution-stops.svelte.ts` | 214, 312 | stop / kill |
| `stores/desktop.svelte.ts` | 1049 | PTY exit |
| `stores/desktop-restore.ts` | 1592 | a turn that completed while the page was reloading |
| `utils/transcript-restore.ts` | 89 | history replay (`endTime` from the entry's timestamp) |

**Step one is a refactor with no behaviour change** (phase 1c-i), under the existing specs.

**Completion belongs to the turn; `endTime` belongs to the block.** `endTime` is a presentation field: it stops the block's spinner and timer, and it is set when a command is backgrounded although the command is still running. So it cannot also mean "the work finished". The lifecycle fact is **the turn leaving the index** (`turnIndex.finished`), and that is idempotent on the *turn*, not on `endTime`. An execution's id also changes after it is created, a pending row can be swapped for a different block, and a running terminal can move from a block to a tile. So **the index is keyed by the work key as soon as a turn has one**; a block id is only a pointer the turn carries, and it is optional.

| Operation | Where it happens today | Index call | May produce a return? |
|---|---|---|---|
| **pending** | `execute` queues a command: it builds `pending-<uuid>`, appends it and pushes it on `pendingCommandQueue` (`execution-actions.svelte.ts:329–342`) | `turnIndex.pending(turn)`, in that statement group. **`appendExecution` is not an index writer.** It is also how system rows, tombstones and every PTY block are appended (521, 549, 692, 770, 1074), and none of those is a new turn | no |
| **started** | the server confirms the start: `execution-actions.svelte.ts:1058–1060` sets `pendingExec.id = executionId` and resets `startTime` | `turnIndex.started(pendingId, executionId, startedAt)` — a **rename**, in the same statement group; the turn gets its work key here. When the server id collides with an existing block (1054–1056, the pending row is dropped) it is `turnIndex.dropped(pendingId)`. A `started` with no pending row (1066–1075) creates the turn | no |
| **replaced** | `sm:exec:routed` removes the pending row and spawns a PTY block in its place (`1111–1132`); the PTY block gets a fresh `pty-<uuid>` (`createPtyExecutionForProcess`, 666–667) | `turnIndex.replaced(pendingId, ptyExecutionId)`: the turn keeps its `startedAt` and command and points at the new block. A row that was stopped before it started (1115–1120) is **finished** with reason `stopped` instead | no |
| **bound** | `recordInlinePtySession` (`desktop.svelte.ts:843`) learns the daemon process id | `turnIndex.bound(executionId, daemonProcessId, launch)`: the turn moves under **`pty:<daemonProcessId>`**. It is create-or-update: a terminal that was never a pending command (a tile spawned by `/tile`) gets its turn here | no |
| **finished** | 12 of the 14 `endTime` sites | `turnIndex.finished(executionId, end)`; removes the turn, sets `lastOutcome`, notifies `onEnded`, and **returns the turn it removed** | **yes**, for `complete`, `pty-exit`, `failed-start`, `lost`; **no** for `stopped` (the user ended it) and `cancelled-pending` |
| **backgrounded** | `markBackgrounded` (487–499) writes `endTime` and `backgrounded = true`, then unbinds the route (`deleteExecutionProcess`) | `turnIndex.backgrounded(executionId)`: the row leaves the foreground list and **stays a live turn**. It is not an ending: the work is still running | no. Its real end is **`sm:complete`** (below) |
| **adopted** | docking an inline PTY (`inline-pty-dock.ts`): the running process moves from a block in a shell's transcript to a tile | `turnIndex.adopt(workKey, { processId: tileId })`: same work key, same `startedAt`, same marks. The turn's `processId` becomes the tile and its `executionId` is **cleared** | no |
| **retired** | the page forgets a block: clear, dismiss, process retired, desktop shut down. The retire hook removes a turn only if the turn **still points at the retired execution id**; after an adoption it points at none, so retiring the old block forgets presentation bookkeeping and nothing else | **not a new call site.** `turn-index` registers once with `runtime.onRetireExecution` and `runtime.onRetireProcess` (`process-runtime.ts:93–94`), the one mechanism that already retires per-execution bookkeeping (`retireExecution` 53–57, `retireProcess` 64–67) | no |

```ts
// stores/desktop-shared.ts — beside appendExecution (line 49)
export type EndReason = 'complete' | 'stopped' | 'cancelled-pending' | 'pty-exit' | 'failed-start' | 'lost';
export function endExecution(e: Execution, end: { exit?: number; endTime?: Date; reason: EndReason; hydrating?: boolean }): void;
export function endedExecution(fields: NewExecution, end: { exit?: number; endTime: Date; reason: EndReason }): Execution;  // for the two literals
export function backgroundExecution(e: Execution): void;   // the one endTime write that is not an ending
```

- All 14 sites call one of the three. Nothing else assigns `endTime`.
- **Ending is idempotent on the turn.** `endExecution` always calls `turnIndex.finished`; it writes `endTime` only if the block has none. `turnIndex.finished` for a turn it does not hold is a no-op. Two paths that both report one end (a stop and the exit it causes) therefore produce one transition, and a block that already has an `endTime` because it was backgrounded still finishes.

**Which message ends a command.** v6 put the fix in the wrong handler, and the source is unambiguous:

| Message | Sent when | Frontend handler |
|---|---|---|
| **`sm:complete`** | the daemon's `sm.complete`, forwarded by name (`SmHandler.cs:51`): **every command that ran** | `onSmComplete`, `execution-actions.svelte.ts:1239` |
| `sm:exec:complete` | only for `clear` / `cls` / `clear-host`, which the GUI answers itself with `exitCode = 0` (`SmHandler.cs:177–184`) | the handler at `execution-actions.svelte.ts:1173` |

`onSmComplete` does not return on a missing route. It **holds** the event (`earlyEvents.hold`, line 1249) for a `sm:exec:started` that will rename a pending row. After `markBackgrounded` has unbound the route (line 499) nothing ever replays it, the held event ages out, and the command is "working" for good. So:

```ts
on('sm:complete', function onSmComplete(payload) {
  const turn = turnIndex.finished(payload.executionId, { exit: payload.exitCode, reason: 'complete' });   // first statement
  if (stops.isDismissed(payload.executionId)) return;
  …
  const processId = ctx.getExecutionProcess(payload.executionId) ?? turn?.processId;    // a backgrounded turn has no route; the turn knows its process
  if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmComplete(payload));
  …   // endExecution(exec, { exit, reason: 'complete' }) writes the exit code; the turn is already gone, so this only touches the block
```

- **A completion that arrives before `sm:exec:started`** finds no turn under the server id (the turn is still under its pending id), so `finished` is a no-op and returns nothing; with no route either, the event is held. `sm:exec:started` renames the turn and releases the held event (`earlyEvents.release`, 1083), `onSmComplete` runs again, and this time `finished` ends the turn. One ending. This is a test row.
- **A backgrounded block gets its real outcome.** With the turn's `processId` in place of the missing route, the completion reaches the block: `endExecution` keeps the `endTime` that backgrounding wrote, sets `exitCode`, and clears `backgrounded`, so the header badge changes from "(backgrounded)" to `✓` or `✗ 1`. Today that block says "(backgrounded)" for ever (the template tests `backgrounded` before the exit code, `ExecutionBlock.svelte:235–244`). This is the one visible behaviour change in 1c-i, and it is a fix.
  - **Existing tests were checked for this.** Nine frontend test files contain the word `backgrounded`. The four that could be affected (`execution-actions.test.ts`, `desktop.test.ts`, `desktop-lifecycle.test.ts`, `inline-pty-lifecycle.test.ts`) were read at those lines: one hit is a comment about a backgrounded window (390), one asserts the **process** state right after `backgroundProcess` (`desktop.test.ts:635–648`), and two are comments (113, 918). None asserts an execution's `backgrounded` flag or its badge after the command completes, so 1c-i's "existing specs untouched" holds for them. The other five were not read.
- The `sm:exec:complete` handler keeps a `turnIndex.finished` call as its first statement too. It is harmless: a `cls` turn is finished there or was never tracked.
- `process:exited` (`desktop.svelte.ts` ~1202, one handler for every daemon process id) first calls `turnIndex.finishedByWorkKey('pty:' + processId, { exit, reason: 'pty-exit' })`. That finishes an inline block and an adopted tile by the same line. **A tile's exit does arrive there**: a tile's terminal is an ordinary PTY block on the tile's own process (`createDesktopPtyTerminal` → `createPtyExecutionForProcess`, `execution-actions.svelte.ts:716–729`), created with `attachSessionId` set to the daemon process id; `settleExitedInlinePty` finds it through `openBlocksHolding` (which matches `attachSessionId`, `desktop.svelte.ts:1234–1259`), ends the block and marks the tile exited (`retireExitedTile`, 1268).
- `sm:exec:error` holds an unrouted event and replays it (`earlyEvents.hold`, ~1203), so it reaches `endExecution` by the ordinary path.
- **Second hygiene rule:** only `desktop-shared.ts`, `onSmComplete`, the `sm:exec:complete` handler and the `process:exited` handler may call `turnIndex.finished*`.
- `deleteExecutionProcess` is `runtime.unbind` (`desktop.svelte.ts:634`), not a retirement, and it is called on the rename and replace paths. The index ignores it; only the retire hooks and the calls in the table move a turn.
- `appendExecution` never evicts a live execution (it keeps anything in `activeExecutionIds`, `pendingCommandQueue`, or pinned as a running inline PTY, `desktop-shared.ts:41–62`), so eviction cannot remove a live turn.
- **Restore bypasses `appendExecution`.** Restored executions are built by `rebuildExecutionsFromHistory` (`utils/transcript-restore.ts`) and prepended whole (`desktop-restore.ts:1600`, `state.executions = [...rebuilt, ...state.executions]`). Turns found still running are entered with `turnIndex.hydrate`, and nothing else on the restore path touches the index.
- **Hygiene test** (`execution-end-writer.test.ts`, vitest, in the gate): scans `lib/stores/**` and `lib/utils/**` with comments stripped, excluding tests and `desktop-shared.ts`, and fails on `.endTime =`, on an `endTime:` property in an object literal, and on the **shorthand** `{ …, endTime }` (type declarations are skipped by their `?:` / `: Date` form). It prints file and line.

**Docking, in the order that cannot lose the turn.** Today `dockTerminal` removes the block and calls `ctx.retireExecution(executionId)` (`inline-pty-dock.ts:91–96`) and only then adds the tile and calls `createDesktopPtyTerminal` (105–116), whose return value it ignores. With a retire hook on the index, that order would drop the turn before the tile exists. v7:

| Step | Call | If it fails |
|---|---|---|
| 1 | the existing guards (owner, live session, PTY output, session manager) | `{ ok: false }`; nothing has changed |
| 2 | `ctx.addProcess(desktopId, tile)`, then `createDesktopPtyTerminal(tileId, …, { attachSessionId: daemonProcessId })` | it returns `null` only when the tile has no tab state. Then `ctx.removeProcess(desktopId, tileId)` and `{ ok: false }`: **nothing is retired and the turn still points at the inline block** |
| 3 | `turnIndex.adopt('pty:' + daemonProcessId, { processId: tileId })` | cannot fail; a turn that is not there (an untracked terminal) is a no-op |
| 4 | take the live session, remove the block, `ctx.retireExecution(executionId)`, `deps.retireInlineRecord(daemonProcessId)` | the retire hook finds no turn pointing at the old id |
| 5 | `ctx.setForeground(desktopId, ownerId)`, `deps.dock(desktopId, tileId)` (unchanged, and still in this order: `dock` flushes) | |

- The tile's block is appended by `createPtyExecutionForProcess`, which is **not** an index writer, and it attaches instead of spawning, so `recordInlinePtySession` → `bound` is not what carries the turn across; `adopt` is. If `bound` does run for it later, it finds the turn under the same work key and changes nothing.
- **Rule: nothing may flush between `addProcess` and the retire.** Steps 2–5 are one synchronous run with no flush before `dock`: `addProcess` and `createPtyExecutionForProcess` only mutate state and send a layout command (`desktop.svelte.ts:414–423`, `execution-actions.svelte.ts:636–700`). The DOM therefore never shows the block and the tile both attached. For that moment two blocks name one daemon process, and a mounted tile block sends `process:attach` and takes the stream, so a flush in between would attach twice. The dock unit test asserts it by counting sends: **exactly one `process:attach` for the docked process**, and none before the retire.
- **What an ended worker is after a reload.** While the page lives, an exited tile is kept with its output (`retireExitedTile`). After a reload, restore **removes** a tile whose process is proven exited (`desktop-restore.ts:2074–2081`: "forget the row, or a dead tile comes back on every reload"). That rule stays. So nothing in this design promises a tile for ended work after a reload; see 3.8 for what its row opens.

**Durable work key.** A block's id is not durable: an inline PTY restored after a reload gets a new `pty-<uuid>`, while its attachment row keeps the daemon process id. Anything that must survive a reload is keyed by what survives:

| Work | Durable key | Why it survives |
|---|---|---|
| inline PTY, PTY tile | `pty:<daemonProcessId>` — the `process:*` id reported to `recordInlinePtySession`, which is also the attachment id | recorded in `desktop_attachments`; restore reattaches by it |
| console command | `cmd:<processId>:<executionId>` with the **server** execution id | the manager keeps the id through a reattach and `sm:get-history` returns it (`desktop-restore.ts:1586–1596` binds the still-running one by it) |
| before either is known | none | a turn with no durable key cannot hold a working mark; a pending row that ends before it starts is seen or not, and nothing is stored |

`Turn.workKey` is set by `started` (commands) or `bound` (PTYs). Terminal thread marks (3.7) and a task's worker reference (3.8) use it. `turnIndex.byWorkKey(key)` is how a restored block finds its turn.

**Turn index** — `lib/stores/turn-index.svelte.ts`. It holds **live turns only**; a finished obligation lives in its thread row's return (3.7), so there is no second history store.

```ts
interface Turn { workKey?: string; executionId?: string;      // the block showing it, if a block does. Cleared by adopt
                 processId: string; desktopId: string; command: string;
                 startedAt: number; pty: boolean; backgrounded?: boolean; launch?: SpawnedLaunch }
// Primary key: workKey once set, the pending id before that. A second map, executionId → key, serves the calls that name a block.
turnIndex.pending(turn)                                  // execute() only, where the pending row is queued
turnIndex.started(pendingId, executionId, startedAt)     // execution-actions.svelte.ts ~1058 only; creates the turn when there was no pending row
turnIndex.dropped(pendingId)                             // the collision branch there
turnIndex.replaced(pendingId, ptyExecutionId)            // sm:exec:routed only
turnIndex.bound(executionId, daemonProcessId, launch)    // recordInlinePtySession only; create-or-update under pty:<id>
turnIndex.backgrounded(executionId)                      // backgroundExecution only
turnIndex.adopt(workKey, { processId })                  // inline-pty-dock.ts only, after the tile exists and before retireExecution
turnIndex.finished(executionId, end): Turn | undefined   // endExecution, onSmComplete, the sm:exec:complete handler; idempotent
turnIndex.finishedByWorkKey(workKey, end): Turn | undefined   // process:exited only; idempotent
turnIndex.hydrate(turns)                                 // restore: turns found still running. Emits nothing
turnIndex.onEnded(cb): () => void                        // the transition-consumer seam. rail-marks subscribes in 2b-ii; nobody does in 1c
turnIndex.forDesktop(desktopId): Turn[]                  // per-desktop SvelteMap
turnIndex.byWorkKey(key): Turn | undefined
turnIndex.lastOutcome(processId): { exit: number; reason: EndReason } | undefined   // failed endings only (2.3)
// retirement: registered once with runtime.onRetireExecution / onRetireProcess; no call sites
```

- `endExecution` with `hydrating: true` (history replay, and the completed-while-reloading case) sets the fields and does **not** call `turnIndex.finished`. Restore never produces an end transition (3.7).
- `desktop.svelte.ts` changes by one call site (1049 becomes `endExecution`) plus `bound` and the first line of the `process:exited` handler. The work is in `execution-actions.svelte.ts` (9 end sites, `pending` in `execute`, the rename, the replace, `markBackgrounded`, the first lines of the two completion handlers and the route fallback in `onSmComplete`), `execution-stops.svelte.ts` (2 sites) and `inline-pty-dock.ts` (the reorder). Estimate for 1c-i: about 130 changed lines across six files plus the two new files and their tests.
- Unit tests, each asserting the index contents and how many times `onEnded` fired:

| Path | Index afterwards | `onEnded` |
|---|---|---|
| pending → server id → `sm:complete` | empty | once, under the **server** id |
| **`sm:complete` arrives before `sm:exec:started`** (held, then replayed after the rename) | holds the turn until the replay; then empty | once, at the replay |
| pending → id collision | empty | never |
| pending → routed to a PTY → bound → exit | empty | once, with the PTY's work key and the pending row's `startedAt` |
| pending → stopped before it started | empty | once, reason `stopped` (no return) |
| running → backgrounded → **`sm:complete`** (route already unbound), exit 0 and exit 1 | holds the turn until the completion | once, at the completion, with its exit code; the block shows that exit and no longer "(backgrounded)" |
| `cls` → `sm:exec:complete` | empty | at most once, reason `complete`, exit 0 (under the 5s floor, so no row) |
| inline PTY bound → docked (adopted) → `process:exited`, with a **real tile** | **one turn throughout**, with no execution id after the dock and the tile as its process | once, under `pty:<daemonProcessId>` |
| the old block retired after an adoption | still holds the turn | never |
| **tile creation fails during a dock** | the turn still points at the inline block; the block is still in the transcript; no process was added | never |
| a tile spawned directly (`/tile`), bound, exits | empty | once |
| an execution appended already ended (a system or error row); a tombstone; a restored PTY block | empty | never |
| stop and the exit it causes both report | empty | once |
| clear / dismiss / process retired while running | empty | never (retired is not finished) |
| hydration of a running turn; of an ended one | the running turn only | never |

**Activity cells.** `processActivity.apply()` replaces the whole `byProcess` record (`process-activity.svelte.ts` 80–91), so a naive read invalidates every reader. The store keeps the record as it is and adds two per-id `SvelteMap`s written inside `apply()`:

| Cell | Fields | Written when | Read by |
|---|---|---|---|
| `statusCell(processId)` | `state`, `since` | `state` changes. `since` is stamped then and **carried across** an `apply` that does not change state | node builder, predicates, aggregates |
| `telemetryCell(processId)` | `lastOutputAt`, `evidence`, `status`, `progress`, `progressState`, `title` | any of them changes | the one leaf row that shows them |

Both are deleted in the store's `forget` / exited path. The whole `ProcessActivity` answer is preserved; only who is invalidated changes.

**Structural cells: what a per-desktop derivation is allowed to read.** One `$derived` per desktop is not enough to get "exactly one desktop's derivation ran". Five of the stores above replace a whole collection on every write, and a derivation that looks its own desktop up through one of them subscribes to all of it:

| Input | How it is written today (verified) | A per-desktop reader of it wakes on |
|---|---|---|
| desktops and their processes | `desktops` is one `$state` array; `updateDesktop` replaces the array, and `updateProcess` replaces the desktop and its process array through it (`desktop.svelte.ts:94, 305–313`) | every desktop's change |
| tasks | `byDesktop` is one `$state` record, replaced whole on create, mutate, remove, restore and reset (`tasks.svelte.ts:121, 157, 184, 313, 327, 360, 372, 383`) | every desktop's task change |
| widget panels | `byDesktop` is one `$state` `Map`, replaced whole (`widget-panels.svelte.ts:135, 146, 474`) | every desktop's panel change |
| interruptions | one `$state` array, replaced on add, update, dismiss and clear (`interruptions.svelte.ts:168, 175, 273, 360, 371, 399`) | every interruption anywhere |
| connection states | one `$state` `Map`, replaced whole (`connection.svelte.ts:218, 397, 464, 497`) | every host's change |
| session managers | one `$state` `Map` (`session-manager.svelte.ts:117`), read to resolve a process's host | every manager's change |

The other inputs are already per key and need nothing: `turnIndex` (a per-desktop `SvelteMap`, new), chat slots (`slotsOf(desktopId)`), the activity cells, `AiChatSession` (its own fields), `agentTurns` and `railMarks` (new, a `SvelteMap` per thread key). Process tab state is not an input at all: output replaces `processStates`, a separate map (`desktop.svelte.ts:447–456`), which no node derivation reads.

**The rule: only a splitter reads a coarse store; a derivation reads only its own cells.**

- `rail-graph` owns five keyed `SvelteMap`s of **cells**, each a small plain object holding only what a node needs:

  | Cell | Key | Holds |
  |---|---|---|
  | `structure` | desktop id | the desktop's name, foreground and split ids, and per process: id, kind, name, state, tile flag, **resolved host key** and connection status text |
  | `tasks` | desktop id | per task: id, title, branch, worker key and worker state, changed count |
  | `panels` | desktop id | per panel: id, kind, repository path, owner process id |
  | `interruptions` | desktop id, plus one `unowned` cell for the Inbox's standalone records | per interruption: id, reason, owner process id, session ids |
  | `host` | connection key | state, attempt, older-server flag |

- **One splitter per coarse store**, each an `$effect` inside the controller's root. It reads the coarse store, projects every key with a pure function (`rail-cells.ts`), and **sets a cell only when the projection differs from the one held**, field by field. A cell whose key is gone is deleted. The splitter is the only reader of the coarse store, so a write to desktop B runs one splitter pass (a comparison per desktop, no node built) and one cell `set`, and wakes one derivation.
- **Why a splitter and not a call at each mutation site.** The mutation sites are many (`updateProcess` alone has fifteen callers in `desktop.svelte.ts`, tasks have seven writes) and a site that is missed leaves a stale row with nothing to catch it. The splitter observes the replacement itself, so it covers membership replacement, `updateDesktop`, `updateProcess` and every task mutation by construction, including ones added later. It also keeps the stores unchanged. The task store mutates a task in place and then replaces the record (153–158); the projection copies fields, so the in-place write cannot leak a shared object into a cell.
- **Lifetime.** `railGraph.sync(desktopIds)` is unchanged and still owns the entries. Disposing an entry deletes that desktop's four cells. A derivation whose cell has not been written yet reads `undefined`, yields no nodes, and re-derives when the cell is set; the mounted test covers a desktop created after mount.
- **Counted separately.** The budget below counts splitter passes and cell writes as well as derivations, so a splitter that rewrites every cell shows up as a number.

Other rules:
- The node builder is identity-preserving: it reuses the previous node object when its fields are equal, so `{#each … (n.key)}` rows do not re-render for a sibling's change.
- One `$derived` per desktop id, owned by the controller below; Projects is a second `$derived` regrouping those lists.
- **Who owns each derivation: one controller, not the rows.** v6 put the per-desktop `$derived` inside `DesktopRow`. But Projects, the Inbox, the pulse, the filter and collapsed navigation all read the same node lists, and 9.1 lets the Sessions lens unmount when another lens is selected: disposing the row would dispose the only list the other lenses have, and rebuilding it per lens would make several projections with separate identity caches.
  - `lib/stores/rail-graph.svelte.ts` is created once, with the rail's sources, under **one `$effect.root`** whose disposer is registered with `rail-sources`. It lives as long as the app shows a rail at all: **while the rail is collapsed, and across every lens mount and unmount.**
  - It holds a keyed **`SvelteMap`**`<desktopId, { nodes: () => RailNode[]; dispose(): void }>`, so a reader of `nodesOf(id)` or of the aggregates is invalidated when an entry is added or removed. A plain `Map` would not do that: a desktop created after the rail mounted would have no row until something else re-rendered. Each entry is its own **child `$effect.root`** holding that desktop's `$derived` and its identity cache, so one entry can be disposed alone.
  - **Membership is an explicit call, not an effect: `railGraph.sync(desktopIds)`.** It diffs the ids against the map's keys: a new desktop gets an entry, **a desktop that is gone has its entry disposed and deleted.** It is called from the one place desktop membership changes, `setDesktops` (`desktop.svelte.ts:595`, which every create, close, reorder and restore goes through: `desktop-core.svelte.ts:73, 114, 217, 277`, `desktop-restore.ts:494, 501`), and from the two resets (`desktop.svelte.ts:1344, 1701`). Nothing else creates or removes an entry. **`railGraph.sync([])` disposes every entry**: that is what the two resets pass, and the test asserts an empty map and that each entry's teardown ran. `sync` is a plain function over ids, so it is unit-tested in the ordinary gate.
  - **What can be tested where.** There is no `$effect.root` in `lib` today, and under vitest Svelte resolves to its server build, where effects and deriveds do not run. So: the unit tests cover `sync` (entries created and disposed) and the pure node builder; **every assertion about how many times a derivation ran is in the mounted suite only.**
  - `DesktopRow`, `ProjectsLens`, `InboxLens`, the pulse and the lens badges **only read** `railGraph.nodesOf(desktopId)`. No component creates a node derivation.
  - A `$derived` runs only when something reads it. The aggregates (pulse, badge counts) are computed in the controller's own effect, which is the standing reader while the rail is collapsed.
  - Acceptance (mounted, in the budget test below): with **Inbox selected**, then **Projects selected**, then **the rail collapsed**, change a background process's state, add and remove a chat slot, **and create a new desktop** (its row, its pulse contribution and its badge appear without any other change). **And, on desktop B while desktop A is untouched: change a process's structural fields (name, state, host), add a process, remove a process, create a task, update a task, remove a task, add and remove a widget panel, raise and dismiss an interruption, and change B's host state.** Each time: the pulse and counts are right; **exactly one** desktop's derivation ran; unchanged nodes are the same objects as before; and after the desktop is removed its entry is gone and its derivation never runs again.
- **Cells are replaced, never mutated.** A `SvelteMap` is shallow: `map.set(id, { ...next })` notifies, `map.get(id).state = x` does not. Every cell write is a `set` of a new object, and is skipped when the new value equals the old.
- **Measurement is local.** The mockup's `fitAge`, `fitWell` and `fitOrphan` rescan the page because it is a static page. In the app each is a per-row action (`use:fitMeta`, `use:fitWell`) that measures its own element on mount and on its own `ResizeObserver` callback, writes at most once per callback, and converges in one pass (dropping a phrase can only shorten a line).
- A daemon-reported `title` is **leaf telemetry**: it is read by the leaf row from `telemetryCell`, never copied into `RailNode.title`, so a program that retitles itself ten times a second re-renders one text node and derives nothing. `RailNode.title` is the structural name (the command, the chat's title).
- The mounted budget test counts derivation runs, DOM updates, `ResizeObserver` callbacks **and layout reads** (`getBoundingClientRect` / `offset*` through a counted wrapper), so a layout loop or a whole-rail rescan shows up as a number. The budget is an acceptance target; nothing here has been measured.
- Clocks: the 1s `activityClock` is read only by blocked or working leaves; a minute tick drives ages.
- New bus-driven state follows `.claude/rules/flush-sync`: mutate, then call bare `flushSync()` (under vitest `flushSync(fn)` does nothing, so tests assert on state after the bare call).

Budget, asserted by a **mounted** test (browser conditions, not the server build) that counts derivation runs and DOM updates, with 20 desktops × 10 children:

| Event | Allowed |
|---|---|
| an output chunk on any terminal | **0 node-list derivations, 0 node rows re-rendered.** Two intended exceptions, each confined to its own indicator: the owning background desktop's `.unread-badge` (output increments `desktopUnreadCounts`, `desktop.svelte.ts:466–473`; that map is replaced, so every desktop row's unread read re-runs and returns an unchanged number), and the one leaf that shows `telemetryCell` |
| one activity state change | 1 desktop's list re-derived; 1 row + ≤ 2 ancestor badges re-rendered |
| a clock tick | only blocked/working leaves |
| a write to one desktop's processes, tasks, panels or interruptions, or to one host | 1 splitter pass, 1 cell written, **1 desktop's list re-derived** (for a host: each desktop on that host, and no other); every node of every other desktop is the same object as before |
| a lens switch | no node built |
| a chat slot added/removed | that desktop's list only: slot membership is a **per-desktop** cell (`slotsOf(desktopId)`), not one global version counter, which would wake every desktop's reader |

---

## 3. Inbox

### 3.1 What enters, and what never does

The Inbox must be emptiable. So the rule for returned work is about **attention, not duration**:

> Work that ends while **its result is readable** — the outcome and the end of the output are on screen in an uncovered pane, on the active tab of a focused window, with someone there — **never creates a row**, success or failure. You watched it end.

"Its pane is visible" was not enough. v4 took terminal visibility from `liveShelfVisibility`, whose observer uses `threshold: 0` and records `entry.isIntersecting` (`live-shelf.svelte.ts:32–33, 52`): one pixel of a 400-line block counts. A sliver of a block is not a result anyone read.

**The observation contract.** "Watched" has one owner, `lib/stores/pane-observation.svelte.ts`:

```ts
paneObservation.register(id, probe): () => void     // the mounted surface registers a probe; returns a disposer
paneObservation.measure(id): Promise<Observed>      // called by the end transition. Awaits the probe once
// probe(): Promise<{ desktopId; outcome: DOMRect | null; end: DOMRect | null; clip: DOMRect | null; layerShown: boolean; covered: boolean }>
//   The probe is async because the surface must finish its own layout work first (below).
// Observed = { watched: boolean; missing: Array<'focus' | 'present' | 'outcome' | 'end' | 'layer' | 'cover' | 'no-probe'> }
```

**The decision is a measurement, not a callback.** v5 waited for an `IntersectionObserver` delivery after the ending. An observer reports *changes*: a target that was already in view and stays in view delivers nothing, so a fully visible chat would have timed out as "unknown" and filed a row. v6 measures:

1. the probe awaits `tick()` (the ending, and any result line, are in the DOM);
2. **a terminal's probe then re-pins its own scroller if it was following.** `Terminal.svelte` follows the bottom from an effect that scrolls inside `tick().then(…)` (~1274–1291), and that effect tracks the execution list and the last block's output count, **not** the result line. A block that grows by its result line would otherwise be measured with its end 22px under the fold, and the most common watched case (tailing a long command to its end) would file a row. So the probe runs the same pin the shelf already uses (`repinFollowing`, ~1297–1306: scroll to the bottom only if that scroller was following) synchronously, and only then reads rectangles;
3. the probe reads `getBoundingClientRect()` for the two targets and for their **clip root**, which forces layout;
4. a target is readable when its rect has height (or is the zero-height sentinel) and lies wholly inside the clip rect, the clip rect lies inside the window's viewport, and the layer and cover facts hold.

**`measure` is asynchronous and `turnIndex.finished` is not.** `onEnded` delivers the transition synchronously with the turn it removed; the consumer (`rail-marks`) then awaits `paneObservation.measure` and writes the ending. The write names the turn's `inc` and `turn` (3.7), so a thread whose next turn started while the measurement was pending is not touched: the write is for the turn that ended, and the backend refuses it if the row has moved on.

`IntersectionObserver` stays where it is for continuous hints only (the live shelf, lazy mounting). It never decides "watched".

**Targets and their clip roots, in today's DOM:**

| Surface | **Outcome** target | measured against | **End** target | measured against |
|---|---|---|---|---|
| command block shorter than its pane | the header outcome badge (`.badge.success`, `.exit-code`, `.exit-unknown`, `.cancelled`, `.dismissed`, `.abandoned`; inside `[data-block-header]`, `ExecutionBlock.svelte` ~197–245) | **the block's own `.pane`**: the nearest `.pane` ancestor (`Terminal.svelte:1515` and `1536`; `overflow-y: auto`, 1626). A split has two, so the probe uses `closest('.pane')` from the block, never a query from the terminal's root | a zero-height sentinel after the last output line, `[data-block-end]` (new) | the same scroller |
| command block **taller than its pane** | the **result line**, `[data-block-result]` (below) | the same scroller | `[data-block-end]`, which sits directly under the result line | the same scroller |
| inline PTY block | the header badge once the process has exited, or the result line by the same rule | the same scroller | the bottom edge of the block's terminal element | the same scroller |
| agent chat | the status text `.chat-header .status` (`AiChat.svelte:500`). It is **fixed chrome**, a sibling of the list, not inside it | the chat's root, **`.ai-chat`** (`AiChat.svelte:491`) | a sentinel after the last message, `[data-turn-end]` (new); for a turn that ended blocked, the prompt overlay's root | the scrolling list, **`.messages`** (`AiChat.svelte:535`) |

**The result line is a property of the block.** v5 showed it only if the header happened to be scrolled out of view at the instant the command ended, and did not keep it. The same long block then had a result line or not depending on where the user was, and lost it on reload.

- **Rule:** a block that is **taller than its pane when it ends** gets a result line. Nothing about scroll position enters into it.
- The mounted block decides it with one comparison, `blockHeight > paneHeight`, made **once**: at the ending if the block is mounted then, otherwise the first time an ended block mounts. The answer is kept in the execution's render state (`updateExecutionRenderState`, the existing `ExecutionRenderState` API in `desktop.svelte.ts`, which is where per-block presentation state must live under `no-dom-state`), so it does not flicker on resize or scroll.
- Render state is in memory. After a reload the block makes the same comparison on its first mount, so a tall ended block gets its line back. Nothing is persisted for it.
- **What it looks like:** one muted line at the end of the block, 22px tall, a 1px rule above it, holding the **header's own outcome badge** and the duration in `--text-muted`. The badge is not redrawn for the footer: the `{#if}` chain that picks it (`ExecutionBlock.svelte:211–245`) becomes one snippet, `outcomeBadge(execution)`, used in both places. So the footer says exactly what the header says: `✓`, **`✗ 1`** (the header shows the bare code, `✗ {exitCode}`, line 241, not "exit 1"), "(cancelled)". Two cases where the footer does not repeat the header letter for letter: **an unknown exit reads "exit unknown"** (the header's `—` stays, with its tooltip; alone at the bottom of 288 lines a dash reads as a rendering gap), and **a badge that is a sentence is cut at its dash** ("Ended — the server no longer has this command" → "Ended", "Stopped — …" → "Stopped", "Abandoned — …" → "Abandoned"; lines 215–232), with the whole sentence in the footer's `title`. The footer is one line, never wraps and never grows: it is 22px in every case. No background, no border colour, no second banner. Drawn in `mockup-app` in both themes: a tall failed block ("✗ 1 · 3m 12s"), a tall successful one ("✓ · 41s"), a tall cancelled one, one with an unknown exit ("exit unknown · 6m 40s"), an abandoned one ("Abandoned · 12m" under the header's full sentence), and a short block with no line.
- **The badge in the line goes to the top of the block.** After reading the outcome under 1,200 lines the next act is to look at the command or run it again. Clicking the footer's badge scrolls the block's header into view and focuses it (`[data-block-header]` is already a tab stop). The line also opens the block's existing context menu.
- **It is not announced twice.** The header badge already carries the outcome for a screen reader. The whole footer is `aria-hidden` and is not a tab stop; it is a pointer target and a visual fact, and keyboard and screen-reader users have the header.
- It fixes something independent of the Inbox: today a failure at the bottom of a long block shows its `✗` only at the top.

`watched` is true only when **every** fact is positively known:

| Fact | Source | Notes |
|---|---|---|
| the window has focus and the desktop is the active tab | `attentionStore.isLookingAt(desktopId)` — today a private function (`attention.svelte.ts:106`); **exported** | |
| someone is there | `attentionStore.userPresent()`: a key or pointer event in the window within `USER_PRESENT_MS` (2 minutes, an internal constant with an injected clock) | provisional. See "present again" |
| **the outcome is readable** | the outcome rect is wholly inside its clip rect | a percentage of the whole block is never used |
| **the end is readable** | the end rect is wholly inside its clip rect | |
| its layer is shown | terminal: the `shelfActive` condition `Terminal.svelte` already computes (active desktop and not `layerHidden`); chat: it is the **selected slot** of its stack | a hidden layer can still return a non-empty rect, so this is a separate fact |
| nothing covers it | `overlayManager`: no editor, viewer, settings overlay or modal dialog is above that pane | an overlay does not change the rects either |

Cases, each of which is **not watched**:

| Case | Why |
|---|---|
| one pixel of the block is in the pane | neither target is inside the clip rect |
| only the command header is visible (output and end below the fold) | the end is not inside |
| output is visible, but the last lines and the completion are below the viewport | the end is not inside |
| a chat scrolled up into its history when the turn ends | `[data-turn-end]` is outside `.messages`' rect |
| the chat's list is in view but the pane is narrowed so the header status is clipped | the status is outside `.ai-chat`'s rect |

Rules:
- **No probe, or any fact unknown, means NOT watched, so a return is created.** Suppression needs positive proof. A false "not watched" costs one Settle; a false "watched" loses a failure.
- **When it is measured.** Once, after the end transition: `turnIndex.onEnded` (terminals) and an applied agent `ended` message (the daemon's completion for that ordinal, 3.7; never the chat's `isProcessing`). **For an agent the measurement waits until that turn's output is on screen** (`whenRendered`, 3.7): at most the 2s grace, and not at all when the document or the chat's layer is hidden or nothing is subscribed to the process; each of those, and the bound being reached, is **not watched**. The answer is captured into the transition before the agent's 2s grace. A pane revealed during the grace does not make the turn "watched"; if the turn is still current when the grace ends, the row is created **already seen**.
- **Present again.** When the only fact missing was `present`, and input arrives within 60s while a second measurement still finds both targets readable, the row is **settled automatically**, with no toast. It is listed in Settled today with the reason **"watched"**, so someone who wonders where it went can see why. Away-from-desk keeps its row.
- `MIN_TURN_MS` (5s) is only a floor under this: an unwatched command shorter than 5s still creates nothing.
- A watched failure stays visible where it happened: the block is red, and its shell row says "last command failed to run" until the next command (2.3). Only the machinery's failures are red; failing tests are a finding on the block. It does not become Inbox work.
- **Cost.** One measurement per ending, on the surface that ended, inside one forced layout: a rectangle for each of the two targets and for each distinct clip root. A terminal's two targets share one root (three rectangles); a chat's two targets have different roots (four). A terminal adds the two reads it already needed before measuring: the block-taller-than-pane comparison that decides whether a result line exists, and the scroll height for the re-pin. So **at most six layout reads per ending**, and the mounted budget test counts them. Nothing is scanned.
- Tests (mounted, real layout):
  - **a fully visible chat whose geometry does not change at completion** → watched, no row (the case a callback-based rule fails);
  - **a tall terminal block, tailed to its end, whose result line is inserted by the ending** → watched, no row (this fails if the probe measures before the re-pin);
  - the same block in the **split** pane while the main pane is scrolled up → measured against its own pane;
  - a turn that ends and restarts before `measure` resolves → the ending is written for the turn that ended, and the new turn's row is untouched;
  - the five not-watched cases above;
  - an active desktop with the work in a background split pane; an editor overlay over the terminal; a block revealed during the grace; a chat that is not the selected slot;
  - no input for 2 minutes, then input within 60s (settled, reason "watched") and after 60s (row stays);
  - a restored tall block still has its result line.

| Item | Key | Enters when | Section |
|---|---|---|---|
| Agent chat | `agent:<threadKey>` (3.7) | blocked; or a turn ends unwatched; or working | by state |
| Task | `task:<taskId>` | its worker is blocked, working, or ended unwatched; worktree missing | by state |
| Terminal work (inline PTY, command turn ≥ 5s) | its durable work key: `pty:<daemonProcessId>` or `cmd:<processId>:<executionId>` (2.5) | blocked on input; working ≥ 5s; a live PTY (or PTY tile) the daemon cannot classify — a dev server, `htop` — is Working as **running** until it exits, a shell idle at its prompt is not; ended unwatched | by state |
| Credential prompt | `auth:<requestId>` | `authPromptStore` | Needs you |
| Replace-server question | `replace:<requestId>` (has a deadline) | `serverReplacePromptStore` | Needs you |
| Held elsewhere | `held:<sessionId>` | `interruptions` | Needs you |
| Host incident | `host:<connectionKey>` | connection leaves `connected` | Working while reconnecting; To review when failed; Needs you when it needs a credential |
| Lost / can't verify | a thread row, `lost:<sessionId>` | `interruptions` (`daemon-restarted`, `unverified`) | To review |
| Server stopped / older server kept | `notice:<kind>:<hostKey>` | `daemon-stopped`; `connectionStore.getOlderServer` | To review |

One host, one card: a blocking request beats an outage and carries the connection line. Threads on an unreachable host fold under the host card. `notificationStore` entries are not Inbox items; the log is linked from the footer.

### 3.2 Sections

| Section | Contents | Order | Default |
|---|---|---|---|
| **Needs you** | `isBlocked` and not snoozed | kind rank (approval, question/input, credential, decision), then `blockedSince` oldest first | open, cards |
| **To review** | returns and notices, until settled | `returnedAt` newest first; set once | open, rows |
| **Working** | busy threads; hosts reconnecting. Listed last, each as "can't verify · *desktop*" and counted apart: threads whose restore is `unresolved` (3.7), with **Retry**; and agents whose daemon has no turn state or whose open turn is **`uncertain`** (3.7), with **Open** (accessible name and tooltip "Open the chat to check"; a retry would ask the same daemon the same question). Both name the desktop, so the two rows differ only by their button | `startedAt` | folded: "Working 5", or "Working 4 · 1 can't verify" |
| **Snoozed** | snoozed items; header adds "n waiting on you" when any is blocked | wake time | folded |
| end of list | "Settled today · Show", "Notification log". **No count**: a settled command's line is kept in memory for this window only (3.7), so after a reload any number would be short. Unfolded, the list ends with "Commands: this window only" | | |
| fixed rows (outside the scroller) | the scope line (4.3), or whatever outranks it (4.1) | | one or two lines |

Three agent rows say more than "working" or "finished", because that is all that is known:

| What the daemon says | Row |
|---|---|
| the open turn is `uncertain` | Working: the `?` orb, "can't verify · *desktop*", **Open**. Never the working arc |
| a turn ended with `uncertain` on its outcome | To review: the `?` orb and **"may have finished"** (or "may have failed") in the neutral meta colour, with **Open**. Never the green check or the word "finished". Tooltip and accessible name: "A message was sent while the previous one was still running, so this ending may belong to either. Open the chat to check." An `exited` outcome is certain and reads as it always does |
| `errorReported` on an open turn (a Copilot turn that reported an error and has not gone idle) | Working: **"error reported · still open"**, the first phrase in the failed colour. After the usual 20s without output it takes the stalled orb like any quiet turn. When the idle comes it ends `failed` |
| a turn is running and this page holds no mark for it (it began before this window opened, 3.7) | an ordinary Working row whose tooltip and accessible name end **"started before this window opened · won't be listed when it ends"** |

**Why "To review" and not "Came back".** The section holds finished work, failed work, lost sessions, sessions that could not be verified, unreachable hosts and older-server notices. "Came back" is false for half of those (a lost session did not come back; an unreachable host is the opposite). What they share is the user's side: none needs an answer, each deserves a look. "To review" says that and pairs with the act that clears it (Settle = reviewed). It does not promise the work is good: row copy stays literal ("worker ended", never "ready").

### 3.3 Lifecycle

| Event | Effect |
|---|---|
| Thread becomes blocked | to Needs you. Wakes a snooze only if the request id differs. Not settle-able while blocked |
| Request answered / cancelled / replaced (anywhere) | leaves Needs you by itself |
| Work ends **unwatched** | the thread row's return is written; row appears unseen (bold title + a solid dot in the row's own left gutter) |
| Work ends **watched** | nothing |
| Work ended with only "someone is there" missing, and input returns within 60s with the result still readable | the row is settled automatically, without a toast (3.1) |
| User opens the row, or a later `paneObservation.measure` finds it readable | `seenAt` set: un-bolds, dot goes. **It stays** until settled |
| Thread works again | its open return is marked superseded (kept in Settled today); the next unwatched ending belongs to the **new turn** (3.7) |
| Settle (✓, `Delete`, menu) | row collapses; toast; undoable (3.4) |
| Auto-settle | when the object is gone (chat closed, task finished, desktop shut down), or seen + 7 days. Never while blocked; never an unseen failure |
| Expired replace-server question | card leaves Needs you; a To-review notice "staging kept its older server · Replace now" takes its place |

### 3.4 Settle, undo, discoverability

- **Resting ✓ button** on every To-review row when the rail is ≥ 232px wide; below that, on the focused or hovered row (`:hover`, `:focus-within`; a `@container` rule, not a JS breakpoint). 22px box, 3:1 glyph contrast, `aria-label="Settle <title>"`. Rendered in `mockup-lenses`, and at 208 with a focused row in `mockup-widths`. Below 232px the first-run hint adds "Focus a row to settle it", because the resting button is not there to be discovered.
- **First-run hint**, shipped in phase **2b-i with the feature**, shown above the first To-review row until the first settle: "Settle what you're done with. The work stays where it is." (`mockup-states`, Inbox in use.)
- **Undo**: toast "Settled "dotnet test" · Undo" in its own row above the footer (it covers nothing), announced through the live region, 5s. `Ctrl+Z` inside the rail undoes the most recent undoable rail act (settle, settle-all, snooze, close) **until the next undoable act**, not only for 5s. "Settled today · Show → Un-settle" is the longer-lived path, and its reach is stated: **agent, task and PTY rows survive a reload** (their row keeps the settled return, 3.7); **a settled command is listed until this window reloads**, because its row is deleted on settle (3.7, Bounds) and the list is in memory. The section's tooltip says "Commands settled before this window was reloaded are not listed", and the acceptance test asserts both halves. The key is named in the toast button's tooltip, not in its text (it does not fit at 180).
- "Settle all seen" (section menu) settles only seen rows; one Undo restores all.
- Undo targets the **turn** it was offered for. If that thread has started a newer turn since, Undo does nothing and the toast says "Newer work replaced that row" (3.7).
- Saving is honest (3.7): a settle shows at once; if its write is not acknowledged the rail's fixed row says "Inbox changes aren't saved yet · Retry" — one line for the rail, not one per row (4.1) — and the row stays settled locally.
- Undo for **Close** restores the tab at its previous position.
- Owner of all of this: `rail-marks.svelte.ts` (3.7).

### 3.5 Snooze

| Item | Choices | Default |
|---|---|---|
| Needs you (approval, question, input, credential, held) | **30 minutes**, 2 hours | 30 minutes |
| Replace-server question (has a deadline) | **not snoozable**; the card shows "Keeps the older server in 38s" | |
| To review, Working | 30 minutes, 2 hours, Until it asks again | Until it asks again |

- A snoozed blocked thread **keeps its needs-you orb** on its leaf in Sessions and Projects, drops out of the pulse, the Inbox count and `Ctrl+Alt+J`, and is counted in the Snoozed header: "Snoozed 2 · 1 waiting on you".
- Suppression lives in the store that escalates, at the point every escalation passes through. `attentionStore.request()` and `relight()` both end in `light()` (`attention.svelte.ts:115`, `142–145`); the mute check is **in `light()`**, so switching tabs or blurring the window cannot relight a muted source.
  - `attentionStore.mute(source, episode, until)`: records the mute; if that source is already lit it is removed from `waiting`, and OS attention is settled when no unmuted source remains on the desktop. The source stays in `pending`.
  - `attentionStore.unmute(source)`: called by `inboxStore` on expiry; re-evaluates, and lights the source if it is still pending and the user is not looking.
  - `attentionStore.rekeySource(old, new)`: a chat's source moves from its slot key to its attachment key when it binds (3.7).
- This requires a **stable** source: `AiChat.svelte` (~220) mints a random source id per mount today; it becomes the thread key.
- **A blocking episode has an identity.** Agents: the provider's request id (3.6). Terminals: `ProcessActivity` has no request id, so the episode is `${processId}@${since}`, where `since` is stamped on entering `needs-input` and carried while the state holds (2.5). Repeated classifier reports of the same state are the same episode; answering leaves the state and ends it; a later prompt is a new one. To keep a redraw from looking like a new prompt, re-entering `needs-input` within 3s with the same `evidence` line continues the previous episode.
- Wakes on: the timer; a **different** episode; a failure; the user typing into the thread. Timers are owned by `inboxStore` (they fire with the Inbox unmounted and bump a `wake` version; no clock is read by a derivation).
- The row's details and accessible name say when it returns: "snoozed until 14:32". That is how a user finds out why a blocked item is missing from the pulse.
- **Settle never clears attention**, and a blocked item cannot be settled.
- Tests: tab badge and OS escalation stay off for a muted episode and return on a new one; snooze, then switch tab and blur the window → no relight; expiry with the rail collapsed and no provider output → it lights; two blocked sources on one desktop, one muted → the desktop stays lit for the other.

### 3.6 Prompts and answering

**The prompt is a getter, never a copy.** Each provider exposes a pure function over state it already owns:

```ts
interface PromptView {
  requestId: string;
  kind: 'approval' | 'question' | 'input';
  title: string;                       // "Claude wants to run"
  body?: string;                       // the full command / question
  options: { id: string; label: string; kind?: 'allow' | 'deny' | 'other' }[];   // the reporter's own ids and labels
  complete: boolean;                   // false when the provider gave less than the whole request
}
// AiChatSession gains:  promptOf?: () => PromptView | null     (supplied by the provider at construction)
```

- Claude: over its pending permission/control request. ACP: over `AcpPermissionPrompt { requestId, title, options: {optionId,name,kind}[] }` (`acp-chat-state.svelte.ts:27–33`). Copilot: `CopilotPermissionRequestPayload` **already carries `requestId`** (`notification-types.ts:68`); only its *input* request lacks one and gets an id minted when the request arrives.
- ACP's permission title is not the full command (the tool-call detail is discarded around `AcpChat.svelte:660–690`), so ACP reports `complete: false` unless the tool-call content is present. **An incomplete prompt offers Open only.**

**Act registration: one model.** The mounted chat component registers its answer function in `prompt-acts.ts` keyed by `requestId`, and unregisters when the request changes or the component is destroyed:

```ts
promptActs.register(requestId, (optionId) => Promise<void>)   // returns a disposer
promptActs.answer(requestId, optionId): Promise<'ok' | 'replaced' | 'failed'>
```

Chosen over session-level acts because the answer paths (failure handling, restore, the provider's own bookkeeping) already live in the three chat components, and `OverlayStack` keeps every slot mounted while hidden, so a registered act exists whenever the prompt does. No registered act (chat not mounted, or after a restore before it binds) → the card offers **Open** only. The registry is keyed by request id, so a click for a replaced request finds nothing and the card says "This request was replaced".

Cards (`mockup-states`, Inbox in use):

| Card | Shows | Acts |
|---|---|---|
| Approval | title, where-line, full request text, **all of it in view** (monospace; wrapping rules below; over 12 lines: "Show all", and options stay disabled until expanded) | the reporter's options: 2 side by side, 3 stacked (one column below 216px); **more than 3, or `complete: false` → Open only**. Options have equal weight and fixed order. Secondary row: Snooze, Open |
| Question (agent asks) | the whole question | **Answer in chat** (opens and focuses the chat input). No answering in the rail |
| Terminal input | the last line of the prompt | **Go to terminal**. Nothing is typed in the rail |
| Credential | host, what is asked, "Authentication dialog open" | **none.** The dialog is modal and in front; the card is status only |
| Replace server | versions, how many sessions end, the time left (no separate age: one timer per card) | dialog up: **none** (status only). Dialog put off: **Show dialog** |

- **Never approve something partly hidden.** The well does not scroll sideways (v4 did, and a reader could press Allow with `$STAGING_DEPLOY_TOKEN…` cut off at the edge). Wrapping, in order:
  1. Lines break **between tokens**. A token is a word, a flag, or a **flag with its value** (`-H X-Deploy-Token:…`, `-d ref=feat/auth`, `--base main`): a flag followed by a word that is not itself a flag stays on one line with it. A **one- or two-letter flag** is never left at the end of a line with its value on the next, even when the value has to wrap inside the well (rule 3). A **longer flag** keeps its value **when the pair fits a line**; a pair that does not fit is two tokens. This is a display rule about what follows a dash; it does not know which flags take values, and keeping a boolean flag beside the next word costs nothing.
  2. A flag, or any token, **shorter than the well never breaks inside**.
  3. A single token **longer than the well** wraps inside the well. It breaks only after `/ : = _ , . -` (a path breaks only after `/` or `.`); if a token has none of those within a line's width, it breaks at the line's width.
  4. **The continuation mark is a hanging `›`**, at the start of each continuation line of a broken token, in `--text-muted`, regular weight. `↵` (v5) reads as a newline in a shell command that already uses `\` for real ones, and v5 drew it in the attention colour, where five or six of them competed with the card's real signals. The mark is `aria-hidden` and `user-select: none`, and the well handles `copy` by writing the request's own text, so neither the mark nor a layout break reaches the clipboard; the accessible text is the unbroken token.
  5. A token's continuation lines are indented **one character more** than an ordinary wrapped line, so `internal/hooks/api` under `https://deploy.` does not look like a new argument.
  6. **A token that fits is never broken to keep its backslash, and a backslash never gets a line of its own.** A trailing `\` stays on its token's line when both fit. When the token fits and only the backslash does not (`--force-with-lease \` at 180px), **the token stays whole and the backslash hangs in the well's right padding**, directly after it. v6 broke the flag (`--force-with-` / `›lease \`); v7 kept the flag whole and put the backslash on the next line behind the mark, which left a line holding only `›\` — the weakest line in the well, and one that reads like a token. **Measured in the mockup:** with v7's narrow well (6px padding, one character of hanging indent) the room was 5.3px against a 6.6px character, so the rule fell back. Below 200px the well therefore gives **2px of its left padding and a quarter character of indent** to the line (padding `6px 6px 6px 4px`, indent `0.75ch`), after which the backslash fits with no clearance to spare: it sits against the well's inner edge. That is the honest state of it at 180px, and 208px and up do not need the hang at all. Where even that is not enough (a font or zoom that leaves less than one character), the backslash goes to the next line as in v7; the fixture reports both counts (`hang`, `bs-next-line`), and the mockup's widths show one hang and no fallback.
  7. Nothing is elided and nothing is clipped. The page checks it: no well has `scrollWidth > clientWidth`, no flag-and-value pair that fits a line is split, no token that fits a line is broken, and a line holding only a mark and a backslash exists only as rule 6's stated fallback (the fixture's `bs-next-line` count; zero at every width the mockup renders).
- **Copy command has one home at every width: a small copy glyph in the well's top-right corner.** It is a real button (`aria-label="Copy command"`, `--text-muted`). The drawn glyph is 18×15px and **its target is 24×24px**, extended outward so it covers no request text. **DOM order is the keyboard order: the well, Allow, Deny, then Copy.** The well and the decisions sit in one wrapper, the button is that wrapper's last child, placed over the well's corner, and a same-sized spacer floats in the well so only the first line gives way to it. Its focus ring is drawn at 180px in `mockup-widths`. v6 put the act in the footer row and moved it into a menu below 232px, where nothing showed it existed; the narrowest rail is where a request is hardest to read and most worth pasting somewhere else. It copies the request text exactly as the agent sent it, with real newlines and no marks. **Feedback: the glyph becomes a check, in the same box, for 1s**, and the live region says "Copied" once. No text replaces the glyph, so nothing reflows under the pointer, and the toast row is not used: that belongs to Settle and Undo. A failed clipboard write leaves the glyph as it is and the live region says "Couldn't copy". The footer row is Snooze and Open only.
- The well is not a focus stop; it has nothing to scroll.
- Below 232px the well, the where-line and the decision grid take the **full card width** instead of sitting beside the glyph column (`mockup-widths`: a short and a long request at 180, 208 and 264px/16px).
- 2c tests: a request whose longest token is wider than the well at 180px renders every character, and Allow is enabled without any scrolling; the copy glyph is present, has a 24px target, and is reached by keyboard **after Allow and Deny** at 180, 208 and 264px; pressing it shows the check for 1s and announces "Copied" once, with no change in the well's height. **The clipboard is proved by reading it**, in E2E: pressing the glyph, and separately selecting the well's text across a continuation line and copying, each leave the original string on the clipboard, byte for byte (`navigator.clipboard.readText()` with the permission granted to the test context). The mockup's `copy-ok` figure compares DOM text content only and is not that proof.
- **Minimum identity.** A consequential card's where-line always carries the **desktop and the host** ("Claude wants to run · api-server · this PC") and wraps by phrase; it never drops one. The repository and path are in the details popover (`Alt+Enter`, 5.1).

Safety: `Enter`, click on the card body → open, **never approve**. Option buttons are inert for 400ms after a card appears or moves under the pointer. Result states: pending (both disabled), ok (card leaves), failed (inline error, re-enabled), replaced. Tests: replacement, remount, double click, late failure.

**Requests that already have a dialog.** `App.svelte:890–905` mounts `AuthDialog` whenever `authPromptStore.credential` is set and `ConfirmReplaceServerDialog` whenever `serverReplacePromptStore.pending` is non-empty. Both are `aria-modal` with a focus trap (`AuthDialog.svelte:39`, `ConfirmReplaceServerDialog.svelte:87–88`), so a card behind one cannot be reached by pointer or keyboard. **The dialog is the only place either request is answered.** The card reports; it never offers a second answer surface.

| Request | Dialog | Card while the dialog is up | Card when the dialog is not up |
|---|---|---|---|
| Credential | the existing modal `AuthDialog`, unchanged | status only: "Authentication dialog open". No button (it could not be pressed) | does not occur: the dialog stays until answered or cancelled |
| Replace server | the existing dialog (it already lists the **whole queue** and answers each on its own request id, `answerOne`, `server-replace-prompt.svelte.ts:125`), plus **Decide later** with the time left beside it: "Decide later · keeps the older server in 38s" | status only: "Dialog open" and the time left | the time left ("Keeps the older server in 38s") and **Show dialog**, which reopens it |

- **Decide later and `Esc` both close the dialog without refusing.** Today `Escape` calls `onDismiss` → `dismissAll` (`ConfirmReplaceServerDialog.svelte:59`), a refusal for every host asked; beside a button called "Decide later" that would be read as "not now" and would instead keep every older server. Refusing is the explicit **Keep older** button, in the dialog.
- **Decide later says how much later.** The question still expires in under a minute. The same countdown the card shows sits beside the button in the dialog, in regular weight and `--text-muted` (it is information beside a button, not a second button), so nobody presses it expecting an open-ended deferral.
- **Nothing else changes about the question.** It stays in `pending` with its countdown. The backend gives up on an unanswered question after its timeout (60s, `DEFAULT_TIMEOUT_MS`, `server-replace-prompt.svelte.ts:61`) and sends `auth:confirm-expired`; `serverReplacePromptStore.expire` (178) removes it and sets `expiredNotice`, as today. The card then leaves Needs you and the existing notice takes its place in To review: "staging kept its older server · **Replace now**" (`connection:replaceServer`, which exists). So putting a question off costs at most the rest of a minute and the way back is one click.
- State: one boolean in the store, `dialogOpen`, set true when a question arrives while it is false-and-empty, false on Decide later / Esc, true on Show dialog. `App.svelte` mounts the dialog on `pending.length > 0 && dialogOpen`. There is no `presented: 'dialog' | 'inbox'` and no second answer path; v4's hand-off bought under a minute of card buttons for most of the mount-condition changes.
- A **new** question arriving while the dialog is put off reopens it (the user has not seen that one).
- **Two hosts:** the replace dialog lists both and each has its own card. Credentials are one at a time today (the store holds one, and a second `auth:required` overwrites it); with B7 they queue, the dialog shows the head, every queued request has a status card, and answering advances to the next.
- **Both kinds at once:** the credential dialog shows first; the replace dialog is not mounted while a credential dialog is. Its countdown keeps running and its card says "Dialog open · waiting behind the password dialog".
- **Focus return:** `focus-trap.ts` does not restore focus today. On close (answer, cancel, Decide later, Esc, expiry) focus goes to the element that had it when the dialog opened if it is still in the document; else the rail row for that request's host; else the terminal input. New, in `focus-trap.ts`.
- Touched: `App.svelte` (mount condition), `ConfirmReplaceServerDialog.svelte` (Decide later; Esc), `server-replace-prompt.svelte.ts` (`dialogOpen`), `focus-trap.ts`. `auth-prompts.svelte.ts` changes only for B7's queue.
- Rendered in `mockup-states`, "A request that has a dialog", and in `mockup-lenses` (the put-off state).

**Credentials need a host.** `CredentialPrompt` is `{ requestId, prompt }` and the store holds one (`auth-prompts.svelte.ts`). Backend item B7: `auth:required` carries `connectionKey`; the store becomes a request-keyed queue. Until B7 the card cannot name its host and says "A host is asking for a password". Phase 2a is not released to users who have two remote hosts without B7.

### 3.7 Durable records: `lib/stores/rail-marks.svelte.ts`

Owner of returns, seen/settled/snoozed marks, working marks and undo.

**One row per thread, under a key anyone can compute.**

```ts
type ThreadKey = string;   // agent:<attachmentId> | pty:<daemonProcessId> | cmd:<processId>:<executionId> | task:<taskId> | lost:<sessionId> | notice:<kind>:<hostKey>:<daemonInstanceId>
                           // storage key = 'inbox.t.' + ThreadKey. Never minted.
interface ThreadRow {
  desktopId: string; kind: 'agent' | 'task' | 'terminal' | 'lost' | 'unverified' | 'notice'; title: string;
  ownerProcessId: string | null; hostKey: string | null; repo?: string;
  inc: string;                       // the incarnation the current turn belongs to: one execution, process or agent session (table below)
  turn: number;                      // the turn's ordinal inside `inc`, counted by the work's owner. Never by this page
  turnStartedAt?: number;            // display only (ages). Never compared
  workingAt?: number;                // set while turn `turn` is running; cleared in the same write that records its ending
  ret?: {                            // the return of turn `turn`, if it ended unwatched
    outcome: 'finished' | 'failed' | 'exited' | 'lost' | 'unverified'; exit?: number; changed?: number;
    returnedAt: number; seenAt?: number; settledAt?: number; settledWhy?: 'user' | 'watched' | 'gone' | 'superseded';
  };
  past: Array<{ inc: string; turn: number; outcome: string; returnedAt: number; settledAt: number; settledWhy: string }>;  // newest first, at most 5
  snoozedUntil?: number; snoozeEpisode?: string;
  worker?: { key: ThreadKey; inc: string; turn: number };   // task rows only: the worker's own thread and turn, for Open worker. Never compared
  rev: number; by: string;           // revision within the turn, and the writing window
}
type TurnRef = string;               // `${ThreadKey}#${inc}:${turn}` : what Settle, Undo and the grace callback hold
```

**A turn is identified by the work and ordered by a number the work's owner counts.** Every row carries `inc`, the **incarnation** (the one execution, process or agent session its turn belongs to) and `turn`, the turn's ordinal inside that incarnation. v6 counted turns in the page; v7 took the id from the server but ordered two turns by a host timestamp, which is not an order: two turns can share a timestamp, and a clock that steps back would refuse newer work for good. Now nothing is ordered by time. `turnStartedAt` is kept for ages on screen and is never compared.

| Thread | `inc` | `turn` | Who counts it |
|---|---|---|---|
| console command (`cmd:`) | the **server execution id** (already in the key) | always 1: one command is one turn | `sm:exec:started` renames the pending row to it (`execution-actions.svelte.ts:1058`); `sm:get-history` returns it on restore |
| inline PTY, tile (`pty:`) | the **daemon process id** (already in the key) | always 1 | `process:spawned` → `recordInlinePtySession`; the attachment row on restore |
| lost / can't verify (`lost:`) | the lost session id (in the key) | always 1 | the interruption |
| notice (`notice:<kind>:<hostKey>:<daemonInstanceId>`) | the **daemon instance id** the notice is about, now part of the key | always 1 | `SessionServer.InstanceId`, already stamped on session managers and attachment rows. A second notice about a later daemon is a different key, so no ordering between them is needed. A notice that carries no instance id is **not stored** and lives in memory only |
| ACP, Copilot chat (`agent:`) | the journal session id, which is the attachment id in the key | the daemon's `turnOrdinal` | the daemon (**B11**, below) |
| `/claude` chat (`agent:`) | the process id, which is the attachment id in the key | the daemon's `turnOrdinal` | the daemon (**B11**, below) |
| task (`task:`) | **the task's own id**, which never changes | `workerGen · 2²⁰ + workerTurn`, one integer, so B8 keeps one rule. `workerGen` is in the task's payload and goes up by one whenever the task's `workerKey` changes, by assignment or by resume (3.8). **`workerTurn` must be below 2²⁰**: the encoder throws at 2²⁰ and the task thread reads "can't verify", so an overflow fails loudly and can never read as the next worker's turn 0. The worker's own `(inc, turn)` is the row's `worker` field, for Open worker | the task binding (3.8) |

- **Restore recovers `inc` and `turn`; it never mints either.** Commands: from history. PTYs: from the attachment. Chats: from the attach reply. A thread whose current turn is not yet known writes nothing.
- **No durable key, no stored row.** A chat slot before it binds, or a pending command before the server names it, has nothing durable to be keyed by, so it stores nothing. A turn that starts and ends before its thread has a key is seen or not, and leaves no record.
- **Every act names a turn.** `settle(turnRef)`, `undo(turnRef)`, `markSeen(turnRef)` and the agent's 2s grace callback carry the `TurnRef` they were created for and do nothing if the row's `inc` and `turn` are different ones. Undo after a new turn is a no-op, and says so.
- A thread that starts working again: the row is written with the new `turn`, `rev` 1, and the previous `ret` (if any) at the front of `past`, settled with reason `superseded` ("a new turn started"); it shows in Settled today. `past` keeps five.

**Agent turn state belongs to the daemon (backend B11).** The page never works out whether an agent turn is running or finished. It does not count results in a replayed transcript, and it does not read the chat's `isProcessing`. v7 read both, and both are wrong after a reload: `ClaudeChat` clears `isProcessing` on any parsed `result` (`ClaudeChat.svelte:641–651`) and its `assistant` handler never sets it again (551–590), so a replay of turn 1's result followed by turn 2's partial output leaves an idle-looking chat with a turn still running.

One small type, `AgentTurnState` (`BeagleTerm.Core`), one instance per agent session or process, in memory beside the session:

```
stateVersion       goes up by one on every change to the five fields below. Never reset while the session or process lives
turnOrdinal        turns begun, from 0
completedOrdinal   turns ended. turnOrdinal − completedOrdinal is 0 or 1: at most one turn is open
uncertain          true when the open turn's ending cannot be attributed to it (below). It goes with the turn: cleared when the turn ends
errorReported      true when a failure was reported against the open turn and the turn has not ended (Copilot). Cleared when it ends
lastOutcome?       { ordinal, outcome: 'done' | 'failed' | 'cancelled' | 'exited', uncertain? }   the outcome of ONE named turn
private            startPending, earlyResult?, queuedStart          /claude only (below). Never in a snapshot
Begin(uncertain?) → the ordinal it began, or nothing while a turn is open
NoteFailure()      sets errorReported if a turn is open; otherwise nothing
MarkUncertain()    sets uncertain if a turn is open; otherwise nothing
End(outcome?) → the ordinal it ended, or nothing if no turn was open. The stored outcome is 'failed' when errorReported was set, and carries the turn's uncertain
Snapshot() → { stateVersion, turnOrdinal, completedOrdinal, uncertain, errorReported, lastOutcome? }
```

- **The lock guards fields and nothing else. No I/O happens under it, ever.** It is held for a few assignments, and for queuing the notification that reports them. `Snapshot()` reads fields. v10 held the lock across the `/claude` stdin write, and both developer reviewers traced the deadlock: `WriteInput` is a synchronous write and flush with no timeout (`ManagedProcess.cs:409–434`, on `PipeProcessConnection.cs:190`); the one stdout read loop (743–779) would wait for the lock in `End`; stdout fills; the child blocks on its own write and never reads stdin. Every attach and list snapshot would wait behind it too, and `sm.listProcesses` is what restore asks first. That is withdrawn.
- **Queued under the lock, written outside it.** A change and the *enqueuing* of its notification happen in one hold, so one agent's messages leave in `stateVersion` order; the socket write happens later, on an ordered chain. ACP and Copilot already have that chain (`AgentSurface.Send`, `_sendChains`, 60–105: it exists because `ServerClient`'s write lock is not FIFO). **`/claude` gets one of the same shape: one outbound chain per process for `process.turn`**, a link appended under the state lock from either thread (the input handler, the read loop) and run outside it, dropped when the process is removed.
- **`stateVersion` goes up on:** a begin, an end, `uncertain` being set, `errorReported` being set. This number is the only thing the page orders messages by (below).
- **`Begin` while a turn is open begins nothing**: no change, no version, no announcement. It is not a refusal.
- **An outcome is stored with the ordinal it belongs to**, so a new turn never inherits the previous one's failure. `End` with no open turn changes nothing.
- **Two rules that outrank the count.** *Nothing the rail counts may stop a prompt reaching the agent.* Stop waits 5s and then settles the turn locally and re-enables the composer (`AiChat.svelte:272–312`, `STOP_CONFIRM_MS`) while the daemon's turn is still open, and today the next prompt is written to stdin unconditionally (`ProcessRpcHandler.cs:709–760`); it still is. *Nothing the rail counts may report work finished on a guess.* v10 let the earlier prompt's result end the turn that the later prompt had joined, so the later work read "finished" while the agent was still doing it. v11 says **can't verify** there instead (the `/claude` table below). ACP's own refusal of a second prompt (`AcpService.cs:456`) is the product's behaviour today, is not something B11 adds, and stays.

| Agent | A turn begins | A turn ends | Outcome the daemon knows |
|---|---|---|---|
| **ACP** | `AcpService.StartTurn`, on the successful `CompareExchange` (`Core/Acp/AcpService.cs:456`), before `RunTurnAsync` is started | `RunTurnAsync`, in the statement that clears `TurnInFlight` (484), which is **before** the failure is reported and `SessionIdle` is raised (488–489). **`End` and the raising of `SessionIdle` are one hold of the state lock, and the idle carries the snapshot `End` produced.** The handler only records and appends a link to the session's chain (`AgentSurface.Send`), so nothing waits on a socket under the lock. A `StartTurn` admitted the instant the flag clears takes the lock for its `Begin` after that hold, so its `turnBegan` is queued behind the idle. Raised outside the hold, as v10 left it, the `turnBegan` could be queued first and the page would drop the idle as older, losing that turn's return | `failed` when `session/prompt` threw: the `failure` local is in hand in the same function, so it is passed straight to `End`. That is ACP's error-then-end path, and it is one function, so it needs no pending slot. `ReportFailure` has only one other caller, the initial prompt that never started (407), where no turn began. `done` otherwise. The prompt reply's stop reason is discarded today and was not looked at |
| **Copilot** | **at the two send sites, when no turn is open**: the initial prompt (`CopilotRpcHandler.cs:322`) and `copilot.send` when no input request is pending (573). A send while a turn is open begins nothing. **A delta does not begin a turn.** The handler raises `TurnInFlight` on any delta (866) and that flag keeps doing what it does today (`busy`); the ordinal does not follow it, because a stray delta after an idle would begin a turn that nothing ends | a send that threw (330, 581) and `SessionIdleEvent` (921) | `failed` at 330 and 581. **`SessionErrorEvent` (931–942) calls `NoteFailure()`**: the handler's own comment calls it "a turn-level error; the session itself is still usable". **`errorReported` is in the snapshot and bumps the version**, so the row can say so (3.2). `SessionIdleEvent` then calls `End('done')`, and the stored outcome is `failed`. **If no idle follows the error, the turn stays open**: the row reads "error reported · still open" and then stalls. No mechanism ends it. That the SDK always sends the idle is its contract and was not verified |
| **`/claude`** | `process.input { turnStart: true }` on a pipes process, by the table below | a `result` line in the process's output (below). The process exiting ends the open turn | from the result line where it says; `exited` on exit |

**`/claude`: the daemon recognises the end of a turn itself.** `/claude` is a pipes process, and the daemon does not read its protocol today.

- **The read loop is chunked, not line-framed.** `ManagedProcess.ReadOutputAsync` reads up to 32 KB at a time (`ManagedProcess.cs:743–779`) and hands each chunk, as read, to the ring (`_pump.Append`, 774), to the transcript (`AppendBase64`, 778) and then to delivery (`DeliverAsync`, 779). Nothing assembles lines. A result line can straddle two reads, or share one read with other lines.
- So B11 adds a **line assembler**:
  - **Pipes mode only.** A PTY process never constructs one.
  - **It runs in the read loop after `_pump.Append` returns, outside the ring's lock**, on the loop's own buffer. `Append` takes `_lock` for the ring and the screen (`PtyOutputPump.cs:460–477`); parsing JSON under it would stall attach and delivery. `Append` returns the ring sequence of the chunk it stored (it is `void` today; the ring already numbers chunks, `DetachOutputRing.NewestSeq`, 197).
  - It scans the chunk for `0x0A` and keeps the unterminated tail for the next chunk. The protocol is JSON Lines (the page's own parser splits on `\n`, `utils/claude-pty.ts:160–163`). A raw `0x0A` cannot occur inside a JSON string, and no UTF-8 continuation byte is `0x0A`, so the scan is safe on raw bytes.
  - Each complete line has **one trailing `\r` removed** (a CLI on Windows, or one writing through a pipe that translates, ends lines with CRLF), is started at its first `{`, and parsed. A line that is not a JSON object is ignored. A line whose top-level `type` is the string `"result"` ends the open turn. The test is the parsed top-level field, never a substring: a tool's output can contain the text `"type":"result"` inside a nested value.
  - The outcome is `done` when the line says success and `failed` when it says it is an error; if neither field is recognised the outcome is left unset. The field names (`subtype`, `is_error`) were **not verified**: the page reads only cost and usage from a result today (`utils/claude-messages.ts:189–193, 304–309`).
  - A result with no open turn is ignored. A replayed transcript is never read for this: the assembler only sees bytes as the process writes them.
  - **Overflow.** The tail is capped at 4 MB. If one line exceeds it the assembler cannot say whether that line was a result. It marks the open turn **`uncertain`** (a new `stateVersion`, reported at once in a `process.turn`) and discards bytes up to the next newline. Nothing else changes: the turn ends on the next result, as uncertain.
- **The completion carries where its output ends.** When a result line ends the turn, the daemon sends `process.turn { processId, stateVersion, turnOrdinal, completedOrdinal, uncertain, errorReported, lastOutcome?, outputSeq }` to the process's holder. **`outputSeq` is the ring sequence of the chunk that held the end of the result line** (the newline), which the assembler has from `Append`'s return value. The state is updated at once and is the same whether or not anyone is attached; with no holder nothing is sent, and the next attach reports it.

**A completion is authoritative when it arrives. It is measurable only when its output is on screen.** These are two facts and v8 treated them as one. In `ManagedProcess.cs:774–779` the chunk is appended, then delivered: a `process.turn` sent from the assembler leaves the daemon **before** the frame that carries the result line. The page would have measured the previous message's end under a status that still said "thinking".

- **Authoritative, at once.** `agentTurns.apply` (below) takes the completion when it arrives. The row's state, the Working count and the spinner correction do not wait for anything.
- **Measured, after the output.** The watched measurement (3.1) for a `/claude` turn runs once **the chat has consumed output through `outputSeq` and laid it out**:

  | Hop | Does a pipes output frame carry a sequence today? | change |
  |---|---|---|
  | daemon, frame | **No.** `OutputNotificationFrame` writes exactly `{ processId, data }`: a fixed prefix ending in `"data":"` and the suffix `"}}` (`OutputNotificationFrame.cs:31–53`). The pump knows the sequence of the last chunk in each coalesced run (`TryPeekRun`'s `lastSeq`, `DetachOutputRing.cs:405–414`; `PtyOutputPump.cs:609–614`) and uses it only for its own watermark | in pipes mode the frame's suffix becomes `","seq":<lastSeq>}}`. `FrameLength` grows by the digits. A PTY frame is unchanged (its ring is consumed, a sequence means nothing to a screen), and so is the drop marker, which has none. `OutputNotificationFrameGoldenTests` gains the pipes case |
  | GUI relay | nothing to add. Both paths forward the object whole: the fast path writes every property of the daemon's params (`MessageSender.BuildObjectFrame`, `MessageSender.cs:101–102`), the slow path round-trips the raw text (`BridgeNotificationRouter.cs:261–274`) | `process.turn` joins `ProcessHandler`'s notification map (`ProcessHandler.cs:38–50`) as `process:turn` |
  | page, store | `process.svelte.ts:615–643` decodes `payload.data` and calls each listener with the bytes | `ProcessOutputPayload` gains `seq?`. The listener is called with `(bytes, seq)`; early output buffered before a listener exists keeps its `seq`. After the listeners return, the store records `consumedSeq(processId)` |
  | page, chat | `ClaudeChat.svelte:714` subscribes with `onOutput` and parses synchronously | unchanged. Its parser has handled the result line by the time the callback returns, because the line's last byte is in that frame |

  - `whenRendered(processId, outputSeq)` resolves when `consumedSeq ≥ outputSeq`, then after `tick()` and one animation frame. The same sequences come back on an attach replay (a pipes ring is replayed from the top with its own numbering), so a completion that arrives **during** a replay waits for the replay to reach it.
  - **The wait is bounded: 2s, the agent's existing grace.** If the bound is reached, **or the document or the chat's layer is hidden, or nothing is subscribed to the process**, the turn is **not watched** and gives one return. Those three are decided at once, with no wait: a hidden document runs no animation frames, so a wait there would only ever end on the bound. Measurement never delays or changes the authoritative state.
- **ACP and Copilot need no watermark: the turn's end travels on the same ordered stream as its content.**
  - Daemon: every `acp.*` and `copilot.*` notification for one session goes through `AgentSurface.SendGated` onto **one outbound chain per session** (`AgentSurface.cs:60–66, 89–107`), fed by a single drainer (160–188). `acp.delta` and `acp.idle` are both sent that way (`AcpRpcHandler.cs:79–84`), as is everything Copilot sends (`CopilotRpcHandler.cs:962–963`).
  - ACP producer: the connection dispatches notifications on its read loop (`AcpConnection.cs:18, 345`) before it reads the response that resolves `session/prompt` (367); idle is raised from the continuation of that response (`AcpService.cs:468–489`). Every update the agent wrote before its response has been handed to the chain before idle is.
  - Copilot producer: content and `SessionIdleEvent` arrive on one SDK callback. That the SDK raises idle after the turn's last content was **not verified**; it is the SDK's contract.
  - GUI: the bridge raises notifications from its read loop (`SessionBridge.cs:599`) and both forwarders send synchronously inside that handler (`RemoteAcpChannel.cs:63–82`, `AiChatMessageHandler.cs:496–511`); the socket has one writer.
  - So when `acp:idle` or `copilot:idle` is handled, the page has already handled that turn's content. The measurement runs after `tick()` and one animation frame, under the same bound and the same hidden rule.

**Where the state travels.** Every message below carries the whole state (`stateVersion`, `turnOrdinal`, `completedOrdinal`, `uncertain`, `errorReported`, `lastOutcome?`); nothing else does.

| Message | Kind | Notes |
|---|---|---|
| **`acp.turnBegan`, `copilot.turnBegan`** (new), and `process.turn` when a `/claude` turn begins | **began** | The one way a beginning is announced, for every turn, whoever started it. The replies and the create order are unchanged from today. ACP and Copilot send it through `SendGated`, so it follows `*.created` and precedes the turn's content |
| a completion: `acp.idle`, `copilot.idle`, `process.turn` | **ended** | `process.turn` also carries `outputSeq`. An idle that ended no turn carries the state as it stands, with the version it already had, and is dropped by the page as nothing new: ACP raises `SessionIdle` after a resumed load too (`AcpService.cs:402`, "no turn ended") |
| a notification that only sets a flag: `process.turn` for `uncertain`, **`copilot.error`** for `errorReported` (it is what `SessionErrorEvent` already sends, `CopilotRpcHandler.cs:931–942`, and it gains the state) | **ended** | it creates no mark, which is all the kind decides |
| an attach: `acp.attached` (the daemon's at `AcpRpcHandler.cs:567` and `LocalAcpChannel`'s at 183–190), `copilot.attached` | **snapshot** | sent after the replay |
| the `process.attach` reply | **snapshot** | sent **before** the replay: `ProcessRpcHandler` claims, replies, then replays (`ProcessRpcHandler.cs:1056–1098`). The page applies the state when the reply arrives and corrects the chat's spinner when the matching `process:replayed` marker arrives (B9, below) |
| a list: `acp.list`, `copilot.list`, `sm.listProcesses` rows for pipes processes | **snapshot** | |

- `acp.turnBegan`, `copilot.turnBegan` and the idles are journalled like every other session notification, so an attach replays them. They arrive before the attach's snapshot and are older than it; the rule below holds them and then drops them.
- **A snapshot cannot overtake its own notification.** Both are produced under the state lock, queued in that order, and leave on the one wire to the GUI, so a snapshot that contains a change is always behind the message that announced it. The version rule does not depend on this; the watched measurement benefits from it (the live `ended` is what gets measured).
- A conversation recovered from a previous daemon's transcript reports **no** turn state: its agent is gone. A turn that was running when the daemon died is the existing `daemon-restarted` interruption, and a resumed conversation is a new incarnation (re-keying, below).
- The GUI's no-bridge Copilot fallback (`_copilotService`, `AiChatMessageHandler.cs:661`) has no `AgentTurnState` and reports none. Its chats are shown, and their turns are not tracked; that path is the degraded one already.

**The wire path of a turn start.** Only `/claude` changes.

| Hop | `/claude` | ACP, Copilot |
|---|---|---|
| **page sends** | `processStore.sendInput(processId, data, sessionManagerId, { turnStart: true })`. The option adds `turnStart` to the payload. `sendInput` also **mints a correlation id, sends it and returns it** (`process.svelte.ts:482–490`; it sends none today); the refusal path below needs it. The two turn-starting writes are the initial prompt after `init` (`ClaudeChat.svelte:546`) and `handleSendMessage` (1076) | unchanged: `acp:input` (`AcpChat.svelte:780`), `copilot:input` (`CopilotChat.svelte:774`). The daemon already knows these are prompts |
| **never marked** | everything else `sendResponse` (472) writes: a permission answer (493), a question answer (507, 609), the interrupt (519), a control-error reply (620) | permission answers and aborts are other messages; a Copilot question answer is told apart by the daemon (`CopilotRpcHandler.cs:564–568`) |
| **GUI relay** | `ProcessHandler.HandleProcessInputAsync` (250–280). Line 276 rebuilds `{ processId, data }`, which drops any other field: it forwards `turnStart` when the payload has it. Line 279 passes the refusal's `code` and holder the way the attach path already does (477–483); it passes neither today | unchanged |
| **daemon** | `ProcessRpcHandler.HandleProcessInput` (709–760). The existing checks are unchanged (unknown process, foreign holder, 720–734). Then, for a pipes process with `turnStart`, the three steps of the `/claude` table below: mark the start pending under the lock, **write outside the lock**, commit under the lock. Without `turnStart`, and on a PTY process, the state lock is not taken at all | `Begin` at the sites in the table above, with `turnBegan` queued in the same hold |

**`/claude`: a turn start, an overlapping one, and a result. One table.** Requests for one process run on one ordering chain (`DispatchOrdering.cs:113, 207–211`), so at most one `turnStart` write is in flight per process and each private field is a single value.

| Event | Under the state lock (no I/O) |
|---|---|
| a `turnStart` arrives | `startPending = true`; remember `overlapped` = a turn is open now. Unlock |
| | **`WriteInput`, outside the lock** |
| the write returned, and the turn that was open is still open | clear `startPending`; **`queuedStart = true`. Nothing is announced**: the prompt is with the agent, and the open turn is not the new prompt's turn |
| the write returned, and no turn is open | clear `startPending`; `Begin(uncertain: overlapped)`. If an `earlyResult` was recorded, `End` with it in the same hold. `began`, then `ended`, queued in that order |
| the write threw **before any byte was handed to the pipe** (the exited check and the base64 parse, 413–421) | clear `startPending` and `earlyResult`. Nothing began. The chat is told (below) |
| the write threw **from the write or the flush** (432–433) | some bytes may have reached the agent. **It is never retried.** Clear `startPending`. If the process has exited, nothing begins (its exit ends whatever was open). Otherwise: a turn open → `MarkUncertain()`; none open → `Begin(uncertain: true)`. The chat is told "may not have been sent": the refusal carries the code `delivery-uncertain`, passed on at `ProcessHandler.cs:279` like the other codes |
| a `result` line, a turn is open | `End(outcome)`. Then, if `queuedStart`: clear it and **`Begin(uncertain: true)`**. `ended`, then `began`, queued in that order |
| a `result` line, no turn open, `startPending` set | record `earlyResult { outcome, outputSeq }` (the first one only). The write is still in flight; the row above it uses it |
| a `result` line otherwise | ignored |
| a line over the assembler's cap (below) | a turn open → `MarkUncertain()`; otherwise nothing |
| the process exits | `End('exited')` on the open turn; the private fields are cleared. A writer blocked on its stdin is released by the pipe closing and lands in the "threw from the write" row, which begins nothing |

- **Why an overlapping prompt's turn is uncertain.** The CLI was given prompt B while it was still on A. It may answer A and then B, or fold B into A's answer, or drop it; the stream does not say which result belongs to which message, and the CLI's handling of queued input was not verified. So the daemon counts what it can prove (a result arrived, a prompt was accepted) and says so about the rest: **A ends on the next result; B begins then, marked `uncertain`.** If a further result arrives it ends B with `uncertain` kept on the outcome. If none arrives, B stays open and uncertain. Nothing here guesses, and nothing here delays or drops B.
- **`uncertain` is in the daemon's state**, so an attach, a list and a reload all show it. It cannot turn back into certainty by reloading.
- **How certainty returns.** When the uncertain turn ends (a result, or the process exiting), no turn is open, and the next `turnStart` begins a clean, certain one. If the CLI folded two prompts into one result, the uncertain turn never ends by itself; the next prompt then queues behind it and the chat stays "can't verify" one result behind until the process is restarted. That is the honest reading of a stream that lost count, it is stated here as the limit, and Open is always one click away.
- **Overflow uses the same flag.** v10 had a separate `unknown` state for an over-long line, with its own rule that the next `turnStart` reset the count; that rule could report the next prompt finished on the earlier turn's result, which is the guess this round removes. An over-long line now marks the open turn `uncertain` and nothing else. One flag, one display.
- **What stays blocked while a write is blocked, and it is not B11's doing.** `process.input`, `process.attach` and `process.kill` for one process share that process's ordering chain, so today an attach or a kill request for a chat whose stdin write is blocked waits behind the write. B11 does not add to this and does not fix it. What B11 must not do is block anything *else*: `sm.listProcesses` (the manager's chain) and every other process answer at once, because a snapshot only reads fields.

**A refused input is shown in the chat that sent it.** B11 adds no refusal. Three exist today, and the chat shows none of them:

| Refusal today | Where | What the page gets |
|---|---|---|
| the process has exited | `ManagedProcess.cs:414`, answered as an internal error (`ProcessRpcHandler.cs:748–753`) | `process:error` with `processId` (`ProcessHandler.cs:279`), no code, no correlation id |
| another window holds the process | `OwnershipGuard.RefuseIfForeignAsync` (`ProcessRpcHandler.cs:731`), with `holderClientId` | the same; the holder is dropped at 279 |
| the GUI could not route it | `ProcessHandler.cs:136` (`unknown-session-manager`), 149 (`not-connected`) | `process:error` with a code and **no** `processId`, by design (100–109) |

- What the chat does with them today: `AiChat.sendMessage` has already cleared the composer, appended the message and raised the spinner (`AiChat.svelte:335–353`); `ClaudeChat.sendResponse` returns true whenever a process id exists (472–477). The spawn handler returns once a process is bound (1024–1026). The attach handler returns for a chat that was spawned here (974); **for a restored chat it takes an uncorrelated error naming its process as a failed reattach** and says "Could not reattach" (973–1018). The store acts only on `held-elsewhere` (`process.svelte.ts:653–668`). So the prompt vanishes and the chat keeps thinking.
- **The smallest change that fixes it:**
  1. `sendInput` carries a correlation id (above). `ProcessHandler.Scope` already echoes a request's correlation id on every `process:error` (108), so nothing else is needed for routing. It is needed and not merely tidy: the GUI's own two refusals name no process, and the correlation id is what makes the restored chat's attach handler ignore an input refusal (its first test, 978–981).
  2. `ProcessHandler.cs:279` passes `code` (`held-elsewhere`, `not-found`) and the holder, as 477–483 does. With `held-elsewhere` and a process id, the store's existing handler raises the pane's "held elsewhere" marker with its takeover.
  3. `ClaudeChat` gains one `process:error` handler. It keeps the correlation id and text of its **last prompt**, and the ids of its last eight other inputs. An error carrying one of those ids is this chat's; nothing else is. Another desktop's chat never held the id, so it is unaffected, and so is this chat for anyone else's error.
- **What the chat then does, in one flush:**
  - a system line with the reason, worded from the code and the process's own state, never from the daemon's text: "Not sent. This chat is attached in another window." / "Not sent. Claude is no longer running in this chat." / "Not sent. Not connected to *host*." / "Not sent. Claude did not take the message." /, for a write that failed part-way, "May not have been sent. Open the transcript to check before sending it again." (the prompt is put back the same way; the turn is `uncertain`). The mockup draws the line once;
  - for a prompt: the optimistic user message is removed and its text goes **back into the composer**. If the user has already typed something new, the composer is left alone and the unsent message stays in the transcript above the "Not sent" line; what someone is typing is never overwritten;
  - for a permission or question answer: the existing "was not sent" line (`noteUndelivered`, 481–488);
  - **`isProcessing` is set from `agentTurns.stateOf(key)?.running`, false when there is no state**. The spinner then says what the daemon says, and a prompt refused while an earlier turn is still running leaves the chat working, correctly.
- Nothing is announced by the daemon for a refused input, so no mark is written and no ordinal moves.

**One reader on the page, and one rule: `lib/stores/agent-turns.svelte.ts`.** It holds, per agent attachment id, the last state the daemon reported. v9 had two calls, a `hydrate` that never emitted and a `report` that did, a max-merge, an arrival-ordered queue and once-per-ordinal event bookkeeping. Two reviewers found the seams between them (a repeated snapshot that swallowed a completion; `unknown` changing inside an ordinal; a reconnect snapshot against a working mark). v10 has one call.

```ts
type Kind = 'snapshot' | 'began' | 'ended';
agentTurns.apply(key, kind, state | null)   // every message in the table above. null: the daemon gave no state (snapshot only)
agentTurns.created(key)                     // this page created the session or process: a snapshot of zeros at version 0
agentTurns.invalidate(key)                  // the connection dropped: nothing is held any more, and the key has no baseline
agentTurns.forget(key)                      // the chat was closed, or its attachment forgotten or re-keyed
agentTurns.stateOf(key): { turnOrdinal, completedOrdinal, running, uncertain, errorReported, lastOutcome? } | undefined
```

`apply` does these, in order, and nothing else:

1. **Baseline.** A key has no baseline until a `snapshot` is applied to it. Before that, a `began` or `ended` is not applied: it is kept as the key's **one pending record**, replacing the one already there if its version is higher. At most 32 keys have a pending record, the oldest evicted, which is how `earlyOutput` is bounded (`process.svelte.ts:160–175`); `forget` drops it. When the snapshot comes, the pending record is applied after it by the steps below, where it is nearly always dropped as older.
2. **Version.** The message is applied only if its `stateVersion` is **greater** than the held one. Otherwise it is dropped. The held state is then replaced whole. There is no merge: a stale snapshot, a snapshot taken before an overflow, a repeated idle and a late `began` are all simply older.
3. **Marks.** If the kind is `began` and the state shows a turn running, the thread's working mark is set at `turnOrdinal` (created, or moved up from an earlier turn). **Nothing else ever creates a mark. A snapshot never does.**
4. **Reconcile.** If the message advanced `turnOrdinal` or `completedOrdinal`, or it is the first state after a baseline, the thread's **existing** row is reconciled against the new state by the table under "Restore" below. That one function is the only place an agent's return is filed, for a live ending and for a snapshot alike. It waits for the marks to be hydrated (barrier 1) and then runs against whatever state is held, so its result does not depend on which arrived first.
5. A `null` snapshot makes the thread `unresolved` (reconcile, below). `uncertain` and `errorReported` are read by the row (3.2); they change no mark.

- **What counts as a snapshot, and what does not.** `*.attached`, the `process.attach` reply and a list row are snapshots. `created` is one for a session or process this page made: it has begun no turns, and that is a fact. **The `*.created` an attach synthesizes is not one.** The daemon sends it on every attach, before the replay (`AgentSurface.cs:264–269`), and the chats bind creates and attaches in one handler, told apart only by whether there is an attach target (`AcpChat.svelte:323–361`, `attachSessionId`). A zero baseline there would turn every replayed `turnBegan` into a live beginning with a mark. So: `created(key)` is called only when the chat has no attach target; an attach's baseline is its `*.attached` and nothing earlier.
- **The measurement belongs to a live ending, and it names its turn.** When an `ended` is applied, the state is replaced at once and the return for that ordinal is **pending a measurement**: one record per key holding the `TurnRef` (`key`, `inc`, `turn`), resolved by `whenRendered` within its 2s bound (3.1). When it resolves it re-reads the row and files the return **only if the row is still that `TurnRef` with no `ret`**. If a `began` for the next ordinal moved the row meanwhile, it does nothing: the older turn's return would have been superseded on arrival anyway (3.3). A snapshot at the same version during the wait is dropped as not newer; marks that hydrate during the wait are simply what the re-read sees. Where no measurement is pending or captured for an ordinal (the ending was learned from a snapshot), the turn was not watched.
- **A turn whose beginning this page never applied files nothing.** A page that loads while a turn is running, with no stored mark for the thread, lists it in Working from `stateOf().running` and writes no mark; its ending then has no mark to reconcile. That is the price of "a snapshot never creates a mark", and it is the right side to err on: the alternative is the history import two reviews found. A turn with a stored working mark is unaffected, and that is every turn this user started from a page that was open.
- **`invalidate` on disconnect, `forget` on close.** After `invalidate`, `stateOf` is `undefined` and the key has no baseline, so live messages are held until the next attach or list reply. A cached "running" is never left standing as the daemon's answer.
- The chat's own spinner is corrected from the same state (`isProcessing = running`) once the replay has ended: on `*.attached` for ACP and Copilot, which already do this from `busy`; on the matching `process:replayed` for `/claude`, which gains it.

| Case | What happens |
|---|---|
| **a `/claude` CLI answers at once** | the begin and the completion are queued in version order under the state lock and arrive in that order: the mark is set, then reconciled. Were they ever to arrive reversed, the late `began` would be dropped as older and the turn would file nothing; the daemon test asserts the order so that this stays a non-case |
| **a prompt is sent while a turn is open** (after a locally settled Stop) | written to stdin; nothing is announced yet. The next result ends the open turn and begins the next ordinal `uncertain`: the mark moves to it and the row reads "can't verify". It is never shown finished on that result |
| **the input is refused** (exited, held elsewhere, not routed) | nothing is announced. The chat says so and gives the prompt back (above) |
| **the connection drops after the send** | `invalidate` runs. The next attach is a snapshot; a working mark already stored is reconciled against it |
| **a snapshot arrives that already contains a completion, then the live idle** | on one wire this order cannot happen (above). Across a reconnect it can: the snapshot is applied and reconcile files the return; the idle has the same version and is dropped. In the other order the idle is applied and the snapshot is dropped |
| **a stale "running" snapshot after the completion** | older version; dropped |
| **a snapshot from before an overflow, after `uncertain` was set** | older version; dropped. `uncertain` stands |
| **a result arrives while a `turnStart` write is still blocked** | with a turn open it ends that turn; with none it is kept as `earlyResult` and applied right after the begin. Either way the reader never waits |

- **Host incidents are not stored at all.** "devbox is unreachable" is the connection's live state: it is in To review while the connection is failed and leaves when it is not. Settle hides the current outage in this window, in memory. Nothing durable exists that could hide the next outage, which is the recurrence rule the stored version would have needed.

**One conditional write.** Backend item **B8** (11). `ui:pref:set { key, value, inc, turn, rev, by }` is decided by the stored row, in this order. No timestamp is an input.

| Stored | Incoming | Result |
|---|---|---|
| nothing | anything | **applied** |
| a live row, **same `inc`, same `turn`** | higher `rev`, or equal `rev` and `by` sorts higher | **applied**. Otherwise refused. Writes for one turn are therefore idempotent and revision-ordered |
| a live row, same `inc`, **higher `turn`** | any `rev` | **applied**: a later turn of the same incarnation replaces the row |
| a live row, same `inc`, **lower `turn`** | any `rev` | **refused**: a stale turn |
| a live row, **different `inc`** | anything | **refused, always.** Only `rekey` changes the incarnation a row belongs to |
| a **tombstone**, same `inc`, `turn` at or below the one it deleted | any `rev`, any `by` | **refused, always.** A deleted turn cannot be written back by a higher revision |
| a tombstone, same `inc`, higher `turn` | any `rev` | **applied**: a later turn may recreate the row |
| a tombstone, different `inc` | anything | **refused** |
| a **rekey source** (`movedTo` set) | anything | **refused, always.** The reply names `movedTo`; the client re-targets |

A refusal replies `{ applied: false, current: { value, inc, turn, rev, by, deleted, movedTo? } }`.

| What the rule gives | Case |
|---|---|
| **two windows that both saw one start** | both hold the same `inc` and `turn` from the daemon and both write "working". The first is applied; the second is refused with `current.value` equal to what it sent, **which counts as applied** |
| **a window that missed a start** | it still holds turn 4 and writes "turn 4 returned" after turn 5 began: same `inc`, lower `turn`, refused. It takes `current`, and its toast says the work has moved on |
| **two turns with the same or a decreasing timestamp** | ordered by `turn` alone, so the later one still replaces the earlier |
| a stale settle cannot land | the same refusal |
| a deleted row stays deleted | a window with a higher `rev` for the deleted turn writes after the delete: refused by the tombstone |
| a moved row stays moved | any write to the old key after a rekey is refused and told where the row went |
| retries are safe | the same write sent twice is refused with `current` equal to what was sent; that also covers a retry after a reload minted a new window id |
| two windows, one thread | both compute `inbox.t.agent:<id>`; the first write creates the row, the second is compared against it |

- `rev` is one more than the highest this window has seen for that row **for that `inc` and `turn`**. `by` is a window id minted at page load.
- One write in flight per row; a newer change to the same row waits and coalesces.

**Re-keying is one backend operation, and it is the only way an incarnation is replaced.** An agent's key is its persisted attachment id — the id passed to `recordAgentAttachment` (`agent-attachment.ts:20`): the journal session id for ACP and Copilot, a process id for `/claude`. That id is also the row's `inc`. A **resume** gives the conversation a new attachment id, so its row must follow, and the new conversation's turns start again from 1.

- `ui:pref:rekey { from, to, toInc }`, in one transaction:
  1. **if `to` has no row**, `from`'s row is stored under `to` with **`inc = toInc` and `turn = 0`**, its content untouched. **If `to` already has a row, the destination wins and is not touched at all**: it may already hold the resumed conversation's turn 1, and resetting it to turn 0 would let a stale write back in. Either way `from` becomes a **rekey-source tombstone** (`movedTo = to`), which refuses every later write;
  2. **repeating it is a no-op.** A `from` that is already a rekey source pointing at `to` (a retry after a lost reply) changes nothing and replies with the row under `to`. A `from` that points somewhere else is refused.
- **A re-key touches one row.** v8 also re-stamped every task row that mirrored the worker. A task row now belongs to the task (above), so there is nothing to re-stamp: the task's `workerGen` goes up instead.
- **Turn 0 means "carried over from the previous incarnation".** The resumed conversation's first turn is `(toInc, 1)`: same `inc`, higher `turn`, applied by the ordinary rule. Nothing compares the old conversation's clock with the new one's. A stale window that still holds the old id writes to the old key, which is a rekey source, and is refused there.
- The reply is the row now under `to`.
- It is called in one place: inside `recordAgentAttachment`, after the bind, when its optional `restartOf` is set (`restartChat`, `desktop-overlay.svelte.ts` ~355–370, already passes the replaced id). The same call moves the attention source (`attentionStore.rekeySource`) and, when the replaced id was a task's `workerKey`, the task's `workerKey` and `workerGen` (3.8). It also calls `agentTurns.forget` for the replaced id.
- A restart that fails never binds, so nothing is re-keyed.
- A docked inline PTY needs no re-key at all: `pty:<daemonProcessId>` is the same before and after (2.5).

**Deleting, and listing.**

- `ui:pref:delete { key, inc, turn, rev, by }` leaves a tombstone: `deleted_at` set, value empty, **and the `inc` and `turn` it deleted kept**, which is what lets it refuse that turn and every earlier one, and admit a later one. **Tombstones exist only under the `inbox.` prefix**: `delete` refuses any other key, so today's readers of preferences (`GetUiPreference` / `GetAllUiPreferences`, used by port forwarding, `SmConnectHandler` and watch rules) never meet one. Tombstones are pruned after 7 days at backend start; a window that has been asleep longer than that could write a deleted turn back, and that is the stated limit.
- `ui:pref:list { prefix, afterSeq? }` is answered through `Reply` with the request's ids: `{ prefs: [{ key, value, inc, turn, rev, by, deleted, movedTo, seq }], maxSeq }`.
  - `seq` is an integer column. Every write, delete and rekey sets it to the next value of one counter **inside its own transaction**.
  - The list reads its rows and `maxSeq` in one transaction, as a key range (`key >= @p AND key < @pEnd`, since keys contain `_` and `.`) with `seq > @afterSeq`.
- Two windows do not sync live (B5, later). On window focus the rail lists `inbox.` rows after its last `maxSeq` and takes every row the backend returns: the backend has already decided which write won.

**How many rows.** Almost all churn is `cmd:` rows, one per command that runs 5 seconds or longer. Each costs one write at its start and one at its end; a watched or settled one is then deleted into a 7-day tombstone. A heavy day is a few hundred such commands, so the table holds **low thousands of rows, well under 1 MB**, most of them tombstones waiting to be pruned. Agent, task and PTY threads add tens. A short command writes nothing.

**What is written when.**

| Change | Written | When |
|---|---|---|
| a turn starts on a thread that has a key, and its `inc` and `turn` are known (for an agent: an applied `began`, the only thing that creates an agent's mark) | the row, with that turn, `workingAt` set | at once: one row per turn, and recovery depends on it |
| a turn ends **unwatched** | the row, `ret` set, `workingAt` removed | at once, one write |
| a turn ends **watched** | the row, `workingAt` removed | at once |
| settle, undo, snooze | the row | at once |
| `seenAt` | the row | debounced 500ms |

- **What a reload guarantees:** every acknowledged write, and no more. A turn that starts, ends unwatched and is followed by a reload all before the first acknowledgement leaves no trace; that is the stated limit. **The same limit has a second face:** a row holding turn 1's open return, whose turn 2 `began` write was lost before a reload, is never touched by a snapshot (its `ret` is set), so turn 2's unwatched ending files nothing and turn 1's return stays until it is settled. It is decided, not overlooked: a snapshot never creates or reopens a mark.
- **Pending and failed, shown honestly.** A row has a local `sync: 'saved' | 'pending' | 'failed'`. Pending shows nothing for 2s. Failed (rejected, timed out, disconnected): one line in the rail's fixed rows, "Inbox changes aren't saved yet · Retry" (4.1); the change stays applied locally and is retried on reconnect. `applied: false` is not a failure.

**Restore hydrates. It never emits.** Three operations for terminals; for agents, one function:

| Operation | When | May create a return? |
|---|---|---|
| **transition** | a live end: `turnIndex.onEnded`, a new interruption | yes, if unwatched (3.1) |
| **hydrate** | page load and desktop restore: `railMarks.hydrate(rows)`, `turnIndex.hydrate(liveTurns)`, history replay (`endExecution(…, { hydrating: true })`), agent transcript replay, the pipes replay behind `process:attach` | **never.** A replayed agent notification is older than the attach's snapshot and is dropped by version (above), so a replay cannot begin or end a turn |
| **reconcile** | terminals: once per thread, when **both** barriers below are reached. **Agents and tasks: every time `agentTurns.apply` advances an ordinal** (above), once barrier 1 is reached; barrier 2 for an agent is simply that a state is held | yes, by the table below. It is a function of the stored row and the held state, it writes one named turn, and every write is the B8 conditional write, so running it twice, or in two windows, changes nothing |

**The barriers are results, not places in the code.**

1. **Marks are hydrated**: the first `ui:pref:list { prefix: 'inbox.' }` has been answered. If it fails, nothing reconciles and the save-failed line shows.
2. **The thread's owner has a restoration result.** `lib/stores/restore-results.svelte.ts` holds one per process (and per agent attachment), written by the code that already learns each fact:

```ts
type RestoreResult =
  | { kind: 'history-hydrated'; ended: Map<string /*workKey*/, { exit?: number }>; running: string[] }
  | { kind: 'live-verified';    alive: string[]; exited: string[] }
  | { kind: 'agent-attached' }                                      // a snapshot was applied; the state is in agentTurns.stateOf(attachmentId)
  | { kind: 'unresolved';       reason: 'history-failed' | 'not-connected' | 'unverified' | 'timeout' | 'no-turn-state' }
restoreResults.settle(ownerId, result)     restoreResults.get(ownerId): RestoreResult | undefined
```

| Work | Result comes from | `unresolved` when |
|---|---|---|
| console commands (`cmd:`) | the `sm:get-history` callback in `restoreTranscript` (`desktop-restore.ts` ~1540–1609): on success `history-hydrated`, with every rebuilt execution as ended or running, **after** `completedMeanwhile` has been applied | `!outcome.ok` (today only a `console.warn`), the process never connected, or the request's silence deadline passes |
| inline PTYs and tiles (`pty:`) | the verdicts the restore list already carries (`sm:list-processes` with `verify`; `restore-verdict.ts`) | the verdict is `unverified`, or the daemon restarted (an interruption, reported by the existing path) |
| ACP, Copilot | `acp.attached` / `copilot.attached`, which close the replay **and carry the daemon's turn state**. The handler calls `agentTurns.apply(key, 'snapshot', state)` | the attach fails, the reply carries no turn state (`apply(key, 'snapshot', null)`) |
| `/claude`, running | the `process.attach` reply's **turn state**, applied as a snapshot when the reply arrives. That is **before** the replay (`ProcessRpcHandler.cs:1056–1098`), and the result is settled then: nothing here waits for the transcript. The replay marker (**`process:replayed`**, B9, below) says when the transcript on screen is complete, and is when the chat's spinner is corrected from the kept state; a `gap` in it does not matter here, because nothing is counted from the transcript | the attach fails, the process is unknown to the daemon, the reply carries no turn state, or the attach fails |
| `/claude`, exited | the `process.transcript` reply | the read fails |

| At reconcile, with a result that is not `unresolved` | Outcome |
|---|---|
| **terminals:** the row has `workingAt`, the result says its turn ended, and `ret` is unset | **one** write: `ret` set (outcome from the result, `returnedAt` = now, copy "finished while you were away"), `workingAt` removed |
| **agents and tasks:** the row has `workingAt` at turn `n`, `ret` is unset, and the held state is `{ turnOrdinal: c, completedOrdinal: d }` (for a task, `c` and `d` are the worker's, encoded with the task's `workerGen`) | **1. If `c > n`, turn `n` is superseded:** the row moves to turn `c`, still working, and **turn `n` gets no return**. Newer work has begun; that is what a new turn always does to the previous one (3.3). **2. Then, if `d ≥ c`, one return is filed for turn `c`** (outcome from `lastOutcome` when its ordinal is `c`, with its `uncertain` flag, else "finished"; the watched answer captured for `c` if there is one, else "finished while you were away"). Otherwise the row stays Working at `c`. When both steps apply they are **one** write: the row at turn `c` with `ret` set |
| **agents and tasks:** the row's `ret` is set, open or settled | **nothing.** A settled mark is never reopened, and an open return is not rewritten by a snapshot. A new turn replaces it only through a live `began` |
| **agents and tasks:** there is no row | **nothing, whatever the state says.** A conversation with four finished turns and no mark files nothing. A snapshot never creates a mark |
| **terminals:** the row has `workingAt` and its turn is still running | nothing; its eventual ending is a transition |
| the row has `ret` already | `workingAt` removed if still set; nothing else |
| no row for the thread | **nothing.** History is never imported |

- **For an agent, "idle" is something only the daemon says.** Reconcile reads `agentTurns.stateOf`, which holds what `*.attached`, `*.list` or `sm:list-processes` reported. It never reads the chat's `isProcessing`, and it never looks at the replayed transcript, so a replay with a gap, or one that ends on an older turn's result, changes nothing. If the daemon gave no turn state (the process is unknown to it, the attach failed), the result is `unresolved`.
- **`unresolved` creates nothing and deletes nothing.** The row keeps `workingAt`; the thread is shown apart from verified work (3.2: "Working 4 · 1 can't verify", with Retry on the row, or **Open** when the reason is `no-turn-state`: a retry would ask the same daemon the same question, and only the chat itself shows what the agent is doing); reconcile runs again when a later result arrives. A failed history fetch is **never** read as "idle, so it finished while you were away". This is the runtime rule the single-user simplification does not touch.
- **A completion that arrives during restore** is either folded into the history result (`completedMeanwhile`) or, once the still-running execution is bound, an ordinary live transition. Both write the same turn's `ret` on the same row, so one row results either way.
- **The four orders of "turn 1 ended and turn 2 began while this page was away"**, with a stored working mark at turn 1:
  - attach during turn 2, state `{2, 1}`: the mark moves to 2 with no return for 1; turn 2's ending later files exactly one return;
  - the same with the marks arriving after the state: reconcile waits for barrier 1 and then does the same thing;
  - another reload before turn 2 ends: the stored mark is now at 2, the state is `{2, 1}`, nothing moves;
  - state `{2, 2}`: one write, one return, for turn 2.
- **An agent completion that races the attach and the marks gives one ending.** There is one held state and one row, and reconcile is a function of the two. Whichever of the completion, the snapshot and the marks arrives last triggers it; the write it makes is the same, and the B8 rule makes a repeat a no-op.

**`/claude`: where the replay ends (backend B9).** `ProcessRpcHandler` claims, replies, then replays, and a pipes process replays its whole retained ring; `ClaudeChat.svelte` (~244–262) ends the replay on 1.5s of quiet because "the daemon sends no end-of-replay marker". The marker has to be a **cut in the sequence**, and v5 put it in the wrong place:

- It cannot be written after `ResumeAsync` returns. `ResumeAsync` holds `_deliverGate` only for the screen snapshot, **releases it, and then calls `DeliverAsync`** (`PtyOutputPump.cs` ~401–452). For a pipes process there is no snapshot, so the resume does nothing under the gate at all. `DeliverAsync` drains until nothing more can be taken, including output appended while it drains, and returns early when a send fails; a later `DeliverAsync` then finishes the replay. A marker written after the resume call can precede replayed chunks, follow live ones, or wait forever behind continuous output.
- So:
  1. **Capture the cutoff with the claim.** When an attach claims the pump, under `_lock`, record `replayCutoff = _ring.NewestSeq` and the claim's `_claimEpoch` (the pump already has both; the snapshot path reads them the same way), and set `markerOwed`.
  2. **Bound the run at the cutoff.** The drain does not send one chunk at a time. `TakeNext` calls `_ring.TryPeekRun(afterSeq, MaxCoalescedBytes, …)` (`PtyOutputPump.cs:609–614`), which joins adjacent chunks of one backing page into a single frame and reports the **last** sequence in it (`DetachOutputRing.cs:414–435`). It has no upper bound, so one frame can hold the last replayed chunk **and** chunks produced after the claim, and a marker sent after that frame would land behind live output. `TryPeekRun` gains a `throughSeq` argument: the run stops before the first chunk whose sequence is greater. While `markerOwed`, `TakeNext` passes `replayCutoff`; otherwise `long.MaxValue`, which is today's behaviour.
  3. **Send and commit the marker before any newer chunk is selected.** `TakeNext`, under `_lock`, in this order: if `markerOwed` and nothing at or below `replayCutoff` remains undelivered, the next frame **is** the marker, `process.replayed { processId, watermark: replayCutoff, claimEpoch, gap }`. It goes through `TrySendAsync` like a chunk, and `markerOwed` is cleared in the same locked commit block that advances `_deliveredThroughSeq`. Only the next pass may peek past the cutoff.
  4. **An empty ring, or a cutoff already delivered,** sends the marker on the first pass. For a screen process it goes right after the snapshot frame.
  5. **If eviction has already passed the cutoff** (the ring's oldest sequence is greater than `replayCutoff` while the marker is owed: output overran the ring during the replay), nothing at or below the cutoff is left to send. The marker goes **at once, with `gap: true`**. The frontend ends its replay the same way and knows the transcript it rebuilt has a hole; it does not wait for chunks that no longer exist.
  6. **Claim validation covers the marker's send and its commit.** The marker frame carries the claim epoch it was built for (`PendingSend.ClaimEpoch`, as chunks do). The commit clears `markerOwed` only if `next.ClaimEpoch == _claimEpoch`, the comparison the pipes commit already makes (`PtyOutputPump.cs:556–558`). A marker built for a claim that was replaced while its send was in flight commits nothing, and the new claim still owes its own.
  7. **A failed send stays owed**: `markerOwed` is not cleared, and the next drain builds the marker again.
  8. **A replacement attach** takes a new claim epoch and a new cutoff; the old claim's marker is no longer owed.
- "Before any live output" therefore means **"after the last chunk that existed when the claim was taken, and before any chunk that did not"**, including when the pump would have put both in one frame.
- The attach reply carries `claimEpoch`. The GUI forwards the notification as `process:replayed` (`BridgeNotificationRouter`'s forwarded-method list; `ProcessHandler`). `ClaudeChat` ends its replay on the marker **whose epoch matches its own attach** and ignores any other.
- `REPLAY_QUIET_MS` and the quiet timer are **deleted**. There is no fallback for a daemon without the marker: daemons are deployed with the app.
- Tests (xUnit, Linux tier for the pipes path):
  - an **empty** ring (marker at once);
  - **old and new chunks in the same backing page**: appends before the claim and appends after it, small enough to share a page and be coalesced. The frame before the marker ends exactly at the cutoff chunk, the marker follows, and the newer chunks arrive after it in a separate frame. Without the bound this test fails;
  - **continuous concurrent output** during the replay (the marker arrives after exactly the cutoff chunk, and output keeps flowing after it);
  - **eviction past the cutoff** during the replay (the marker arrives with `gap: true`, once);
  - a **replacement attach** mid-replay (the first claim's marker never completes the second restore, including when the first marker's send was in flight);
  - a **transport failure** on the marker's send (it is sent by the next drain, once);
  - the existing pump contract tests for **both id-spaces** (`session.*` and `process.*`) still pass unchanged: with no marker owed the bound is `long.MaxValue` and run selection is byte-for-byte what it is today.

The required cases:

| Case | What happens |
|---|---|
| finish, then reload at once | the row had `workingAt` from turn start. If the ending's write was acknowledged, hydrate brings `ret` back. If not, reconcile finds `workingAt` + ended and writes the same `ret` |
| two consecutive turns | turn 1's `ret` moves to `past` when turn 2 starts; turn 2's unwatched ending sets `ret` again |
| stale Undo | the toast for turn 1 is still up when turn 2 starts: Undo does nothing and says so |
| **a stale return after a newer turn** | a window still on turn 1 writes its return after turn 2 began elsewhere: same `inc`, lower `turn`, refused |
| **turn 1 done → turn 2 running → reload** | the attach says `turnOrdinal 2, completedOrdinal 1`: a turn is running, so **no return is filed**, whatever the replayed transcript contains. Turn 2's completion then arrives as `process.turn` / `*.idle` for ordinal 2 and files **exactly one** |
| **the same, with the ring evicted past turn 1** (`gap: true`) and **with turn 2's result line split across two reads** | the same outcome: the page counts nothing from the transcript, and the daemon assembles lines, not chunks |
| **a window that never saw turn 2 start** | it learns turn 2's ordinal from the daemon (the completion notification or its next attach), not from a count of its own |
| **two windows discover one thread** | both compute the same key; one row; the second window's first write is compared against the first's |
| **a write racing an incremental list** | the write's `seq` is assigned in its transaction; a list that ran first returns a `maxSeq` below it, and the next list returns the row |
| restore while still working | hydrate puts the turn in the index and emits nothing; reconcile does nothing; it ends later as a transition |
| start a tracked command, close the GUI, it ends, reopen | the row for `cmd:<processId>:<executionId>` has `workingAt`; the history result shows it ended; one write |
| a tracked inline PTY, reload; and one that was docked first | the row is found by `pty:<daemonProcessId>`, which changed neither time |
| history is delayed 10s | nothing reconciles for that process until the result arrives |
| history fails | `unresolved`; no return; `workingAt` stays; a later successful restore reconciles |
| the `/claude` replay pauses for 3s mid-way | nothing: the replay ends on the marker |
| a completion arrives during restore | one row (above) |

**Bounds.**

- One row per thread and at most one open return per thread, so the open set is bounded by threads, not by turns. Agent, task and PTY threads end with their objects.
- `cmd:` threads are one per tracked command and would grow without limit, so: a `cmd:` row whose `ret` is settled is deleted (its line in Settled today comes from an in-memory list for this window, which is why Settled today shows no count and says "Commands: this window only", 3.2), and at most **200 open rows per desktop** are kept.
- **Failures are never summarised.** v6 rolled the overflow into "37 more ended unwatched · 4 failed · Open desktop", which names four failures and gives no way to reach them: the shell's "last command failed" is overwritten by the next command. So when a desktop is at its limit, the **oldest open row that did not fail** gives way to the new one and is counted in one summary row, `inbox.s.<desktopId>`: "37 more finished unwatched on web". Settling the summary clears the count. A failed, lost or can't-verify row always keeps its own row and its own destination. If a desktop ever holds 200 open **failures**, new ones are still filed and the oldest failure is dropped with a line in the notification log; that is a session that has stopped reading its Inbox, and the cap is there for the table, not for the user.
- Rows whose thread is gone and whose `ret` is settled or absent are deleted with their thread.

**Pruning** only when all three hold: marks are hydrated, the owning desktop is attached with a restoration result that is not `unresolved`, and its host is connected. Unavailable is not deleted.

Tests:
- settle three rows, reload → all three stay settled; every case in the table above;
- **persistence (backend, `TempStore.Create()`):** same `inc` and `turn`: an older `rev` refused, equal `rev` resolved by `by` the same way from both sides; same `inc`, **a higher `turn` applied whatever the two rows' timestamps are (equal, and decreasing)**; a lower `turn` refused; a different `inc` refused; **two windows writing the same start** (one applied, one refused-equal and counted as applied); **a window that missed a start** (its write for the old turn refused); a refused write equal to `current` reported as applied by the client; **a higher-`rev` write for a deleted turn refused, an earlier turn refused, and a later turn recreating that row applied**; `rekey` with and without a destination row; **after a rekey the moved row is `(toInc, 0)` and the resumed conversation's turn 1 replaces it; the same rekey sent again changes nothing; a rekey onto a destination already at turn 1 leaves it at turn 1; a task row is untouched by a rekey and is replaced by the first turn under a higher `workerGen`**; **any write to a rekeyed `from`, at any revision and for any turn, refused and told `movedTo`**; `delete` outside `inbox.` refused; the list's `maxSeq` and rows from one transaction; a prefix containing `_`;
- resume keeps the row (one `rekey`); a failed restart keeps the old key; `rekey` moves the attention source;
- detach → reattach; disconnect → reconnect; a rejected write shows the fixed line and Retry clears it; at a desktop's limit the oldest row that did not fail gives way to a summary, and a failed row is never the one removed.

### 3.8 Tasks: where review actually happens

`TaskPanel` today can only say "n file(s) differ from base" (`TaskPanel.svelte:35–37`). v3 sent **Review changes** to the git status panel. That is the wrong scope: `GitStatusWidget.svelte:132–151` shows staged and unstaged working-tree diffs with no base, so a worker that **committed** its work leaves the panel empty, and an untracked file selected there shows nothing.

The task already knows the right scope. `taskStore.diff(taskId)` (`tasks.svelte.ts:241–249`) calls `git:diffSinceBase` with `task.baseRef` and `task.id`; the daemon diffs the **working tree against the merge-base** (`GitStatusService.GetDiffSinceBase`, `GitStatusService.cs:166–179`), so committed and uncommitted work both show, and replies `{ mergeBase, files, stats, truncated }` (`GitRpcHandler.cs:266–273`).

**A task must know its host, and today it does not.** v4 said the task store resolves its owner at restore. It cannot, because nothing saves one:

- `persist()` sends `ownerProcessId: undefined` and a payload with no host (`tasks.svelte.ts:136–149`). `Task.target` holds a `sessionManagerId`, which is minted per connect and means nothing after a reload.
- At restore, an ownerless task takes **the desktop's first process that has a session manager** (`desktop-restore.ts:579–583`). On a desktop with a local shell and a `devbox` shell, a `devbox` task can reopen against the local host.
- `taskStore.bindSession` exists (`tasks.svelte.ts:366–368`) and has **no caller**; the two connect paths re-bind widget panels only (`widgetPanelStore.bindSession`, `desktop-restore.ts:709` and `1046`).
- The worker reference is a block id: `taskStore.setWorker(started.task.id, executionId)` (`Terminal.svelte:759`), and an inline PTY's block id is re-minted on reload (2.5).

This is a defect in today's task feature that review, Projects membership and the task row's host tag would all inherit. It is fixed first, as its own phase (**T0**, section 12), with no rail UI in it.

**The durable binding**, written at creation and resolved at restore:

| Field | Where | Meaning |
|---|---|---|
| `ownerProcessId` | the attachment row's own column (already on the wire: `TaskAttachment.ownerProcessId`) | the desktop process the task was started from. Layout-persisted, so it survives a reload; the same durable half widget panels use |
| `hostKey` | payload | the owner's backend-sent `connectionKey` (`'local'` for this PC). It identifies the **host**, so the task can outlive its owner process |
| `hostLabel` | payload | for "Connect devbox to review" when nothing is connected |
| `workerKey` | payload, replacing `workerId` as the durable field | the worker's durable work key (`pty:<daemonProcessId>`, or `agent:<attachmentId>`), written when the worker binds. `workerId` (a block id) stays in memory only |
| `workerGen` | payload, an integer from 1 | goes up by one in the same write that changes `workerKey`. It is the high part of the task row's `turn` (3.7), so the first turn of a new worker always replaces whatever the previous worker left, and a late write from the previous worker is a stale turn. The task's row is reconciled by the agent rule in 3.7 against its **current** worker's state, with both ordinals encoded this way |
| (a worker that is resumed, or replaced) | the same two fields | a resumed agent worker has a new attachment id: the one `rekey` call in `recordAgentAttachment` (3.7) rewrites `workerKey` and bumps `workerGen`. **Assigning a different worker without a resume does the same two things and calls no re-key**: the task row is keyed by the task, so it has nowhere to move |

- `startFromCwd` gains `ownerProcessId`; its caller already has it (`captureExecutionTarget()`, `Terminal.svelte:738`).
- `taskStore.bindOwner(desktopId, processId, sessionManagerId)` re-points every task owned by that process; it is called beside the two `widgetPanelStore.bindSession` calls. Order of connection no longer matters: each task waits for **its** owner.

**Resolution at restore**, in this order, and nothing else:

| Situation | Result |
|---|---|
| the owner process is on the desktop | bound to **that process's** session manager when it connects. Until then: "Connect devbox to review" |
| the owner process is gone from the desktop | adopted by a process on the same desktop whose session manager has **the same `connectionKey`**; the new owner is persisted. None connected: "Connect devbox to review · New session on devbox" |
| the record has no owner or no `hostKey` | **dropped at restore**, and its attachment row forgotten. Such a record can only have been written before T0; the owner is the only user and has said old data does not matter. The worktree and branch on disk are untouched. There is no "host unknown" state, no chooser and no positional fallback |

**Dismiss says what it leaves.** `dismiss` forgets the attachment only (`tasks.svelte.ts` ~324–330). Its menu item reads "Dismiss task" and its confirmation line says "The worktree and branch are left in place."

Files (phase T0): `stores/tasks.svelte.ts` (model, `persist`, `restore`, `bindOwner`), `stores/desktop-restore.ts` (the resolver at 579–583 loses its first-process fallback; `bindOwner` at 709 and 1046), `components/Terminal.svelte` (~738–759: owner at creation; worker key when the worker binds), `components/TaskPanel.svelte` (the Dismiss wording), `stores/tasks.test.ts`, one Playwright spec.

**Task review needs a file list it can trust: backend B10.** Today `GetDiffSinceBase` runs one `git diff <merge-base>` and parses a byte-capped stream (`GitStatusService.cs` ~166–178):

- `Stats.FilesChanged` is the number of file sections that were parsed before the cap, so "Showing 40 of 212" has no source;
- a file whose header fell after the cap is not in the list at all, so no per-path request can reach it;
- it returns `null` when `merge-base` fails, when the sha is empty **and when `git diff` itself fails**, and `GitRpcHandler.DiffSinceBase` (~266–272) turns every one of those into `mergeBase: null`. "No shared history" and "git failed" are indistinguishable.

B10 replaces the single capped patch with two calls:

| Call | Does | Reply |
|---|---|---|
| `git:changesSinceBase { cwd, base, taskId, pathPrefix? }` | the **inventory**: `git merge-base`, then `git diff --name-status -z <mb>` and `--numstat -z` for tracked changes, and `git ls-files --others --exclude-standard -z` for untracked files. **One reply, no cursor** | `{ result: 'ok', mergeBase, files: [{ path, oldPath?, status: 'A' \| 'M' \| 'D' \| 'R' \| 'T', insertions?, deletions?, binary }], untracked: string[], totals: { files, insertions, deletions, untracked }, listed, complete }` or `{ result: 'no-merge-base' }` or `{ result: 'git-failed', reason }` (an allowlisted reason) |
| `git:diffSinceBase { cwd, base, taskId, path }` (exists; `path` becomes required for review) | the patch for **one** selected path | `{ result: 'ok', hunks, partial: boolean }` or `{ result: 'git-failed', reason }`. `partial` is true when that one patch hit the capture cap |

- **Both requests keep `taskId`.** `taskStore.diff` sends it today (`tasks.svelte.ts:245–249`) and the daemon holds a task-scoped request to the worktree it bound to that task (`GitRpcHandler.cs:349–358`). The inventory is a new method and must carry it too, or it is the one review request that can read another checkout.
- **Why no cursor.** v6 paged the inventory 500 paths at a time. A cursor has to say what it identifies when the worktree changes between two requests, and nothing here needs that question asked. Git's captured output is capped at 8 MB (`GitServiceBase.MaxCapturedOutputBytes`); a `--name-status` line is the path plus a few bytes, so the cap is reached at something like 100,000 changed paths. The inventory is therefore **one bounded collection, not an atomic snapshot**: the three listings run once each and are parsed whole, but they are three git invocations and the worktree can change between them.
- **Joining them, and what a mismatch means.** `--name-status` is the list: it decides which paths exist and their status. `--numstat` is joined to it by path (by the new path for a rename). A path in the list with no numstat line has no counts (`insertions` and `deletions` absent, shown as "–"); a numstat line for a path not in the list is dropped. `totals.files` counts the list, and `totals.insertions` / `deletions` sum only joined lines, so the totals always describe the rows shown. A file that changed between the two commands is at worst a row with stale or missing counts; selecting it reads its patch fresh, and "No longer changed · Refresh" already covers a row that stopped differing. Test: a file modified between the two listings (the test runs them through a seam) yields one row and consistent totals.
- **Its limits, stated in the reply.**
  - `files` and `untracked` carry at most **2,000 paths**, in git's order; `listed` is how many came, and `totals` is computed from the whole listing. Past 2,000 the panel says "Showing the first 2,000 of 6,412 files" and offers **Filter by path**: the request takes an optional `pathPrefix`, passed to git as a pathspec after `--`, and the reply is the same shape for that subtree (its own `listed` and `totals`). This is not paging: there is no cursor and no position to keep valid.
  - If a listing itself hit the 8 MB cap, `complete` is `false` and the summary reads "at least 6,412 files".
- Names and counts cost a few bytes per file, so the inventory is complete where a patch stream is not.
- **Totals come only from the inventory.** Nothing on screen is computed from the patches that happen to be loaded.
- **A worktree that changed after the inventory was read.** The patch request names a path and the base; it does not depend on the inventory. A listed path that no longer differs returns no hunks, and the patch area says "No longer changed · Refresh". Refresh re-reads the inventory.
- Status letters come with the inventory.

**Task review** is a mode of the review panel, opened by **Review changes**:

| Part | Content | Source |
|---|---|---|
| Heading | "<task title> · **Changes since <base>**", the merge-base's short sha, and **the host** | `task.baseRef`, inventory `mergeBase`, `hostLabel` |
| Summary | "4 files changed · +128 −31 · 1 untracked" | inventory `totals` |
| Files | every changed file: status letter, path ("old → new" for a rename), counts | inventory `files` |
| Untracked | below a rule, marked "untracked · not in the diff"; selecting one opens it in the viewer overlay | inventory `untracked` |
| Patch | the existing `GitDiffViewer`, fed the selected file's hunks | `git:diffSinceBase` for that path |
| Acts | **Open worker**, **Settle**; Finish stays in `TaskPanel` | |

States, each distinct on screen:

| State | Shows | Focus lands on |
|---|---|---|
| loading | the heading at once (it needs no reply), then "Reading changes…" | the heading. **When the list arrives, focus moves to the file list** (if focus is still on the heading) and the live region says "4 files changed"; a user who moved focus elsewhere meanwhile is left where they are |
| `git-failed` (inventory) | "Couldn't read the changes on devbox" + the reason + **Retry**. Never the empty sentence, never "no shared history" | Retry |
| `no-merge-base` | "This branch shares no history with <base>" + **Open worker** while a presentation of the worker exists; otherwise "The worker's output is no longer shown" + **Back to task** | Open worker, or Back to task |
| empty | "No changes since <base>" + the same pair | Open worker, or Back to task |
| more than 2,000 paths | the list, then "Showing the first 2,000 of 6,412 files · **Filter by path**"; the summary has the full totals. The filter is a text field over the list; when the list is not all there, Enter re-asks the inventory under that prefix (`pathPrefix`, below), so a file past the limit can be reached. While a prefix is applied the field shows it with a **Clear** button, the count line reads "312 files under src/lib · 6,412 in the task" (the subtree's `totals` beside the task's), no match reads "Nothing under *prefix*" with Clear, and when the replacement list arrives focus stays in the filter field | the file list |
| a listed file no longer differs | in the patch area: "No longer changed · Refresh" | unchanged |
| a patch is `partial` | above that patch: "This file's patch is too large to show in full · Open file" | unchanged |
| a patch `git-failed` | in the patch area: "Couldn't read this file's changes · Retry"; the list stays usable | unchanged |
| owner not connected | frozen, with the last heading: "Connect devbox to review" | the Connect act |

**Where it opens and where focus goes.** Review changes, from any lens:
1. activates the task's desktop (it may not be the one in front);
2. opens the review as a panel on that desktop's right side, replacing the task list's place. **Focus goes to the file list**, which is labelled by the heading (`aria-labelledby`), so the task, base and host are announced once as the list's name. When there is no list, focus goes where the states table says;
3. `↑/↓` move through files (the patch follows), `Enter` moves focus into the patch, `Esc` returns to the file list and, from there, closes the panel;
4. `Ctrl+Shift+B` returns to the rail row it was opened from (5.1, rule 3).

- It keeps the task's own binding: `{ sessionManagerId: <the owner's, resolved as above>, repoPath: task.worktreePath }`.
- It persists like other self-refreshing panels: the binding is `(ownerProcessId, taskId)` and the contents are re-derived.
- Backend: B10. The viewer exists.
- Rendered in `mockup-states`, "Review changes" (a schematic of the panel beside the real rail row).

**An ended worker has one honest destination.** While the page that watched it lives, an exited tile stays, with its output, and Open worker reaches it. After a reload it does not: restore removes a tile whose process is proven exited (`desktop-restore.ts:2074–2081`), deliberately, so dead tiles do not come back on every reload. v6's acceptance ("Open worker reaches the tile" after a reload) promised something the restore path deletes. v7 does not keep an ended presentation record to honour it. What a finished worker leaves is its **work**, and that is the task: the row opens the task's details, which carry the outcome and Review changes. The same holds for a plain terminal thread whose block or tile is gone: its To-review row keeps the outcome ("exited · 0 · 31m"), Open activates its desktop, and the row says "its output is no longer shown" instead of pretending to navigate.

The journey this must pass: **worker commits everything → Review changes → the patches are there → Open worker, or Settle.**

| Act on a task row | Does |
|---|---|
| **Review changes** | opens task review, above |
| **Open worker** | goes to wherever the worker's process is showing now, found by `workerKey`: its block, or **its tile if it was docked** (the turn's `processId` after an adoption, 2.5). It is offered **only while something on the page shows that process**: a live block or tile, or an exited tile that this page still holds. Absent when `worker: 'unknown'`, and absent after a reload that removed the exited tile (below) |
| Open (row / Enter) | activates the desktop and reveals the task in the right rail (`task-reveal.svelte.ts`): its **outcome** ("worker ended", "worker failed · exit 1"), **Review changes**, and Finish. This is where an ended worker's row always goes |
| **Settle** | clears the Inbox row. The task, its branch and worktree are untouched |
| Continue | is typing in the worker or starting a new one — done there, not in the rail |
| **Finish** | stays in `TaskPanel` (removes the worktree). Never in the rail's row |

**Starting a task** from the rail (phase 3, with Projects): "New task…" is on a **checkout** row's menu, because a checkout is one host and one path (rendered in `mockup-states`, "Projects menus"). On a project row that has several checkouts the item opens a short chooser of them ("devbox · feat/checkout", "this PC · main · ~/work/storefront"); with one checkout it acts at once. It calls the existing `taskStore.startFromCwd` (used today from `Terminal.svelte:747`) with a session manager on that checkout's host, that process as owner and the checkout's path, and lands on the new task in the right rail. No connected session on that host: the item reads **"Connect devbox and start a task…"**. It is one act carried through: it connects (a new session on that checkout) and, when the session is up, **opens the same New task step** the connected item opens, on that checkout. The user does not have to find the menu again. If the connect fails the row says "couldn't reach devbox" with **Retry**, and Retry resumes the same act. It is never a dead item. Both the several-checkout chooser and this disconnected state are drawn in `mockup-states`, "Projects menus". The header's New button stays "New desktop"; the rail adds no second creation button.

Copy: "worker ended · 4 changed", "worker failed · exit 1", "worker lost", "worker unknown", "worktree missing". Never "ready for review".

Acceptance:
- review: a committed-but-unmerged task (working tree clean) shows its patches; an uncommitted task shows them; an untracked file opens;
- **a task whose total patch exceeds the capture cap**: a file that sorts after the cap is in the list and its patch opens; **one oversized file** shows the partial line and the others are whole; **a failed git operation** shows Retry and is not reported as unrelated history; genuinely unrelated histories show the no-history sentence;
- **binding (T0):** two tasks on **different hosts in one desktop** → reload, with the two sessions made to connect **in the reverse order** → each **Review changes** shows its own patches and each **Open worker** reaches its own worker;
- detach the desktop → reattach → the same;
- **an ended worker after a reload**: a task's worker is docked, exits, and the page is reloaded. The tile is gone (restore removes a tile proven exited). The task's To-review row is still there, **Open and Enter reveal the task with its outcome and Review changes**, the row offers **no Open worker**, and nothing navigates to a dead tile;
- the original owner process closed, another session on the same host open → the task is adopted by it and reviews correctly; no session on that host → "Connect <host> to review", and nothing is read from another host;
- a stored task record with no owner or host is dropped at restore and nothing is read from any host for it.

### 3.9 Stability and the pulse

- Order keys are immutable; the list changes by insert/remove only. While the Inbox is hovered or focused, arrivals above the first visible row queue behind "2 new ↑".
- Focus recovery (every lens): the same object by key; else its next sibling; else the previous; else its parent/section header. A waking snooze never takes focus.
- **Pulse**: a fixed two-line row above the list panel (not list content, so it does not scroll and the pinned filter button never sits over it) in Sessions and Projects while any item is eligible: "3 need you" + oldest age; the first item's subject. Click or `Ctrl+Alt+J` goes to the next eligible item in Inbox order (terminal/agent activated directly; credential/decision opens the Inbox on its card). With the rail collapsed, `Ctrl+Alt+J` on an item with no pane expands the rail to the Inbox.

---

## 4. Sessions

### 4.1 Structure

```
Open 4                                                    [filter, pinned]
  [AP] api-server            main · ~/work/beagle-term
        pwsh                 ("last command failed · exit 1" until its next command)
        dotnet watch run                                   2h
        fix the login redirect                             4m
          needs approval · Claude
        npm run test:watch
          lost · daemon restarted
  [WE] web                   devbox  ● ○ ○ |
  [DM] data-migration-q4     prod-db (reconnecting)
        Reconnecting to prod-db · try 3 of 5   [Reconnect now] [Cancel]
        psql migrate_q4.sql
Not open here 3
  Closed here
    [SC] scratch             closed 2h ago · 1 agent was working      [Reattach]
  On devbox
    [NB] nightly-build       3 processes                              [Attach]
  On staging
    [?]  staging             can't reach it · desktops unknown, not gone   [Reconnect]
```

- Desktop order is the user's. It never reorders by state. A desktop expands only by the user's act.
- **Click activates and never toggles. The chevron toggles. Double-click renames.** (`DesktopCard.svelte:166–167` today; three E2E rows in 9.1.)
- More than 10 children: the first 10 **in position order**, plus any blocked or failed child beyond them (appended in position order), then "+ n more". Rows are never re-sorted by state. One that was shown for its state stays when that clears, while the pointer or the keyboard is in the list and until the user leaves the desktop.
- When "Not open here" is below the fold, a **docked bar** above the footer ("Not open here 3 ↓") jumps to it. It is part of the layout and covers no row (`mockup-states`, Short window).
- A desktop with children on more than one host shows its own host tag and each differing child carries its own.

**Fixed rows above the footer: one order, at most two.** Five things sit outside the scroller, and in a short window at 180px they could have stacked to six lines over a three-row list. They share **two slots**, directly above the connection strip:

| Slot | Shows the first of these that applies | Lines |
|---|---|---|
| **A, transient** (upper) | 1. the Undo / Close toast (5s). 2. "Not open here 3 ↓" jump bar (Sessions, only while that section is below the fold) | toast: up to 3 at 180px; bar: 1 |
| **B, standing** (lower) | 1. "Inbox changes aren't saved yet · Retry". 2. the scope line (Inbox only; not in Inbox zero, 4.3) | 1, or 2 below 264px |

- **While a toast is up, slot B is hidden**: the toast takes the scope line's place for its 5 seconds, and the save-failed line returns when it leaves. So the fixed area is never more than one of these plus the footer.
- The save-failed line outranks the scope line because it is about the user's own act.
- The pulse is the one fixed row at the top; the filter field replaces the filter button and adds no row.
- Rendered: toast in place of the scope line in `mockup-states` (Inbox in use) and live in `mockup-motion`.

### 4.2 Hosts

The standalone host list is gone. A host appears: as a neutral tag on the work (class `connection-badge`, never empty); as a child row under each affected desktop when something is wrong; and in the footer connection strip, whose popover lists every host. With nothing wrong the strip reads as **one phrase**, "4 hosts connected" (no separator: it is one fact); with something wrong it names the worst host and its state, "prod-db · reconnecting".

| Connection state | Tag | Child-row sentence | Acts |
|---|---|---|---|
| connected | solid | none | (menu) Disconnect devbox… |
| connecting | dashed | "Connecting to devbox · uploading server" | Cancel |
| reconnecting | dashed amber | "Reconnecting to prod-db · try 3 of 5" | Reconnect now, Cancel |
| disconnected / failed | dashed red | "prod-db unreachable · sessions kept", or by `failureReason` | Reconnect, Diagnose… |
| waiting on an answer | dotted, clock | "staging is asking: replace the server?" | (Inbox card) |

**Reconnect is one act.** Two messages exist, and they are not equals:

- `connection:reconnect` replies `{ connectionKey, triggered }` through `_sender.Reply` (`ConnectionHandler.cs:154–169`). `triggered` is `false` on WSL (the base `TriggerReconnect` is a no-op there) and on SSH after a user Disconnect (the last config is removed).
- `sm:reconnect` (`SmReconnectHandler.cs:48–118`) resolves the config from the session registry, **calls `TriggerReconnect(connectionKey)` itself**, and falls back to acquiring a bridge. It answers every refusal ("Unknown session manager; nothing to reconnect", "A local session does not reconnect") through a reply scope built from the request's ids. So whenever a session manager exists, `sm:reconnect` is the primary path and a leading `connection:reconnect` adds nothing.

```ts
// lib/utils/connection-summary.ts — the sentence, the act list AND the acts, shared by the rail and OverlayStack's banner
async function reconnectHost(key, preferSessionManagerId?): Promise<'started' | 'refused' | 'nothing-to-reconnect'> {
  const sms = sessionManagerStore.managersOn(key);                 // by the backend-sent connectionKey, in desktop order
  const first = sms.find((m) => m.id === preferSessionManagerId) ?? sms[0];
  if (first) {
    const r = await tryRequest('sm:reconnect', { sessionManagerId: first.id });   // ONE manager, awaited
    return r.ok ? 'started' : 'refused';
  }
  const r = await request('connection:reconnect', { connectionKey: key });
  return r.triggered ? 'started' : 'nothing-to-reconnect';
}
```

- **The caller's own manager goes first.** `OverlayStack`'s banner reconnects its own pane's manager today and is driven by that manager's `sm:state-changed`. If the shared function always took the first manager in desktop order, the banner on desktop B would reconnect desktop A's manager and show nothing happening. So the **banner passes its own manager id**, a **rail row passes its desktop's** (the foreground process's manager on that host), and the footer popover, which has no desktop, passes nothing.
- **One manager, not every manager.** Each `sm:reconnect` starts its own bridge acquisition and its own `sm:state-changed`, so sending it for every manager on a host starts that many. After the first, the rail waits for the connection to report `connected`, and only then, for any manager on that key still not connected after 5s, sends it for those one at a time. Whether one reconnect restores the siblings is **not traced**; the `rail-connections` spec decides it with **two desktops on one host**: Reconnect pressed in desktop B's banner sends `sm:reconnect` for B's manager; after it both desktops run a command; the number of `sm:reconnect` messages sent is asserted; a second click while one is in flight sends nothing.
- `sessionManagerStore.reconnect(id)` is fire-and-forget today (`session-manager.svelte.ts:262–264`). `reconnectHost` uses `tryRequest` so a refusal is read; `'started'` means the backend accepted the request, not that the host is back — the row's state still comes from `connectionStore`.
- One reconnect per key at a time: while one is in flight the button reads "Reconnecting…" and is disabled; the banner and the rail share that state because they share the function.
- `'nothing-to-reconnect'` (no session manager on that key, and nothing cached to retry — a host known only from its listing): the row keeps one sentence, **"Nothing to reconnect: no session is open on staging."**, and its button becomes **New desktop on staging**, which connects. Without the sentence the change of button reads as a failed click. If this turns out common, backend item **B4**.
- `'refused'`: the row shows the backend's allowlisted message inline and keeps Reconnect.
- **Not traced:** what session managers are told after `connection:detach`. Phase 1d's acceptance includes establishing it and asserting the rows' state after Disconnect.
- Disconnect → `connectionStore.disconnect(key)` → `connection:detach` (handler exists). Never `sm:disconnect`.
- E2E, both transports, run alone and last: disconnect from the popover → rows show unreachable → Reconnect from the row → a command runs. Once for WSL (`beagle-e2e` distro), once for an SSH fixture, and the two-desktops-one-host case above.

**Listings when a host is down.** `hostDesktopsStore` works by URI and prunes a host the moment it leaves `connected`. Change: key by connection key, retain `{ uri, hostLabel, stale: true, asOf }`. Rows stay under "On prod-db · last seen 14:02", Attach disabled, Reconnect offered.

### 4.3 "Not open here", and what the rail does not watch

Sub-groups: **Closed here** (detached desktops; keeps `.detached-list/-item/-header/-action`) and **On <host>**. Below them, hosts configured to always show that nothing is connected to are one line each, with Connect, under one collapsed heading, **Hosts not connected**. A connected host with nothing to offer takes no space, and a host reached by its alias and by its address is one host (`connection:resolve`'s `endpoints`).

- A desktop a host lists is shown under **On <host>** and not again under Closed here, even when it was closed in this window. Every row offers Shut down where it stands. A group with two or more closed or empty desktops offers **Shut down closed desktops…**: one question listing each and what it would end; a desktop open somewhere with work on it is never included, and the result says which were kept and why.
- Closing has no confirm (it destroys nothing). The toast is specific and always names the desktop:
  - nothing live: "Closed "scratch" · Undo"
  - live or blocked work: "Closed "web". 2 agents keep working; 1 is waiting on you. · Undo" (`mockup-states`, Close toast)
- A Closed-here row shows the **state at close**: "closed 2h ago · 1 agent was working". It is worded as past ("was"), because it is not live. That summary has to be stored, which is backend item **B6a** (small): `desktop:close` carries a summary that the layout service keeps on the desktop row and returns with the detached list. **B6a ships with the close toast, in phase 1c-ii**, when the rail first knows a desktop's children.
- **Scope line.** A quiet, unboxed line in the rail's **fixed footer, outside the scrolling list**, shown in the Inbox lens in every state **except Inbox zero**: **"Open here only · 1 closed desktop not watched · View"**. With nothing closed it reads "Watching the desktops open here". "View" switches to Sessions and scrolls to Closed here. It uses the short form, "1 closed not watched · View", **whenever the long form would run past two lines** at the current width and font size (measured, like the lens header; the long form is two lines by design: "Open here only", then the count and View), so "View" is never alone on a third line. Where even the short form would wrap (180px) it reads **"1 closed · View"** ("unwatched" named a property; "closed" names the desktop that View goes to), with the full sentence as its accessible name and tooltip, so "View" is never alone on any line. It is `--text-muted` on the rail background with a 1px rule above: no box, no icon, no colour (`mockup-lenses`, `mockup-widths`). v3's dashed box sat at the bottom of the scrolling list, where several approval cards pushed it below the fold; it also looked like a warning or a drop target.
  - **Since the Inbox goes by the daemons' own list of what waits for the user** (`needs-you-list.ts`, `inbox-needs.ts`), Needs you has every desktop, closed ones too, which is what B6b below was for. Only To review and Working still show open desktops alone, so the line says that: **"What ended and what works: open desktops only, 1 closed · View"**, short **"Open desktops only, 1 closed · View"**. Inbox zero says "Nothing needs you. What ended on a closed desktop is not listed here.", the close toast no longer says that you will not be told, and a message under To review that wants something done has an X, because opening it does not settle it.
- **Before B11** (a 2b-ii build without it, 12) the same line reads **"Commands and terminals only · agent turns aren't tracked yet"**, so a finished agent turn that files no row is a stated limit and not a defect. When a closed desktop is also unwatched, the line keeps both: "Commands and terminals only · 1 closed desktop not watched · **View**", shortened by the same rule as the ordinary scope line; neither limit hides the other.
- The fuller sentence appears only in **Inbox zero**, where there is room and it matters most, and the footer line is **not** repeated under it (v4 showed both, each with its own View link): "Nothing needs you on the desktops open here. 1 closed desktop isn't watched: an agent on it can wait for you without a word here. View". Inbox zero does not claim all work.
- **Backend B6b**: the daemon's agent journals (`*.list`) report sessions blocked on the user for detached desktops, so they can enter Needs you as "web (closed) · Claude is waiting · Reattach to answer". **Decision: B6b may land after phase 2b, and the Inbox is not called complete until it has.** Between the two, the scope line, the close toast and the Closed-here row are the honest statement. Phase "2d" in section 12 is that gate.

### 4.4 Empty, loading and failure states, each in the phase of its feature

| State | Shows | Hook | Phase |
|---|---|---|---|
| Desktops loading | "Loading desktops…" | `data-testid="sidebar-desktops-empty"` (exists today, `DesktopSidebar.svelte:412`) | 1b |
| Bootstrap failed | "Could not load your desktops." + **Retry** | same test id; `sidebar-retry` | 1b |
| Reattach failed | the row stays, a red line says why ("Couldn't attach · held by another window"), button becomes **Try again** | | 1b |
| Filter, no matches | "Nothing matches "zzz". Searched names, commands, hosts, branches and states." + "Search everything in Go to…" | | 1c-iii |
| Not-open listing loading | "On devbox · checking…" (group header only) | | 1d |
| Attach (host desktop) failed | as Reattach failed | | 1d |
| Nothing to reconnect | "Nothing to reconnect: no session is open on staging." + **New desktop on staging** | | 1d |
| To review empty, Needs you not | no "To review" header at all (no empty section) | | 2a |
| Inbox zero | check + "Inbox zero" + the scoped sentence; a one-time flourish (7.6) | | 2a (flourish 2b-ii) |
| Marks save failed | "Inbox changes aren't saved yet · Retry" in the rail's fixed row (4.1, 3.7) | | 2b-i |
| Projects empty | "Projects appear when a session is inside a git repository." + "Pin the current folder" when a session has a cwd | | 3 |
| Repo lookup failed | session listed under "Unknown repository" with "couldn't read repository · Retry" | | 3 |
| Pinned project launch failed | row keeps "New session", adds "Couldn't start on devbox · Reconnect" | | 3 |

Rendered in `mockup-states` (bottom row): loading, bootstrap failed, filter with no matches, attach failed, and the close toast; Inbox zero is in the middle row. The others are specified here and not drawn. v3 gave the whole table to 1b, which claimed states whose features arrive later.

---

## 5. Keyboard and accessibility

### 5.1 Bindings

A new key context **`rail`**. `KeyContext` is a closed union with a `KEYMAP` table, a help overlay and shortcut settings: all four are touched (the union, the map, the overlay's grouping, the settings list).

Global:

| Key | Action |
|---|---|
| `Ctrl+Shift+B` | toggles focus between the rail (last focused row of the lens) and **the work surface it came from**: the terminal input, a chat's composer or the task review panel. If that surface is gone, focus goes to the active desktop's command input |
| `Ctrl+Alt+J` | next eligible Needs-you item (wider scope than today) |
| unbound by default | `sidebar:lens-inbox` / `-sessions` / `-projects` |

**Pre-emption.** `globalKeyDown` is a window capture listener that yields only to a focused terminal (`App.svelte:495–518`). It must also yield to the rail: while focus is inside the rail, the `rail` map is consulted **first**.

**Rule 1: a key acts on the focused object's own type, or does nothing.** No destructive key ever falls through from the rail to "the active desktop".

| Key | Desktop row | Child row (terminal, agent, task) | Project / checkout / host note / sub-group header | Inbox To-review row | Inbox card |
|---|---|---|---|---|---|
| `Ctrl+W` | Close **that** desktop (Undo toast names it) | **nothing** | **nothing** | **nothing** | **nothing** |
| `Delete` | Close that desktop | nothing | nothing | Settle | nothing (a blocked item cannot be settled) |
| `F2` | rename | nothing | nothing | nothing | nothing |
| `Ctrl+Shift+↑/↓` | move that desktop | nothing | nothing | nothing | nothing |
| `Ctrl+Z` | undo the last rail act | same | same | same | same |
| `Ctrl+←/→/↑/↓` | nothing (panes are not moved from the rail) | nothing | nothing | nothing | nothing |

**A consumed key is not silent the first time.** A familiar key that does nothing reads as a hang. The first time a destructive key is consumed on a row it does not apply to, the rail says so once, through the live region and as a one-line toast in slot A: "Ctrl+W closes a desktop. Focus a desktop row, or use this row's menu." Once per key per session, never on later presses.

"Nothing" means the event is consumed and ignored: `Ctrl+W` with a child row focused does not close the desktop you happen to have open. Ending a child's work is done from its own surface or its row menu, never by a global key.

**Rule 2: inputs keep native editing.** When the event target is the filter input, the rename input, or any `input` / `textarea` / `contenteditable`, or during IME composition, the `rail` map is not consulted at all, except for the keys that leave the field:

| Field | Handled by the rail | Everything else |
|---|---|---|
| Filter | `Esc` (clear, then leave), `Enter` (open first result), `↓` (into the list) | native: `Ctrl+Z` undoes typing, `Delete`/`Backspace` delete characters, `/` types a slash, `Ctrl+←/→` move by word, `Home/End` move in the field, `Ctrl+A`, `Ctrl+W` does nothing |
| Rename | `Esc` (cancel), `Enter` (commit) | native, as above |

**Rule 3: opening moves focus to the destination, and there is one way back.** `Enter` on a row activates the object and puts focus where the user will act (the terminal input, the chat input, the dialog). `Ctrl+Shift+B` returns to the rail on **the row that was focused**, per lens. `Ctrl+Enter` opens without leaving the rail (focus stays on the row), for looking at several things in turn.

| Global key | While the rail has focus |
|---|---|
| `Ctrl+Tab`, `Ctrl+1..9`, `Ctrl+T`, `Ctrl+B` | unchanged (global) |

`rail` context:

| Key | Trees | Inbox |
|---|---|---|
| `↑ ↓ Home End` | move | move between items and section headers |
| `→` / `←` | expand, then first child / collapse, then parent | unfold / fold a section header |
| `Enter` / `Ctrl+Enter` | open and go there / open and stay | open the thread. **Never approves** |
| `Alt+Enter` | **details**: full title, host, path, desktop, branch, "snoozed until 14:32". The keyboard path to anything a narrow row elided. The panel is part of the scrolling list, directly under its row: opening it scrolls the list so the whole panel is above the fixed footer, and it is never drawn under the footer or the scope line | same |
| `Space` | toggle expand on parents; open on leaves | show/hide the full request text on a card; no-op on rows |
| `Tab` / `Shift+Tab` | next focus stop | into the focused card's buttons, then out |
| `Esc` | from a button back to its item; then clear filter; then back to the terminal | same |
| `Shift+F10`, `Menu`, `Ctrl+.` | row menu | item menu |
| `Ctrl+PageUp/PageDown` | previous / next lens | same |
| `/` | focus the filter | same |

- **`Ctrl+F` is dropped.** WebView2's find-in-page accelerator is not disabled anywhere (`AppHost.cs` only sets `SetDevToolsEnabled(true)`), so it probably opens the browser's find bar; I could not verify without running the app. `/` and the filter button are the two ways in.
- `/` is the single printable key, and it is legal because the rail has **no type-ahead**. That is the whole rule: "no bare-letter commands; `/` opens the filter".
- Lens tablist: `←/→` move **and activate** (automatic activation), `Home/End`, `Tab` goes into the panel. `Ctrl+PageUp/Down` does the same from anywhere in the rail.
- Inbox focus model: roving focus on **items**. Arrow keys act only when the item itself is the event target; inside a button, keys are native. `Esc` returns to the item.
- Ignored during IME composition. Resize handle: `separator`, `←/→` 8px, `Home/End`, `Enter` resets.
- The mockup's motion view proves only: arrows rove, `←/→` on tabs switch lens, `Enter` opens without approving, `Delete` settles, `Ctrl+Z` undoes. Everything else here is acceptance work, not demonstrated.
- Key-routing tests (1c-ii): `Ctrl+W` on a child, project, host-note and Inbox row closes nothing; `Ctrl+W` on a background desktop's row closes that desktop and not the active one; `Ctrl+Z`, `Delete`, `/` and `Ctrl+←` inside the filter and rename inputs edit text; `Enter` then `Ctrl+Shift+B` returns to the same row.

### 5.2 Filter

- **Where the button is.** Pinned to the top right of the list panel, **outside the scroller**: a 24×24px hit area (12px glyph), 4px from the panel's top, 8px from its right edge. It is in the same place in every lens and every state — with sticky section labels scrolled, in Inbox zero, with Needs you empty, while loading. Every section line reserves 38px at its right so its own actions never sit under it. To make that possible the **pulse is a fixed row** above the panel, not list content. While the filter field is open the button is replaced by the field (`mockup-lenses`, `mockup-states`).
- It left the header in v3 to give the tabs room (7.7); v3 then put it on the first section line, where it was a 12px target that scrolled away and had no home in Inbox zero.
- It filters the current lens to a flat list matching name, command, host, branch or a state word, across open and not-open desktops. `Enter` opens the first result; `↓` enters the list; `Esc` clears. Snoozed items match and are marked "snoozed". Native editing keys are untouched (5.1, rule 2).
- Tooltip and accessible name: "Filter this list ( / )".

### 5.3 Roles

```
nav.sidebar[aria-label="Workspace"]
  div[role=tablist aria-label="Sidebar view"] > button[role=tab aria-controls]     (tabs only; never holds rows)
  div[role=tabpanel]
    Sessions:  div[role=tree aria-label="Open desktops"]          > treeitem L1 (desktop) > group > treeitem L2 (child, host note, "+n more")
               div[role=tree aria-label="Not open here"]          > treeitem L1 ("Closed here", "On devbox") > group > treeitem L2 (desktop)
    Projects:  div[role=tree aria-label="Projects"]               > L1 project > [L2 checkout, only when > 1] > L2/L3 child
               div[role=tree aria-label="No repository"]
    Inbox:     section[aria-labelledby] > ul > li                 (cards contain real buttons)
  footer: connection strip button (aria-haspopup=dialog), settings, collapse
  div[role=status aria-live=polite]
```

- No top-level `role=group`: every `group` is owned by a tree item. Sub-group headers ("Closed here") are level-1 tree items, so levels are honest.
- **Tree roles land in the same phase as the first child rows (1c-ii).** Until then the desktop list stays what it is today; the lens `tablist` never contains desktop rows.
- Tree rows contain **no focusable descendants**. Row buttons (close, more, Reattach, Reconnect now) follow `DesktopCard`'s existing pattern exactly: a `<span aria-hidden="true">` with `onmousedown` (stop + prevent), **no `tabindex`** — axe counts `tabindex="-1"` as focusable inside a tree item. Keyboard equivalents are `Enter`, `Delete` and the menu.
- **Accessible names say what `Enter` does**: "scratch, closed 2 hours ago, 1 agent was working. Enter to reattach." · "Reconnecting to prod-db, try 3 of 5. Enter to reconnect now; menu for more." · "web, on devbox, 1 needs you, 2 working, collapsed."
- `aria-current="true"` marks the open desktop; roving `tabindex` marks focus; drawn differently and shown together on one row in `mockup-states`.
- Announcer: at most one message per 2s, merged, never dropped.
- Collapsed rail: tiles are buttons (`Enter` activates the desktop; the peek is a tooltip-like `role=dialog` that stays while the pointer is on the tile or the peek, `Esc` dismisses, focus returns to the tile).
- A request well never scrolls and is not focusable: all of it is on screen (3.6). A card's only focusable parts are its buttons.
- The lens tabs carry tooltips that say what each lens is for: "Inbox — what needs you, and what ended while you were not looking", "Sessions — your desktops and what runs on them", "Projects — the same work, by repository". A one-time line under the header on first run says the same in a sentence ("Your desktops live here. Inbox collects what needs you.") and leaves on the first lens switch; it ships in 2a with the Inbox tab.
- The prototype's tree groups are siblings of their parent rows, not owned by them, and its narrow Settle rule is demonstrated with a class. Both are mockup shortcuts; production markup follows the role tree above.
- Acceptance: axe on all three lenses **mounted with children**, plus a keyboard-only and NVDA script: reach a blocked agent, read the request, deny it, settle a failed command, undo, reattach a closed desktop, reconnect a host, type `/` and `Ctrl+Z` in the filter, press `Ctrl+W` on a child row.

---

## 6. Projects

### 6.1 Two things that v2 merged

| | What | Mutable? |
|---|---|---|
| **Launch binding** | `(hostKey, path)` where a thing was started | no — it is a fact about the launch |
| **`RepoIdentity`** | what repository that path is in *now*: `{ state, root, mainRoot, branch, isLinkedWorktree, originUrl? }` | yes — branch and origin change under you |

- `RepoIdentity` is resolved in the daemon by file reads (`.git` dir or file → `gitdir:` → `commondir`, `HEAD`, `config`); capability-plane recipe, no transport edits. URL normalisation (strip credentials, `.git`, scheme/`git@` forms, case of host) and path canonicalisation happen **daemon-side**, once.
- **Freshness**: delivered on the payload the daemon already sends at each command completion (field `repo` beside the cwd — B1 names it), on `sm.connect`, and re-read after a `git` command; cached entries have a 60s TTL when read for a launch binding. Never cached forever.
- **Ordering**: each delivery carries the session's command sequence number; the frontend drops one older than what it holds.
- `environmentStore.setCwd` copies git fields forward, including from the global `latestInfo` (~85–94). It must **clear** them unless the identity arrives in the same message. The rail reads `getSessionInfo(id)` only.
- Until identity arrives: "Unknown repository", never a guess.

### 6.2 Membership

| Object | Bound by | Moves on `cd`? |
|---|---|---|
| Shell | its current identity | yes, after the command completes; never while the row is focused or hovered |
| PTY tile / inline PTY | launch cwd (`startCwd`, `SpawnedLaunch.cwd`) | no |
| Agent | launch cwd, in its attachment `payload_json` (B2) | no |
| Task | `task.target.repoPath` | no |
| Widget panel | its bound `repoPath` (a `panel` node, shown as "git status · panel") | no |

### 6.3 Grouping and telling things apart

- Key: normalised `originUrl`, else `hostKey + mainRoot`. One repository on two hosts is one project with a checkout level when it has more than one checkout.
- **Same name, different repository**: the meta line leads with the owner/namespace ("acme", "jdoe (fork)").
- **Same host and branch, two checkouts**: each checkout row gets a meta line with its path ("~/work/storefront", "~/review/storefront"), rendered at 180px in `mockup-widths`.
- **Minimum identity on a navigation row.** When two rows in one list would read the same (same title and the same visible meta), the phrase that tells them apart — host first, then path tail, then desktop — is promoted to directly after the state word and marked *keep*: other phrases are dropped before it. When even that cannot fit, `Alt+Enter` (and the tooltip) give the full identity; hover is never the only way.
- Rendered in `mockup-widths` ("Told apart at narrow widths"): two agents titled "fix flaky test" on one desktop, on `devbox` and `staging`, at 180 and 264px, with the focused row's `Alt+Enter` details.
- Fixture: two agents with identical titles on different hosts; two checkouts on one host and one branch; a desktop with children on two hosts — each at 180 and 208px and at 264px/16px, asserting the two rows' visible text differs.
- Children carry the desktop name as a trailing breadcrumb. The breadcrumb is shown whole or not at all; the title never loses characters to it (7.4).
- Sections: Projects (git projects and **pinned** folder projects, §6.4), Unknown repository (grouped by host + cwd; folder tile, 7.4), Recent (§6.4), Other terminals (§6.6). Order: pinned, then alphabetical. Not by attention. The "No repository" section is gone; a terminal in no repository is an Other terminal (§6.6).
- **Pin**: row menu "Pin project"; in the empty state and the header menu, "Pin the current folder". A pin records the host (`connectionKey` and its profile URI) and the path. A pinned project with no sessions shows "pinned · no sessions" and **New session** (only for a root that came from a verified identity); see the row contract below.
- Not offered: manual "group fork with…" (rejected in round 3; see CHANGES-v3).

**What activating a Projects row does.** v4 said "Enter opens" and left the parents undefined.

| Row | Click / `Enter` | Chevron / `→` | Menu |
|---|---|---|---|
| project (repository) | **expands or collapses**. A repository is not a place; there is nothing to go to | same | New task…, Pin / Unpin, Group by…, Copy remote URL |
| checkout (host + branch + path) | expands or collapses | same | New session here, New task…, Copy path |
| session, agent, task leaf | goes to it, exactly as in Sessions (5.1, rule 3) | — | the leaf's own menu |
| pinned project with no sessions | **starts "New session here"** on the recorded host and path. The visible **New session** button is the pointer's shortcut to the same act; it is an `aria-hidden`, non-focusable span like every tree-row control (5.3), which is why the row itself must carry the act | nothing to expand | **New session here**, Unpin |

This differs from Sessions on purpose: a desktop row activates because a desktop is a place.

**Seen before it is felt.** Project and checkout rows look different from desktop rows, so the click difference is not a surprise: their **chevron leads the row** (left of the tile, where a desktop row has its chevron trailing; the chevron takes its 12px from the row's left padding, so the tile-to-text gap is the same 8px as on every other row, the tile's corner badge has room, and a row with no chevron, the empty pinned project, lines its tile up with the others), they have no hover "open" affordance and no active-row surface, and the pointer stays the default arrow. A desktop row keeps its trailing chevron and its pointer cursor.

**The empty pinned project, by keyboard and screen reader.**

- Accessible name: "docs-site, pinned project, on devbox, ~/work/docs-site, no sessions. Enter starts a session here."
- `Enter` (and click) starts a new desktop with a session on that host in that path, and focus follows to it, as for any new session.
- **The focused row shows the key.** While the row has keyboard focus its button reads "New session" with the `↵` key glyph beside it (a `kbd`, titled "Enter"; the word itself does not fit beside the name at 264px). The act the row performs is otherwise only in its accessible name, and a sighted keyboard user would have to guess that Enter does not expand.
- **Host not connected**: "New session here" is itself a connect, so the act is the same. While it connects the row reads "connecting devbox…". If the connect fails the row reads "couldn't reach devbox", its name ends "Enter retries", `Enter` retries, and the menu offers **Retry** and **Unpin**. The failure is also announced once through the live region.
- Test, keyboard only: pin a project → close its last session → arrow to the row → `Enter` → a session opens on the recorded host and path. Again with the host unreachable: the row says so, `Enter` retries, and the menu's Retry is reachable with the menu key.

---

### 6.4 Identity on request, folder projects, and the registry

**A launch path is asked about, never left unknown.** §6.1 delivered identities only for a shell's
cwd (`sm.complete`, `sm.connect`) and on a spawn's reply (`startRepo`). A tile's `startRepo` lived in
the page that spawned it — the layout row keeps only its cwd — so every restored tile, every tile
spawned before identities existed, and every agent, task or panel bound to a path no shell on that
host had visited resolved to nothing and sat under "Unknown repository" for good: the frontend never
asked. Now `projects.svelte.ts` sends each launch-bound path it cannot resolve (and every launch path
once per 10 minutes) to its host's daemon, batched per host: `project:identify {paths}` →
`project.identify`, read through the daemon's shared 60s cache (capability plane: the host that owns
the path decides). "Unknown repository" is left for an answer in flight, a read that failed (retried
after a minute), or a host no session reaches.

**Folder projects.** A **pinned** folder in no repository is its own project, keyed host + path
(`folder:<host>|<path>`), and **single-system**: it never merges across hosts, where a git project
keyed by origin does. Its row says "folder" and shows its host and path; it has one checkout. An
unpinned folder is not a project (§6.6): v11 made every folder one, and the lens filled with a row per
shell in `~` and `/tmp`.

**The registry.** Each host's daemon records the projects seen on its host in `projects.db` beside
`desktops.db` (`ProjectRegistry`, `project.*`): key, name, origin, kind, checkouts with path and
branch, first seen, last active, pinned. A git project is recorded from every identity the daemon
reads; a folder only where something was *opened* (a spawn's cwd, an identify of a launch path) —
never from a shell's every `cd`, and never the home directory or a filesystem root. Last active is
written at most once a minute per project. The daemon keys `origin:<url>`, `repo:<mainRoot>`,
`folder:<path>`; the window qualifies the last two with the host (`windowKeyOf`) and merges hosts
like the desktop directory. Bounded at 500 projects and 32 checkouts each; over the cap the least
recently active unpinned entry goes, logged and announced (`project.removed {reason:"over-cap"}`);
nothing leaves by age. **Forget** (row menu) is the user's removal; a project worked in again comes
back.

**The lens.** Open projects first (as above); then **Recent**: registry projects with nothing open,
most recently active first, with host and age, 12 before "Show all". Enter (or "New session here")
starts a session on the host and path where it was last active. **Pins are a flag on a registry
entry** (`project.pin {key | path}`); a pinned project with nothing open is the empty pinned project
of §6.3. Pins a window kept in `rail.projectPins` are handed to their host by path and dropped from
the preference once the host holds them; a host with no registry (an older daemon) keeps the window's
pin as before.

### 6.5 Each project's notice queue

Agents post things the user must not lose in a terminal's scrollback — a status update, a finished
report, a direct answer to a question, "your action is needed" — to the project they are working in.
**The queue is the daemon's** (`NoticeStore`, `notices.db` beside `projects.db`, `notice.*`), on the
host whose terminal posted, keyed by that host's project key; unread notices survive reloads and
daemon restarts.

**Posting.** `bctl notice post` / the `notice_post` MCP tool → `notice.post`. The caller is
proven by its token (`callerToken`; no token is `no-identity`, a window cannot post), and the notice
records the terminal's name and the agent running in it. The project is `project` (a key, a name, or
a path — an ambiguous name answers `ambiguous` with the candidates), else the caller's `cwd`, else
its terminal's launch directory; resolving it records it in the registry. A record carries:

- `kind` — `update` | `answer` | `action`; `severity` — `info` | `warning` | `error`;
- `title` (200), and one of `body` (markdown, 64 KB) or `html` (a page, 1 MB);
- `category` — `<tool>.<kind>`, for routing;
- `key` — de-duplication: a post with the same project and key replaces that notice in place (same
  id, unread again, its press cleared);
- `actions[]` — up to 8 `{id, label, effect}`; `effect` is `event`, `open-file:<path>[:<line>]`,
  `open-terminal:<process id>` (posted with a `%N`, id or name; the daemon settles it), `open-panel:<id>`
  or `command:<line>`;
- `terminal` — the terminal it is about, when that is not the poster's: `{processId, name}`, found by the
  daemon when it is posted (`%N`, process id or name; unknown or ambiguous refuses the post). "Go to
  terminal" goes there and says its name;
- `routing` — **reserved**: a per-category route (OS notification, toast, badge, silent) that
  configuration will decide. A field on the record and the wire, null until that exists; nothing sets
  or reads it yet.

**The user's acts** are a window's only (`window-only` otherwise): `notice.read`, `notice.dismiss`
(by ids, or a whole project), and `notice.action` — a press, recorded on the notice and reported to
the poster, which may be waiting on it (`notice.waitAction`, `bctl notice wait`). Of the
effects the window performs only `open-file` (in the viewer, through the posting terminal's host);
`command:` is **never run by the window** — the poster hears the press and runs it — and
`open-panel:` is reported only. A poster may `notice.withdraw` its own notices, by id or key: those its process
posted, and those posted with an owner secret it shows (`owner {name, secret}`, from `notice.owner`; the post keeps the
hash), for a program that is a new process on every run. A session server from before owners drops the hash from a post it
rewrites, which is then its process's alone. A question asked as a Program Question Protocol round is found by the
round's id or key. When it
took nothing back the reply's `reason` says why (`none`, `not-yours`, `already-closed`, `surface`) and `bctl` exits 3.

**The window.** `notices.svelte.ts` lists each host the window is connected to (`host:linked`; subscribing to
`notice.changed` / `notice.removed`) and merges hosts by the window's project key (`windowKeyOf`).
A project row and a Recent row carry an unread count; the row's menu ("Show notices") or the count
opens the project's queue at the top of the Projects lens — what is unread or still needs the user,
newest first, with the read ones behind "Earlier" — markdown body (sanitized
as a surface's), an HTML page opened in the viewer (or, with no terminal of that host on screen,
inline in a sandboxed frame), the actions, Mark read / Dismiss, and Mark all read / Dismiss all.
Unread notices are Inbox rows: `update` and `answer` under To review; **`action` under Needs you**,
counted by the pulse and Ctrl+Alt+J, and it raises attention on the desktop that shows the posting
terminal, like needs-input, until it is read.

**Bounds.** 200 per project, 2,000 and 128 MB in all; over a bound the oldest read notice goes first,
then the oldest unread — logged and announced (`notice.removed {reason:"over-cap"}`); nothing leaves
by age. A project with unread notices is never evicted from the registry; forgetting a project
dismisses its notices.

### 6.6 Other terminals, and runs as info lines

**A terminal in no project is not a project.** A terminal whose path the daemon says is in no
repository, and is not a pinned folder, goes to ONE section at the bottom of the lens, **Other
terminals**: a single row, folded by default, showing its count while folded; unfolding lists the
terminals as leaves. Whether it is unfolded is a UI preference (`rail.otherTerminalsOpen`). An unpinned
folder in a host's registry is not a Recent project either. A pinned project stays a project with
nothing in it. "Unknown repository" is unchanged: an identity in flight or a failed read is not proof
of "no project". The rule is `buildProjects`' (`utils/rail-projects.ts`), the lens's one grouping.

**Runs are info lines under their project.** Builds, tests, lints and CI runs the window knows of are
shown under the project row, before its checkouts, one line each — kind icon, name, state (running /
waiting / failed or passed with counts), age — never as project rows or notices. Lines come from a
registry of sources (`stores/run-line-sources.svelte.ts`); each line carries its own `open()`, menu
label and accessible hint, so the store and the lens never name a source, and a source may ask to be
started while a lens is shown. Sources today:

- **check runs** (`utils/check-run-lines.ts`, core; docs/features/checks.md): what the daemon recognised in a
  terminal, including `bctl op start` and `bctl check report`; attributed by the run's
  `repoRoot`/`cwd` on its host, resolved through the same `launchIdentity` a tile's path uses
  (asked of the host when unknown). Enter opens the Checks panel for that repository.
- **fleet runs** (`components/fleet/fleet-run-lines.ts`, registered from fleet's own code — fleet is a
  plugin and core never names it): tman runs and CI runner jobs the daemon grouped
  `build`/`test`/`ci`, live only; a fleet run names only its repository, so it goes to the ONE git
  project of that name (two of one name get neither). Enter opens the Fleet panel at its host.

An operation that is not a check (a generic `op start`) is not a build or test and has no line; the
window has no GitHub Actions source. **Bounds** (`selectRunLines`, `utils/project-runs.ts`): every
running or waiting run; of finished runs only the newest of each series (source + kind + name) with
nothing newer started; every such failure (a failure stays until superseded), then passes newest first
while the finished count is under 3 and they ended within a day; at most 6 lines, the rest counted
("+N more").

## 7. Visual design

See `mockup-lenses-*`, `mockup-states-*`, `mockup-widths-*`, `mockup-legend-*`, `mockup-app-*`.

### 7.1 Principles

1. **Names first.** Titles keep their characters; breadcrumbs, pips, secondary phrases **and the age** give way before a title does (7.4).
2. **Quiet is blank.** A healthy row has a kind glyph, no orb, no colour, no motion.
3. **One signal per fact.** A parent carries its tile badge and nothing else: the orange inner edge is on the actionable **leaf only**. Selection (accent bar + pane surface), attention (badge) and focus (outline) are shown on the same row in `mockup-states` and do not blend.
4. **Hierarchy by weight and space**, not by boxes (weights in 7.3), 8px rhythm; cards have a 1px border and **no drop shadow**. Standing information (the scope line) is plain muted text, never a box.

### 7.2 Tokens

Existing theme slots plus one new slot, `--on-attention` (dark `#1e1e1e`, light `#ffffff`). State colours for **text** are mixed toward `--text-primary` (`--tx-needs/-error/-warn/-done`); text never uses a raw intent colour or opacity. Commands and request text use `--font-mono`; everything else `--font-ui`.

**Contrast.** Computed in the page from the tokens, composited over the real background including hover washes: **42 pairs, 0 failing, both themes** (tightest: 1.05× its target in dark, 1.02× in light; re-run on the v9 page, which added the hung backslash and the copy-confirmed check to v6's 40). New in v3: the "!" inside the needs orb, the "×" inside the failed orb, the neutral pip (≥ 3:1; was 2.6/2.1), the dashed not-open tile border (≥ 3:1; v2's target was a typo), the Settle glyph. The table becomes `rail-contrast.test.ts` (reads the theme files) **and** a Playwright assertion on computed colours of the mounted rail, because a token test cannot see a wrong rule.

### 7.3 Type, spacing, shape

Three sizes as multiples of `--font-size`: title 0.9, meta 0.8, label 0.72 (uppercase section labels and monograms only). Rows 26px / 40px; 8px gaps; child indent 32px with a 1px guide. Radii 4 / 6 / 8.

Weights, and the mockup now matches them (v3's spec said 600/700 while the page used 500):

| Text | Weight |
|---|---|
| parent title (desktop, project) | **600** |
| the open desktop's title; **the focused pane's shell, and only that one** | **700** (one bold shell in the whole rail at a time; another desktop's or checkout's shell is 400) |
| child title | 400 |
| unseen To-review title; Needs-you card title | **700** (bold is reserved for "open" and "not yet seen / needs you") |
| seen To-review title | 400, `--text-muted` |
| state word in a meta line ("needs approval", "failed", "lost") | 600, in its state text colour |
| other meta | 400, `--text-subtle` |
| section label, monogram | 600 / 700 at label size |

### 7.4 Row anatomy and wrapping

| Row | Left | Line 1 | Line 2 | Right |
|---|---|---|---|---|
| Desktop | 24px monogram tile + corner badge | name | host tag · branch · path, or pips when collapsed | chevron; hover: more, close |
| Project | **leading chevron**, tile + badge | repo name | owner · "2 checkouts", or host tag · branch | |
| Path (no repository) | **leading chevron**, **folder tile** | path | host tag | |
| Child, the desktop's console | its own icon (a prompt sign on a tile) with the state as a badge, in every state | "Console" · the machine it points at | state word when there is one | |
| Child, quiet | kind glyph | title · breadcrumb | — | age |
| Child, not quiet | state orb | title · age *(age moves to line 2 when the title would elide)* | **state word first**, then the age if it moved, then agent | |
| Not-open desktop | dashed tile | name + button | "closed 2h ago · 1 agent was working" | |
| To-review row | 10px gutter for the unseen dot, then the orb | title · ✓ | outcome first, **then the age**, then where | |

**Managed wrapping** (the mockup implements these as CSS, not by hand-tuning strings):

- A meta line is a row of **phrases**. A phrase never breaks inside; each carries its own leading "·", which sits in its left padding, and the row is shifted left by that padding inside an `overflow:hidden` parent — so the first phrase on **any** line has its separator clipped. No line starts or ends with "·".
- Tree rows: at most **2 lines** (title line + one meta line). A phrase that does not fit is dropped whole, lowest priority last in the list; the state word is always first **and is always its own phrase** ("working · opencode · web", never "opencode working"): v4's Projects at 180 cut "opencode worki…" mid-word because the agent name and the state were one phrase. **One exception: a needs-you leaf.** When its title would elide, it may take two title lines and two meta lines, because it is the one row whose name the user must be able to read.
- In tree rows and where-lines, names, hosts and branches never break at a hyphen; a **path** that must wrap (a worktree in a details panel) breaks only after `/` or `.`. Request text follows the wrapping rules in 3.6: a token that fits is never broken; one that does not wraps with the hanging `›`. **Nothing scrolls sideways and nothing is clipped.**
- **The result line** (3.1): 22px, 1px `--border` rule above, the header's own badge (`✓`, `✗ 1`, "(cancelled)"; "exit unknown" for the header's `—`; the first word of a sentence badge), duration in `--text-muted`, left-aligned with the block's output. No fill.
- **The metadata floor.** Meta text keeps its size (11.2px at the default font) and its explicit colours. Projects is the densest lens and resting meta is 4.60:1 in the light theme; space is regained by dropping a whole phrase, never by shrinking or fading the line.
- **One separator rhythm.** Every separator, whether between phrases or typed inside a title ("devbox · feat/checkout"), occupies the same 12px cell. Outcomes are separate phrases ("failed · exit 1 · 2m"), so one line never mixes a tight and a wide dot.
- **A where-line never strands one phrase.** When wrapping would leave a single lowest-priority phrase alone on the last line ("devbox" under "finished · 12m · Copilot · web"), that phrase is dropped; it is in the details.
- **The age gives way to the title.** On a row with a meta line, the age sits at the right of line 1 while the title fits whole. When the title would elide, the age moves to the meta line directly after the state word ("needs approval · 4m") and the title takes the full width; this is measured (`scrollWidth > clientWidth` under a `ResizeObserver`, the same mechanism as the header), not a breakpoint. In a monospace UI font "fix the login redirect" is 22 characters and does not fit one line at 208px even with the age gone, which is why the needs-you leaf may also wrap (above). A row with **no** meta line (a quiet working command) keeps its age on line 1 and its title elides at the end: adding a line to every working row to save a few characters is the wrong trade.
- **To-review rows always carry the age on the meta line**, after the outcome ("finished · 12m · Copilot"). Line 1 is the title and the ✓. At 264px most titles are back on one line.
- **The unseen dot has its own gutter**: a 12px first column inside the row's padding, holding a whole 6px dot 4px clear of the focus outline. It is no longer positioned over the row's edge, where it was clipped.
- A breadcrumb that does not fit **whole** is not shown; the title gets the room. Title and breadcrumb are at least 12px apart.
- Inbox cards and To-review rows may use 2 title lines (the only place a title wraps); where-lines wrap by phrase.

### 7.5 Orbs, badges, pips

12px **inline SVG** (not `<use>`: an external sprite's inner shapes could not take the `--on-attention` paint, which is why v2's failed orb rendered as a blank square). Shown at 1×, 3×, greyscale and motion-off in `mockup-legend`.

| State | Shape | Motion |
|---|---|---|
| Needs you | filled disc, `!` | halo on a **tree leaf** only; static on Inbox cards and on tiles |
| Working, output flowing | 270° arc | turns: an outer `<g>` is animated with `transform-box: fill-box; transform-origin: center`; the arc's start angle stays as an attribute on the inner circle |
| Working, steady | arc | none |
| Stalled | dashed ring + dot | none |
| Disconnected | ring + slash | none |
| Can't verify | ring + `?` | none |
| Failed / lost | filled rounded square, `×` | none |
| Finished | check | none |
| Exited | hollow rounded square | none |

- **The working arc is concentric with its track through a whole revolution.** v3 animated the arc element itself, so the CSS transform replaced its start-angle attribute and turned about the wrong point; eight of twelve renders showed two offset rings. Evidence in `mockup-legend`: the arc at fixed angles 0°–315° in 45° steps at 1× and 4×, beside the steady orb and the animated one, and a measurement the page makes of itself — for every working orb on the page, the distance between the arc group's box centre and the track's box centre. It reads **0.000 of 12 units** across 27 orbs (legend), 22 (widths), 9 (states) and 7 (lenses).
- **Tile badge**: the same orb shapes at 12px with a 1.5px surface ring, so shape (not only colour) says which. The badge element is always present (9.1). **Unseen** on a tile is a **solid accent dot**, the same mark as the unseen dot on a To-review row; v3 used a thick ring that read like the working arc.
- **Pips** (collapsed desktop rows, max 5): one neutral colour, five **shapes** — dot quiet, ring working, tall bar needs, square failed, dash off. They are a density hint; the tile badge is the signal.
- Badges and pips are in the greyscale strip.
- Monogram tiles take the connection profile's tint as a 14% wash; the letters stay `--text-primary`.

### 7.6 Motion

| What | Duration | When |
|---|---|---|
| Lens thumb slide | 180ms | lens change |
| Count roll | 160ms | Needs-you count changes |
| Pulse border flash | 400ms, once | a new eligible item |
| Row collapse | 160ms | settle |
| Toast progress line | 5s | undo window |
| **Inbox-zero flourish** | 600ms in total, once | the last settle that empties Needs you + To review: the check draws in (100–600ms), two rings ripple out once (0–450ms, 100–600ms). Never on load. v3's outer ring ran to 980ms |
| Halo, arc turn | loop | as 7.5 |

One CSS rule set stops **every** animation and transition above for `prefers-reduced-motion`, `:root[data-dormant]` and the legend's motion-off strip; the flourish becomes a static check. Prototyped live in `mockup.html?view=motion` (including toast expiry).

### 7.7 Width

| Width | Behaviour |
|---|---|
| 420 (max) | meta lines join onto one line |
| **264** (fresh-install default) | everything renders |
| ≥ 232 | resting Settle buttons on every To-review row; request well beside the glyph column |
| < 232 | Settle on the focused/hovered row; **request well, where-line and decision grid span the full card width**; not-open rows put their button under the text; pips hide; the Projects grouping control moves into the section menu; the copy glyph stays in the well's corner; footer shows the host name only |
| < 216 | decision buttons stack in one column (v3: 200; at 208 "Replace" and "Keep older" touched their cells) |
| 180 (min) | long quiet titles elide **at the end** ("dotnet watc…", "data-migrati…"); a needs-you leaf wraps instead; state words, ages and host tags are never cut |
| 48 (collapsed) | lens icons, tiles with 12px badges, "+3", host state; peek on hover/focus |

Rendered in `mockup-widths` (the result line is in `mockup-app`; the replace dialog and the Projects menus in `mockup-states`): Sessions at 48 / 180 / 208 / 264@16 / 420; Inbox at 180 / 208 (with a **focused row showing its Settle**) / 264@16; Projects at **180** / 208 / 264@16; and one approval, short and long, at 180 / 208 / 264@16.

- **The header switches to icon tabs by measurement**, not by a breakpoint: when the labels, with their counts and padding, are together wider than the bar (a `ResizeObserver` on the tablist; each tab is as wide as its own label needs), all the tabs become icons with tooltips and accessible names. At 264px with a 16px UI font the labels no longer fit and the header switches by itself (`mockup-widths`, the 264px/16px figures). The filter button moved out of the header to give the tabs that room; it is pinned to the panel (5.2).
- Fixture test, with the mockup's content, at **180, 208, 264 and 264@16px**, all three lenses, plus a toast: no state word, age or host tag has `scrollWidth > clientWidth` at any width; no desktop or project name does at ≥ 208 (a **path** row under "No repository" is not a name: it may elide at the end at any width, and its full path is in the tooltip and `Alt+Enter`); **a needs-you leaf's title is never elided at any width**; no meta line starts or ends with a separator; no toast overlaps a row; **every request token that fits its well is on one line box, no flag is separated from a value that fits beside it, no line holds only a mark and a backslash **at the four fixture widths** (3.6 rule 6 allows that line only where a font or zoom leaves less than one character of room; the fixture has no such case), and the well's text content equals the request with the marks removed**; the unseen dot's box lies inside its row. Quiet command titles may elide at the end below 264 and at 16px; the full title is in the tooltip, the accessible name and `Alt+Enter`.
- A stored width is kept; the loader clamps to 180–420.

---

## 8. Components and files

```
lib/components/rail/
  Rail.svelte  LensTabs.svelte  RailFilter.svelte  PulseBar.svelte  JumpBar.svelte
  SessionsLens.svelte  ProjectsLens.svelte  InboxLens.svelte
  DesktopRow.svelte (root keeps class="card tab")  NodeRow.svelte  HostNoteRow.svelte  NotOpenSection.svelte
  InboxCard.svelte  ReviewRow.svelte  RailToast.svelte  ScopeLine.svelte
  TaskReviewPanel.svelte (task review, 3.8; reuses GitDiffViewer)
  ConnectionStrip.svelte  ConnectionsPopover.svelte
  StateOrb.svelte  HostTag.svelte  Monogram.svelte  MetaLine.svelte  rail-icons.svelte
lib/utils/   rail-nodes.ts  rail-projects.ts  inbox-items.ts  connection-summary.ts  desktop-menu.ts  monogram.ts
lib/stores/  rail.svelte.ts          lens, expansion, focus, scroll, width, pins
             rail-graph.svelte.ts    the one owner of the per-desktop node derivations, the structural cells and their splitters (2.5)
             rail-cells.ts           the pure projections a splitter compares (2.5)
             inbox.svelte.ts         items, order, cursor, snooze timers
             rail-marks.svelte.ts    one row per thread: incarnation and turn, return, seen/settled/snoozed, undo, persistence
             turn-index.svelte.ts    live turns, lastOutcome per process, onEnded seam (2.5)
             pane-observation.svelte.ts   measure(id): one geometry check at an ending, through a registered probe (3.1)
             restore-results.svelte.ts    one restoration result per process (3.7)
             agent-turns.svelte.ts    what the daemon last said about each agent's turns; the only source of agent turn state (3.7)
             prompt-acts.ts          answer acts by request id (3.6)
             rail-sources.ts         registration seam for component-owned sources (chat slots), with disposers
             task-reveal.svelte.ts
```

Existing files touched:

| File | Change | Phase |
|---|---|---|
| `stores/tasks.svelte.ts`, `stores/desktop-restore.ts` (579–583, 709, 1046), `components/Terminal.svelte` (~738–759), `components/TaskPanel.svelte` | durable task owner + host binding; `bindOwner`; a record without them is dropped; Dismiss wording (3.8) | **T0** |
| `stores/desktop-shared.ts` | `endExecution` (which also clears `backgrounded` on a real completion), `endedExecution`, `backgroundExecution`. `appendExecution` is unchanged | 1c-i |
| `stores/execution-actions.svelte.ts` | 9 `endTime` sites (494, 517, 569, 764, 806, 1118, 1187, 1230, 1260); `pending` in `execute` (329–342); `started` / `dropped` at the rename (1054–1060); `replaced` in `sm:exec:routed` (1111–1132); `turnIndex.finished` as the first statement of `onSmComplete` (1239) and of the `sm:exec:complete` handler (1173); the turn's `processId` as the route fallback in `onSmComplete` | 1c-i |
| `stores/execution-stops.svelte.ts` | 2 sites (214, 312) | 1c-i |
| `stores/desktop.svelte.ts` | 1 site (1049); `turnIndex.bound` in `recordInlinePtySession` (843); `finishedByWorkKey` first in the `process:exited` handler (~1202) | 1c-i |
| `stores/inline-pty-dock.ts` | the reorder in 2.5: tile first, `turnIndex.adopt`, then `retireExecution` (~91–116); a failed tile creation removes the tile and retires nothing | 1c-i |
| `stores/process-runtime.ts` | none: `turn-index` registers with the existing `onRetireExecution` / `onRetireProcess` | 1c-i |
| `stores/desktop-restore.ts` | 1 site (~1592, `hydrating`); `turnIndex.hydrate`; `restoreResults.settle` in the history callback (1556–1609) and beside the PTY verdicts (~1243–1259) | 1c-i (results used from 2b-iii) |
| `utils/transcript-restore.ts` | 1 site (89, `hydrating`) | 1c-i |
| `stores/process-activity.svelte.ts` | `statusCell` (with `since`) and `telemetryCell`; removal on forget/exit | 1c-i |
| `utils/goto-entries.ts`, `components/DockCard.svelte` | `gotoStateOf` and `DockCard` call `isBlockedBy`; `unverified` shown as can't-verify, not needs-input | 1c-ii |
| `utils/goto-entries.ts` | `nextNeedingInput` rewritten over `InboxItem`s | 2a |
| `stores/keybindings.svelte.ts` + help overlay + shortcut settings, `App.svelte` (`globalKeyDown`) | `rail` context, pre-emption, the three key rules (5.1) | 1c-ii |
| `stores/overlay-manager.svelte.ts` / `desktop-overlay.svelte.ts` | per-desktop reactive chat-slot membership, registered through `rail-sources.ts` | 1c-ii |
| `stores/connection.svelte.ts`, `host-desktops.svelte.ts`, `session-manager.svelte.ts` (`managersOn`), `components/OverlayStack.svelte`, `StatusBar.svelte` | `disconnect`, `reconnectHost(key, prefer?)`, listing retention, shared banner | 1d |
| `stores/ai-chat.svelte.ts`, the three chat components, `AiChat.svelte` | `blockedSince`, `promptOf`, stable attention source (2a); `[data-turn-end]`, the probe, turn-end transition carrying the turn id (2b-ii); act registration (2c) | 2a / 2b-ii / 2c |
| `stores/server-replace-prompt.svelte.ts`, `App.svelte` (dialog mount condition), `components/ConfirmReplaceServerDialog.svelte`, `utils/focus-trap.ts`; `stores/auth-prompts.svelte.ts` (B7 queue) | `dialogOpen`; Decide later; Esc closes without refusing; focus return (3.6) | 2a |
| `stores/rail-marks.svelte.ts`, `stores/restore-results.svelte.ts` (new) | thread rows, turn ids (2b-i); hydrate/reconcile behind the two barriers (2b-iii) | 2b-i / 2b-iii |
| `stores/agent-turns.svelte.ts` (new), `stores/process.svelte.ts` (`sendInput`: the `turnStart` option and a returned correlation id; `seq` to output listeners; `consumedSeq`; `whenRendered`), `components/ClaudeChat.svelte` (546, 1076; one more `process:error` handler for a refused input; spinner corrected on `process:replayed`), `components/AcpChat.svelte` and `components/CopilotChat.svelte` (`turnBegan` and the idles go to `agentTurns.apply`; `created` only without an attach target; a snapshot on `*:attached`; their input calls are unchanged) | the daemon's turn state through one `apply`, the output watermark, and a refused input shown where it was typed (3.7, B11) | 2b-ii |
| `components/ClaudeChat.svelte` | replay ends on `process:replayed` for its own claim epoch; `REPLAY_QUIET_MS` and the quiet timer deleted | 2b-iii |
| `components/ExecutionBlock.svelte`, `components/Terminal.svelte`, `stores/pane-observation.svelte.ts` (new) | `[data-block-end]`, the result line, the probe; layer and cover facts | 2b-ii |
| `stores/attention.svelte.ts` | export `isLookingAt`; `userPresent`; `mute` / `unmute` in `light()`; `rekeySource` | 2b-ii |
| `stores/agent-attachment.ts` | `recordAgentAttachment(…, restartOf?)` calls `ui:pref:rekey` and moves the attention source after the bind | 2b-i |
| `stores/tasks.svelte.ts`, `components/TaskPanel.svelte`, `TaskReviewPanel.svelte`, widget panel registration | task review mode and its states (3.8) | 2b-iv |
| `stores/environment.svelte.ts` | `setCwd` clears git fields | 3 |
| `theme/slots.ts` | `--on-attention` | 1b |

`live-shelf.svelte.ts` is **not** touched: it keeps answering "may this block be parked", and observation has its own targets (3.1).

Tidy-up in 1a: `hasConnectedRemotes` in the current sidebar is `$derived(() => …)`, a derived **function** (`DesktopSidebar.svelte:200`), and its one consumer calls it (`if (hasConnectedRemotes())`, 266), so it works today. v4 called it "always truthy"; that would be true only of a consumer that forgot the call. It becomes a plain `$derived` boolean so the next reader cannot make that mistake. No behaviour change.

---

## 9. E2E compatibility

### 9.1 Parity (uses / files in `tests/playwright`, counted excluding `node_modules` and reports)

| Selector / contract | Uses / files | v3 and v4 |
|---|---|---|
| `nav.sidebar` | 4 / 1 | kept on `Rail` root |
| `.tab-bar` | 21 / 7 | kept on the Sessions tree container |
| `.tab.active` | 8 / 2 | kept on `DesktopRow` root (`card tab active`) |
| `.sidebar .card.active` | 1 / 1 | kept (Inbox cards use `inbox-card`, never `card`) |
| `.tab-name` | 22 / 7 | kept; absent when collapsed |
| `.tab-close` (clicked with `force: true`) | 13 / 11 | kept: a `<span>` always in the DOM, `onmousedown` closes |
| `.tab-rename-input` | 9 / 3 | kept |
| `.tab-new` | 2 / 2 | kept |
| **`.state-indicator`** | 1 / 1 | **kept, always rendered** on the tile's badge slot, 12×12, with `state-idle` / `state-executing` / `state-error`. Idle is visually empty (transparent fill, no border) but has size and is not `visibility:hidden`, so `toBeVisible()` passes. `state-executing` comes from **`desktopStore.isDesktopExecuting`, as today, in every phase** (2.4). `sidebar-interactions.spec.ts:239–251` passes unchanged |
| `.unread-badge` | 2 / 1 | kept; **never rendered on the active desktop** (the spec asserts count 0 there) |
| `.collapse-btn` | 2 / 1 | kept |
| `.resize-handle` | 2 / 2 | kept |
| `.card-initials` | 1 / 1 | kept (the monogram tile, collapsed and expanded) |
| `.connection-badge` | 2 / 2 | kept on `HostTag`; absent for local; text never empty |
| `.detached-item` / `-list` / `-header` / `-action` | 5/5, 3/3, 3/3, 1/1 | kept inside "Closed here" |
| `desktopSidebar()` fixture | 11 / 5 | unchanged |
| `[data-testid="sidebar-desktops-empty"]`, `sidebar-retry` | 0 / 0 (exists in the component) | kept (4.4); a new spec covers loading and Retry |
| **click a desktop row → it becomes active** (never toggles) | throughout | kept |
| **double-click the name → rename input** (`desktops.spec.ts:61,80`, `desktop-persistence.spec.ts:71`, `sidebar-interactions.spec.ts:205`) | 4 | kept |
| **chevron → toggles expansion** | new | new test; the chevron is a separate hit target from the name |
| `Control+b` collapse; collapsed shows `.card-initials`, no `.tab-name` | 1 | kept |
| sidebar width `toBe(200)` (`sidebar-interactions.spec.ts` ~150–167) | 1 | **migrated** in 1b (default 264) |
| `host-item`, `host-status`, "New desktop on" (`host-desktops.spec.ts`) | 3/1, 1/1 | **migrated** in 1d (9.2) |

`.card-header` was in v2's table by mistake: it is the right rail's (`stalled-requests.spec.ts:192`). Removed.

This table is a **specification of parity, not a demonstration of it**: the existing specs passing unchanged is acceptance for phases 1a and 1b. Two additions to that acceptance: the `.tab-bar` fixtures still find the desktop list after switching lens and back, and after a reload with a non-Sessions lens selected **Decision: the fixture navigates.** `desktopSidebar()` (`tests/playwright/fixtures/index.ts`) selects the Sessions lens before it returns the list, so specs drive controls a user can see; the Sessions tree is not kept mounted behind another lens for the tests' sake. **Every helper that reaches the list goes through it**: `expectActiveTabOn()` queries `.tab-bar .tab.active .connection-badge` directly today **and then checks the foreground process's host in `.status-bar .connection-indicator .connection-label`** (`fixtures/index.ts:163–184`; the second check exists because a desktop badge names the first remote process, not the foreground one). Both checks are kept. The shared `tabs()` helpers query `.tab-bar` the same way; 1b audits `tests/playwright/fixtures/index.ts` for each `.tab-bar` / `.tab` query and routes it through one `sessionsList()` that selects the lens first, and E2E starts every page on the Sessions lens (the lens is a stored preference; the fixture sets it), so a persisted Inbox or Projects lens cannot strand a helper.

### 9.2 `host-desktops.spec.ts` rewrite (1d)

Open `[data-testid="connection-strip"]` → `[data-testid="connections-popover"]` has `[data-testid="host-row"][data-connection-key]` with counts → its "New desktop on <host>" creates the desktop. Unattached desktops are `.host-item` rows in `[data-testid="not-open-host"][data-connection-key]`; `host-status` moves to the popover row.

### 9.3 New tests

Unit: `execution-end-writer` (both hygiene rules, 2.5), `turn-index` (the lifecycle paths in 2.5, including **background → `sm:complete`**, **a completion before its start**, **dock adoption** and **a failed tile creation**), `rail-nodes` (identity preservation, interruption override, no duplicate for an interruption), `inbox-items` (order stability, one-host-one-card, eligible vs blocked), `rail-marks` (turn ids, stale undo, late grace callback, a measurement that resolves after the next turn started, the reconcile table, a refused write equal to `current` counted as applied, the open-row limit and a summary that never absorbs a failure), `rail-graph` (`sync`: one entry per desktop id, disposed with it; no derivation-count assertion here, 2.5), `agent-turns` (**a message applies only with a greater `stateVersion`**: a stale running snapshot after a completion, a pre-overflow snapshot after `uncertain` was set, a repeated idle and a late `began` are each dropped; **only a live `began` creates a mark**: a snapshot of `{4, 4}`, `{2, 1}` or `{1, 0}` with no row writes nothing; **no baseline, no application**: a `began` or `ended` before the first snapshot is held as one record, the highest version wins, the 33rd key evicts the oldest, `forget` drops it; **an attach's synthesized `created` sets no baseline**: attach to `{4, 4}` with journalled `turnBegan` and idle records and no mark files nothing; `created` then `began` writes a mark; `invalidate` makes `stateOf` undefined and removes the baseline), **reconcile** (the table in 3.7 row by row: mark at 1 with `{2, 1}` → mark at 2, no return; then `{2, 2}` → one return for 2; the same with marks hydrated after the state; mark at 2 with `{2, 1}` → nothing; mark at 1 with `{2, 2}` → one write, one return for 2; mark at 1 with `{3, 3}` → one return for 3; a settled row with any state → nothing; an open return with any state → nothing; **hydrated running turn → completed snapshot → matching live idle, and the reverse order: one return each way**), the **task turn encoder** (`workerTurn` 2²⁰ − 1 encodes and sorts below `(gen + 1, 0)`; 2²⁰ throws; the task row reconciles against its current worker by the same table), `the **pending measurement** (an `ended`, then a `began` for the next ordinal inside the 2s wait: the wait resolves and files nothing; the same without the `began`: one return; a same-version snapshot during the wait changes nothing), the agent rows (`uncertain` running → can't verify with Open; an uncertain outcome → "may have finished", never "finished"; `errorReported` → "error reported · still open", then stalled; a running turn with no mark → the tooltip suffix), `ClaudeChat` refused input (an error with this chat's prompt id: reason line, the prompt back in an empty composer, a non-empty composer left alone, `isProcessing` from `agentTurns`; an error with another chat's id: nothing; a restored chat does not read it as a failed reattach), `whenRendered` (resolves on `consumedSeq`; the bound; hidden and unsubscribed decided at once), the dock test's **one `process:attach`** (2.5), `restore-results` (unresolved creates nothing), `tasks` (owner and host persisted; restore never takes the first session; a record without them is dropped), `connection-summary` (preferred manager first), `rail-projects` (URL normalisation, out-of-order identity, same-name repos), contrast, the mounted **derivation-count** test (2.5), including **the structural-cell cases on desktop B with A untouched (process fields, process add and remove, task create, update and remove, panel, interruption, host), each with Inbox selected, with Projects selected and with the rail collapsed, asserting derivation counts, splitter passes and cell writes, the rendered content, and that A's nodes are the same objects**; `rail-cells` (each projection; equal input gives an equal cell and no write; an in-place task mutation shares no object with the cell), the width fixture (7.7), the request-well fixture (no clipped well, no split flag/value pair, no broken token that fits a line, text content equals the request).

Mounted (real layout): the `pane-observation` cases in 3.1, first among them the fully visible chat whose geometry does not change and the tall block whose result line is inserted by its ending. The **rail-graph** acceptance in 2.5 (Inbox selected, Projects selected, rail collapsed).

Backend (xUnit, with `TempStore.Create()`): B8 — the decision table in 3.7 row by row (same turn, later turn, stale turn, other incarnation, tombstone, rekey source), **a later turn applied with an equal and with an earlier timestamp**, the rekey's `(toInc, 0)` and the first resumed turn replacing it, **a re-key repeated after a lost reply changing nothing, a re-key onto a destination that already holds turn 1 leaving it at turn 1**, **a task given a new worker without a resume** (the old worker left turn 7; the new worker's turn 1 replaces the row because `workerGen` rose; a late write for the old worker's turn 8 is refused as stale), the tombstone's prune, `rekey` with and without a destination, `delete` refused outside `inbox.`, the list's rows and `maxSeq` from one transaction, a write racing a list. B9 — empty replay, **old and new chunks in one backing page**, continuous concurrent output, eviction past the cutoff (`gap`), replacement attach, transport failure (Linux tier for the pipes path); both id-spaces' pump contract tests unchanged. B11 — `AgentTurnState`: begin, end, **a begin while a turn is open changing nothing and bumping nothing**, exit ends the open turn, `End` with no open turn changing nothing; **`stateVersion` rises by one on begin, end, `uncertain` set and `errorReported` set, and on nothing else**; `End` clears both flags and carries `uncertain` onto the outcome; `NoteFailure` then `End('done')` storing `failed`; the next `Begin` clearing it so the following turn ends `done`; a duplicate idle changing nothing and carrying the old version. ACP: `turnBegan` after `created` and before the turn's first delta; `acp.idle` carrying the state; a thrown `session/prompt` ending `failed`; the state on `acp.attached` and `acp.list`, through the bridge and through `LocalAcpChannel`. Copilot: **the two begin sites; a delta with no open turn beginning nothing**; the three end sites; a send that answers an input request beginning nothing; **send succeeds → `SessionErrorEvent` → idle gives one `failed` completion; `SessionErrorEvent` with no idle leaves the turn open with `errorReported` in every snapshot**; ACP: **a `StartTurn` racing the end of the previous turn: the idle is queued before the `turnBegan`, and carries the state `End` produced**. Pipes: **a result line split across two reads**, two records in one read, a CRLF-terminated result, a result-looking string nested inside another record (not an ending), a line over the cap (the open turn becomes `uncertain`, with a new version, and ends on the next result as uncertain), **the `/claude` table in 3.7 row by row with a scripted child: a `turnStart` on an open turn (bytes reach stdin, nothing announced, `queuedStart` set); the next result (`ended` for the open turn, then `began` for the next ordinal with `uncertain`); a further result (ends it, `uncertain` on the outcome); no further result (stays open and uncertain in every snapshot); a `turnStart` after that with no turn open (a clean, certain turn); no ordinal skipped or reused**, **a write that throws before the pipe (nothing begins) and one that throws from the write (never retried; `uncertain`)**, `turnStart` ignored on a PTY, a permission answer and an interrupt beginning nothing and not taking the state lock, **a snapshot taken while a write is in flight never shows the turn**, **a mock CLI that answers at once: the result is kept as `earlyResult`, and `began` then `ended` leave in version order**, **two threads appending to one process's `process.turn` chain: delivery order equals version order**, `outputSeq` equal to the sequence of the chunk holding the result's newline, the assembler never constructed for a PTY; **pipe-level, on the Linux tier (the Windows gate skips the PTY and pipe tests): (1) a deterministic child that, on its first prompt, writes a result followed by more than a pipe buffer of stdout before it reads stdin again, given a second prompt larger than the pipe: stdout keeps draining, the turns come out in order (turn 1 ended, turn 2 begun uncertain, then ended) and the test finishes inside its bound; (2) a child that never reads stdin and a `turnStart` larger than the pipe: `sm.listProcesses` answers, and `process.attach` for another process on the same manager answers, while the write is blocked; (3) killing that child releases the writer, the input request fails, and no turn begins; (4) a result that arrives while the write is still blocked, with and without a turn open**; a turn that begins and ends with no client attached is reported whole at the next attach. `OutputNotificationFrame`: the pipes frame carries `seq`, the PTY frame and the drop marker do not (golden tests). `ProcessHandler`: a refused `process.input` carries the request's correlation id, the process id, and `held-elsewhere` with the holder or `not-found` when the daemon said so. **Through the real page → GUI → daemon path** (the E2E tier with the mock agents): one prompt advances the ordinal by one; a permission answer by zero. B10 — a diff larger than the capture cap still inventories every path; `no-merge-base` and `git-failed` are distinct; one oversized patch is `partial`; more than 2,000 paths reports `listed` and full `totals`; `pathPrefix` narrows the listing to a subtree and is contained like any other path; a file changed between the two listings yields one row and consistent totals; a request without the task's `taskId` binding is refused as `git.diffSinceBase` is today; path containment through `ResolveContainedChild` (the security suite).

E2E (multi-desktop where the rule applies):
- **task binding (T0):** two tasks on different hosts in one desktop → reload with reversed connect order → each reviews its own patches and opens its own worker; reattach; owner gone;
- **task worker → dock → exit → reload:** a task's worker terminal is docked while running, exits, and the page is reloaded → **exactly one** ending and one return on `pty:<daemonProcessId>`; before the reload **Open worker reaches the exited tile**; after it the tile is gone, the row has no Open worker, and **Open reveals the task with its outcome and Review changes**;
- **background → completion:** a real command that runs longer than 5s (`sleep 8; exit 0`, and again `sleep 8; exit 3`) is backgrounded, the user switches to another desktop, and it finishes → its Working row leaves, **one** To-review row appears with its outcome ("finished", "failed · exit 3"), and its block's header shows `✓` / `✗ 3` instead of "(backgrounded)". After a reload: still exactly one row, no duplicate;
- **agent turns across a reload** (each of `/claude`, ACP and Copilot, with the mock agents): turn 1 completes and is settled → turn 2 is started and is still answering → reload → **no return is filed** and the thread is in Working; turn 2 then completes → **exactly one** To-review row. Repeated for `/claude` with enough output between the turns to evict turn 1 from the ring (`gap: true`), and with the mock CLI writing turn 2's result line in two writes;
- **a snapshot is not an event** (each agent): (a) a conversation with several finished turns and **no mark** → reload → no return, and none after a second reload; (b) a return that was **settled** → reload → still settled, not re-filed; (c) a turn **working** at reload time that ends while the page is away → **one** "finished while you were away"; (d) the mock agent completes the turn while the attach is in flight and the marks request is held back by the test → **one** ending, and no row for any earlier turn;
- **both ordinals** (each agent): a working turn-1 mark; with the page closed the mock agent ends turn 1 and begins turn 2; open the page during turn 2 → **no return for turn 1**, the thread is in Working; turn 2 ends → **exactly one** To-review row. Repeated with the marks request held back until after the attach, and with one more reload before turn 2 ends. Then the variant where turn 2 has also ended before the page opens → **one** return, for turn 2;
- **an overlapping prompt is delivered and never reported finished on a guess** (`/claude`, with a mock CLI that ignores the interrupt): send A → Stop → no result within 5s → the chat settles locally → send B → **the mock CLI receives B on stdin** → switch to another desktop → the CLI writes A's result while still working on B → the thread is in Working as **"can't verify" with Open**; it is **not** in To review as finished, and it never was at any poll. Then (a) the CLI writes a second result → one To-review row reading **"may have finished"**, not "finished"; (b) the CLI writes nothing more → still "can't verify · Open". **Each repeated with a reload** after A's result: the same rows, from the daemon's state. Then a further prompt after (a) is an ordinary certain turn: Working with the arc, then "finished";
- **a refused input is shown where it was typed** (`/claude`): (a) the mock CLI exits, and before the page hears of it a prompt is sent → the chat says it was not sent, **the prompt is back in the composer**, no spinner; (b) the same chat attached in a second window, a prompt from the first → "attached in another window", prompt back, the pane's held-elsewhere marker shows; (c) with a `/claude` chat open on a second desktop throughout: its transcript, composer and spinner do not change in (a) or (b);
- **watched or not, measured at the right moment** (`/claude`, with a mock CLI and a test hook that delays output delivery): for each of *an immediate result*, *a result line written in two writes*, *output delivery delayed 500ms behind `process.turn`*, and *a completion during an attach replay*: with the chat open and its end in view → **no return**; with the chat scrolled into history, on another tab, or the delay past the bound → **exactly one**. The Working count drops when `process.turn` arrives in every case, before the delayed output does;
- **a Copilot turn that fails after its send**: the mock SDK accepts the send, raises a turn-level error, then idle → **one failed** To-review row, and a snoozed thread wakes; the next prompt completes normally → "finished", with no failure carried over. Repeated with the idle delivered twice and with an older list reply delivered after the completion;
- **watched:** a watched 6-second command creates no Inbox row; a fully visible chat that finishes creates none; the same command creates one unseen row with: another desktop active; **only one pixel of the block in view**; **only its header in view**; **output in view but the end below the fold**; an editor overlay over the terminal; the work in a background split pane. A tall block tailed to its end creates none and shows its result line, before and after a reload;
- settle three → reload → still settled; finish → reload at once; two consecutive turns; stale Undo after a new turn; **two windows on one thread** (one row; both saw the start → one working mark; a window that missed the start has its stale return refused); restore while still working; start a tracked command → close the GUI → it ends → reopen → exactly one unseen row; **delayed history**; **failed history → no row, and "Working n · 1 can't verify"**; **a `/claude` replay that pauses 3s**; **a completion arriving during restore**; resume keeps the row; a failed restart keeps it under the old key;
- two prompts on two desktops answered from the Inbox, each reaching its own agent; a stale click after replacement does nothing; double click; late failure; Enter never approves; **a request with a token wider than the well shows every character, and Copy command yields the original string**;
- snooze a blocked item: tab badge and OS escalation off, orb still on the leaf, "1 waiting on you"; switch tab and blur → no relight; a new episode wakes it; expiry with no output lights it;
- **dialogs:** a credential request while the Inbox is open → the dialog has focus and the card is status only; a replace question → **Esc** → the dialog closes, **no host is refused**, the card shows the time left and Show dialog → Show dialog → Replace; a question left alone expires into "kept its older server · Replace now"; a second question arriving while the first is put off reopens the dialog; focus returns to where it was;
- task review: the cases in 3.8;
- **empty pinned project, keyboard only** (6.3), with the host reachable and unreachable;
- close a desktop with a working agent: the toast says so; the Closed-here row shows the recorded state (B6a);
- keys: `Ctrl+W` on a child row closes nothing and announces once; native editing in the filter;
- fixed rows: a toast while the scope line is showing replaces it; save-failed outranks the scope line;
- `rail-connections`, alone and last: disconnect → reconnect for **WSL** and for **SSH**; **two desktops on one host, Reconnect from desktop B's banner, B's manager is the one sent**; stale listing retained.

Release gates that are not automated: the rail beside a real busy terminal and a populated right dock, both themes (1b); a keyboard and NVDA walk of the three lenses (1c-ii, 2a); the arcs, halo and existing `StateRing` animations together (5).

---

## 10. From T3 Code: taken and not taken

Taken: an inbox you empty; sections by what you owe; order by when it returned, never re-sorted under the cursor; settle as an undoable human act; seen ≠ settled ≠ answered; working-exit grace; snooze that wakes early; auto-settle only when idle and never while blocked; project as a second grouping; never approve blind.

Not taken: pinned/hand-ordered threads (desktops already carry manual order); PR-merged auto-settle (no PR model); sweep-select (Settle all seen covers this scale); usage-limit status (not observable); server-synced marks (B5, later); push notifications; threads as primary navigation (Sessions stays default).

Departure from T3 in v3: T3 lists every finished thread; here a **watched** ending is not listed, because this is a terminal — most work ends in front of you, and listing it would make the Inbox a log.

---

## 11. Backend work

| # | Need | Size | Blocks |
|---|---|---|---|
| B1 | `RepoIdentity` capability; delivered as `repo` on the per-command completion payload and on `sm.connect`, with the session's command sequence; daemon-side URL and path normalisation (Windows paths as well as Linux). The producer is `SmRpcHandler.SettleAsync` (`SmRpcHandler.cs:873`); the GUI's forwarding of `sm.complete` and the frontend payload in `session-manager.svelte.ts` change with it. The repository read happens **outside** the execution's completion-report lock | medium | Projects |
| B2 | chat launch cwd in the agent attachment `payload_json` | small | agent project binding after reload |
| B3 | `connection:stateChanged` carries a reason for a user-initiated disconnect | small | "Disconnected by you" wording only |
| B4 | *(contingent)* by-key reconnect that can acquire a bridge with no live session manager; keep the last config after a user Disconnect | small–medium | Reconnect on a host with no session manager. Not needed while "nothing to reconnect" stays rare |
| B5 | *(later)* daemon-owned Inbox marks so two windows agree live | medium | nothing in v7. B8 makes two windows converge on one row per thread; it does not push changes between them |
| **B6a** | `desktop:close` carries a close summary (counts of live and blocked children, by kind); the layout service stores it on the desktop row (one nullable column, a migration) and returns it with the detached list | small | the Closed-here row's "1 agent was working". **Ships with the close toast, 1c-ii** |
| **B6b** | agent journals report **blocked** sessions for detached desktops (`*.list` gains a blocked flag + request summary) | medium | Needs-you for closed desktops. **After 2b-ii is acceptable; before the Inbox is called complete (2d)** |
| B7 | `auth:required` carries `connectionKey` (and the replace question its host) | small | naming the host on a credential card; two hosts at once; credential queue |
| **B8** | Preference rows with enforced semantics (3.7). `ui:pref:set { key, value, inc, turn, rev, by }` decided by the table in 3.7 (one transaction under the store's existing connection lock: read the row, decide, write), answered through `MessageSender.Reply` (`{ applied, current? }`); **no timestamp is compared**; `ui:pref:delete` as a tombstone that keeps the `inc` and `turn` it deleted, **accepted only under `inbox.`**, pruned after 7 days at start; `ui:pref:rekey { from, to, toInc }` in one transaction: a moved row is re-stamped `(toInc, 0)`, an existing destination wins untouched, the source is left as a tombstone with `moved_to`, and a repeat is a no-op; `ui:pref:list { prefix, afterSeq? }` correlated, a key range, with rows and `maxSeq` read in one transaction. Seven nullable columns on `ui_preferences` (`inc`, `turn`, `rev`, `writer`, `seq`, `deleted_at`, `moved_to`) and a one-row counter, one additive migration. Existing uncorrelated messages keep working for today's callers, whose rows have none of the new columns. Files: `UiPreferencesHandler.cs`, `SessionStore.cs` (+ migration), tests | small–medium | marks (2b-i) |
| **B9** | The replay boundary for `process.attach` (3.7). `DetachOutputRing.TryPeekRun` gains a `throughSeq` bound. `PtyOutputPump.cs`: capture `replayCutoff` and the claim epoch under `_lock` when a claim is taken; while the marker is owed `TakeNext` bounds the run at the cutoff, and once nothing at or below it is undelivered the next frame is `process.replayed { processId, watermark, claimEpoch, gap }`, sent through `TrySendAsync` and committed (epoch-checked) before any newer chunk is selected; `gap: true` at once when eviction passed the cutoff; a failed send stays owed; a new claim supersedes it. `ProcessRpcHandler.cs`: `claimEpoch` on the attach reply. `BridgeNotificationRouter.cs` (forwarded-method list), `ProcessHandler.cs`: forward as `process:replayed`. `ClaudeChat.svelte`: end the replay on the matching epoch; delete the quiet timer. Six pump tests plus the two existing contract suites | small–medium | `/claude` reconcile (2b-iii) |
| **B10** | Task review's data (3.8). `GitStatusService`: `GetChangesSinceBase` (merge-base, `diff --name-status -z`, `diff --numstat -z`, `ls-files --others --exclude-standard -z`; **one reply**, at most 2,000 listed paths, an optional `pathPrefix` passed as a pathspec, name-status as the list with numstat joined by path, totals from the joined listing, `complete: false` if a listing hit the capture cap) returning a typed result (`ok` / `no-merge-base` / `git-failed`); `GetDiffSinceBase` returns the same typed result and a per-path `partial` flag instead of `null`. `GitTypes.cs` (DTOs), `GitRpcHandler.cs` (`git.changesSinceBase`, with the same `taskId` worktree check as `git.diffSinceBase`; contained paths), the GUI's `GitMessageHandler` (`git:changesSinceBase`), `tasks.svelte.ts` (`diff` → `changes` + per-path `patch`, both sending `taskId`). Tests in the git security suite | small | task review (2b-iv) |
| **B11** | **The daemon owns agent turn state** (3.7). `AgentTurnState` in `BeagleTerm.Core` (`turnOrdinal`, `completedOrdinal`, `lastOutcome { ordinal, outcome }`, **`stateVersion`**, `uncertain`, `errorReported`; one open turn; **a lock that guards fields only: no I/O under it**; notifications enqueued under it and written outside). **Daemon:** `Core/Acp/AcpService.cs` (`Begin` in `StartTurn`; `RunTurnAsync` ends the turn where it clears `TurnInFlight`, with `failed` when `session/prompt` threw; a `TurnBegan` event; `SessionIdle` unchanged in order), `AcpRpcHandler.cs` (`acp.turnBegan` through `SendGated`; the state on `acp.idle` at 84, `acp.attached` at 567, `acp.list`), `LocalAcpChannel.cs`; `CopilotRpcHandler.cs` (one begin helper for 322 and 573, followed by `copilot.turnBegan`; **not** the delta site at 866; one end helper for 330, 581, 921; **`NoteFailure` at `SessionErrorEvent`, 931–942**; the state on `copilot.idle`, `copilot.attached`, `copilot.list`); `ManagedProcess.cs` (**a line assembler in the pipes read loop**, after `_pump.Append` and outside its lock; the result-line test; overflow sets `unknown`; exit ends the open turn), `PtyOutputPump.cs` (`Append` returns the chunk's sequence), `OutputNotificationFrame.cs` (**`seq` on pipes frames**), `ProcessRpcHandler.cs` (`turnStart` on `process.input`: **never refused**; pending-start, write outside the lock, commit; `queuedStart` and `earlyResult`; **a per-process outbound chain for `process.turn`**; the state on the `process.attach` reply and on `sm.listProcesses` rows; the new `process.turn` notification with `outputSeq`). **GUI:** `ProcessHandler.cs` (forward `turnStart` at 276; **pass the refusal's code and holder at 279**; map `process.turn`), `RemoteAcpChannel.cs` and `LocalAcpChannel.cs` (map `acp.turnBegan`), `AiChatMessageHandler.cs` (map `copilot.turnBegan`). No reply changes anywhere. **Page:** `stores/agent-turns.svelte.ts` (new), `process.svelte.ts` (the `turnStart` option, **a correlation id on `sendInput`**, `seq`, `consumedSeq`, `whenRendered`), `ClaudeChat.svelte` (two call sites; **the refused-input handler**; spinner corrected on the replay marker), `AcpChat.svelte` and `CopilotChat.svelte` (two handlers each). In memory only; nothing is written to a transcript header. No schema | **medium** (three agents, one new parser, one new frame field; smaller than v8's because no request or reply changes) | agent and task thread marks (2b-ii). Terminal and command threads do not need it |

**B8, alternative considered:** a dedicated `inbox_marks` table. Rejected for now: with one row per thread and one conditional write, a table adds a second schema for the same semantics. Revisit with B5.

Frontend-only, easy to mistake for backend: `connectionStore.disconnect`, `reconnectHost`, listing retention, `blockedSince`/`promptOf`, per-id activity cells, the turn index, `endExecution`, `paneObservation`, `restore-results`, `attentionStore.mute`, task review, the task owner binding (T0), the dialog changes.

---

## 12. Phases

| Phase | Content | Acceptance |
|---|---|---|
| **T0** Task binding | Durable owner + host on tasks, `bindOwner` on both connect paths, the resolver without its first-process fallback, durable worker key, records without an owner dropped, Dismiss wording (3.8). **A fix to today's task feature; no rail UI** | the binding E2E (two hosts, one desktop, reversed connect order; reattach; owner gone), **driven through what exists at T0**: `TaskPanel`'s own diff (`taskStore.diff`, today's `git:diffSinceBase`) and its worker link. Neither the rail nor B10 is needed to prove the binding |
| **1a** Extraction | Only what the **current** UI uses: `desktop-menu.ts`, `NotOpenSection`, the desktop-level aggregate, `hasConnectedRemotes` as a plain boolean. No node model, no new store. Zero visual change | every existing spec green and untouched |
| **1b** New desktop rows | `DesktopRow`, `Monogram`, `HostTag`, `StateOrb`, `MetaLine`, tokens + `--on-attention`, icons, width rules, measured header, the 1b rows of the state table (4.4); `desktopSidebar()` selects the Sessions lens. Still no child rows; `.state-indicator` reads `isDesktopExecuting` | parity table 9.1 (only the width literal migrates); contrast tests; width fixture; `sidebar-desktops-empty` spec. First visual check against the real terminal and right dock |
| **1c-i** Lifecycle | the operations in 2.5: `endExecution` / `endedExecution` / `backgroundExecution` and the 14 sites, rename and replace calls, `pending` at the submit site, `finished` as the first statement of **`onSmComplete`** (and of the `sm:exec:complete` handler) with the route fallback, `finishedByWorkKey` in `process:exited`, **the dock reorder and `adopt`**, retire hooks, both hygiene rules; `turn-index` (written, read by nothing visible); `statusCell` / `telemetryCell`; `restoreResults.settle` written (read by nothing yet). **One visible change: a backgrounded block shows its real outcome when the command ends**, instead of "(backgrounded)" for ever | every existing spec green and untouched; the lifecycle unit tests incl. background → `sm:complete`, a completion before its start, dock → exit and a failed tile creation; an E2E for the backgrounded block's badge (success and non-zero); the hygiene tests in the gate |
| **1c-ii** Children, tree, keys | `rail-nodes`, **`rail-graph`** (the derivation owner, 2.5), `NodeRow`, child rows for processes, PTY tiles, turns, tasks **and chats**, tree roles, `isBlockedBy` + `gotoStateOf` + `DockCard`, the `rail` key context with the three rules and the first-press announcement, focus recovery, the close toast with B6a, "last command failed", fixed-row slots | derivation-count test and the rail-graph acceptance (other lens selected; rail collapsed; desktop removed); axe mounted with children; keyboard + NVDA script; key-routing tests (5.1) |
| **1c-iii** Filter and announcer | pinned filter button, filter field and results, no-match state, the live-region announcer | filter E2E; announcer rate test |
| **1d** Hosts | `connection-summary.ts` shared with `OverlayStack`, host note rows, strip + popover, removal of the host sections, `disconnect`, `reconnectHost(key, prefer?)`, listing retention | rewritten `host-desktops.spec`; `rail-connections` (WSL + SSH + two desktops on one host, from B's banner); what session managers see after `connection:detach` is established and asserted; **the existing multi-desktop specs run unchanged beside the new fixtures**; the reconnect act stays pending past `sm:reconnect`'s first acknowledgement, which only says an attempt started (`SmReconnectHandler.cs:87–101`), until the session is usable |
| **2a** Read-only Inbox | `inbox-items`, sections, cards with **Open only**, pulse, `nextNeedingInput` rewrite, `blockedSince`/`promptOf`, credential queue (B7), the dialog changes (3.6), scope line, lens tooltips and the first-run line. To review holds only interruptions and notices until 2b | ordering/dedup unit tests; two-desktop E2E reaching the right thread by Open; the dialog E2E |
| **2b-i** Storage | `rail-marks`: thread rows, turn ids, settle / seen / undo for the items 2a already shows (interruptions and notices; a host incident's settle is in memory), the Settle hint, `ui:pref:rekey` from `recordAgentAttachment`; B8. **No working marks are written yet** | the persistence tests (3.7); settle → reload; stale undo; rekey; two windows on one row |
| **2b-ii** Watched, and returns from live endings | `pane-observation` and the probes, `[data-block-end]`, `[data-turn-end]`, the result line; the **producers**: a working mark at turn start, the ending's one write, `turnIndex.onEnded` consumer, the agent end transition (`agentTurns.apply` → pending measurement → reconcile, 3.7; there is no agent event API); present-again; snooze + `attentionStore.mute`; Inbox-zero flourish. **Working marks found at page load are held, not acted on, until 2b-iii**: they are not shown, not rewritten and not pruned (pruning already requires a restoration result, 3.7), so the rows a 2b-ii build leaves are exactly what 2b-iii reconciles. Work that ends while the GUI is closed files no row yet, which is today's behaviour, and nothing is guessed. Agent and task marks need **B11**. **If 2b-ii ships before B11: a finished agent turn files no To-review row and writes no mark**; the agent is listed in Working from its live activity state, as in 2a, and simply leaves when it goes idle. The Inbox says so while it is true: the scope line reads "Commands and terminals only · agent turns aren't tracked yet" in place of its usual text, and the release note says the same. The line and the gap go away with B11; nothing a pre-B11 build wrote has to be repaired, because it wrote nothing for agents | the watched cases (3.1), mounted; background → completion; snooze / attention tests |
| **2b-iii** Restore and reconcile | `restore-results` consumed, the two barriers, the reconcile table, "can't verify" in Working, `process:replayed` (B9) | delayed / failed history; replay pause; completion during restore; finish-then-reload; closed-GUI completion; the dock → exit → reload E2E |
| **2b-iv** Task review | `TaskReviewPanel`, its states and focus rules; B10 | the task review cases in 3.8, including the failed inventory, the list past its limit and the three per-file states; a keyboard and NVDA walk from the To-review row through loading to the file list |
| **2c** Inline approval | `prompt-acts`, option buttons, replaced/failed states, ACP completeness, the well's wrapping rules | its own review; stale-click, remount, double-click, late-failure E2E; the over-long-token case |
| **2d** Inbox complete | B6b: blocked work on closed desktops enters Needs you | closed-desktop blocked-agent E2E. Until 2d the Inbox is described as covering open desktops only, in the UI and in release notes |
| **3** Projects | B1, B2, `rail-projects`, pins, `setCwd` fix, the parent-row contract and the empty pinned project (6.3), leading chevrons, "New task…" on a checkout, the connect-then-continue act and the checkout chooser | worktree / `cd` / ordering tests; Linux tier for the daemon handler; a keyboard and NVDA walk that launches a session from an empty pinned project and a task from a disconnected checkout |
| **4** New destructive actions | "Shut down all on host" and similar | each its own confirm + E2E |
| **5** Polish | collapsed peek, remaining motion, one live check of the arc, halo and count transitions together in a busy rail | reduced-motion + dormant checks |

**Dependencies.** A phase needs everything in its row to have shipped; nothing else.

| Phase | Needs | Backend | Why |
|---|---|---|---|
| T0 | — | — | fixes existing behaviour; everything that shows a task's host or opens its review stands on it |
| 1a | — | — | |
| 1b | 1a | — | |
| 1c-i | — (independent of 1a/1b) | — | a refactor under existing specs; can land first |
| 1c-ii | 1b, 1c-i, **T0** | **B6a** | child rows read the turn index; task rows show a host; the close toast needs the stored summary |
| 1c-iii | 1c-ii | — | the filter lists nodes |
| 1d | 1c-ii | — | host notes are child rows |
| 2a | 1c-ii, 1d | B7 for two remote hosts | items are projected from nodes and connection state |
| 2b-i | 2a | **B8** | storage semantics are enforced at the backend |
| 2b-ii | 2b-i, 1c-i | **B11** for agent and task threads | it produces the marks and returns; it needs somewhere to write them, and the daemon's turn state for each agent |
| 2b-iii | 2b-ii | **B9** for `/claude` | reconcile reads working marks, so their producers ship first |
| 2b-iv | 2b-i, T0 | **B10** | the review opens from a To-review row, needs the task's own host and a complete file list |
| 2c | 2a | — | does not need any 2b phase |
| 2d | 2b-ii | **B6b** | |
| 3 | 1c-ii, T0 | B1, B2 | does not need 2a–2d |

**What an agent row does in each phase, before and after B11.**

| Phase | Agent rows | Needs B11 |
|---|---|---|
| 1c-ii | child rows under their desktop, with the live activity state the chat shell already computes (needs you, working, stalled, ready) | no |
| 2a | a blocked agent is a Needs-you card with Open; a working one is listed in Working. Nothing is filed when a turn ends | no |
| 2b-i | unchanged. Interruption and notice rows can be settled; agents have no stored row yet | no |
| 2b-ii without B11 | **unchanged from 2a**: no return when a turn finishes, no working mark, and the scope line says agent turns are not tracked yet | — |
| 2b-ii with B11 | a turn's start writes a working mark; an unwatched ending files one To-review row; a watched one files none | yes |
| 2b-iii | after a reload, reconcile files "finished while you were away" from the daemon's turn state, or shows "can't verify" | yes; plus B9 for the `/claude` transcript on screen |
| 2c | inline Allow / Deny on the card | no |

- The turn index does not depend on persistence: `onEnded` is a seam with no subscriber until 2b-ii.
- 2b is four phases in a line, except that 2b-iv needs only 2b-i. **Each one ships alone**: 2b-i settles what 2a shows; 2b-ii adds live returns and states its limit (nothing is reconciled after a reload yet); 2b-iii removes that limit. v5 let reconcile ship before anything wrote a working mark.
- Each phase ships alone. 1a is honest about being small.

---

## 13. Open questions

Decided and no longer open: the result line ships, as a property of any block taller than its pane; file status comes with B10's inventory; no path exists for records written by older builds; marks are one preference row per thread under B8; the credential dialog gets no "Decide later"; the replace-server question is answered in its dialog only; `sm:reconnect` is the primary reconnect path and B4 stays contingent; a watched failure does not enter To review.

Still open:

1. `USER_PRESENT_MS` (2 minutes) and the 60s "present again" window are provisional, internal, clock-injected constants. Both err toward an extra row. Check them against real reading and tailing before either becomes a setting.
2. **B11 for `/claude`**: the chat marks which write starts a turn and the daemon recognises the end from the CLI's `result` line. Two things about the CLI's stream were not inspected. The field names that say whether a result was a success decide a detail. **Whether the CLI answers a message sent during a turn with a result of its own** decides how often an uncertain turn clears by itself (3.7): if it folds queued input into one result, a chat that overlapped stays "can't verify" until its process is restarted. Neither changes the design; the second should be measured before B11 ships, because it decides whether a "start clean" action is worth adding.
3. One `sm:reconnect` for the caller's manager, then the stragglers: confirmed or replaced by the two-desktops-one-host test in 1d, which also asserts that host-level feedback stays pending until both sessions are usable.
