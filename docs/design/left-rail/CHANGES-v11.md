# Changes in v11 (round 11)

Round-10 scores: Fable UX 9, dev 8, appearance 9; sol UX 8, dev 8, appearance 9.

Read in full: `r10-fable-developer.md`, `r10-sol-developer.md`, `r10-sol-ux.md`. Read for should-fixes: `r10-fable-ux.md`, `r10-fable-appearance.md`. `r10-sol-appearance.md` was not read. Every source claim used below was checked against the tree; lines are cited.

## 1. Binding decision 1: no I/O under the turn-state lock

**Checked.** `ManagedProcess.WriteInput` is a synchronous `Write` + `Flush` with no timeout (`ManagedProcess.cs:409–434`) on `_process.StandardInput.BaseStream` (`PipeProcessConnection.cs:190`). There is one stdout read loop (743–779). v10 had that loop's `End`, and every attach and list snapshot, take the lock the write held. The deadlock both reviewers describe follows.

**Change (SPEC 3.7, the `/claude` table).**

1. Lock: set `startPending`, note whether a turn is open; unlock.
2. `WriteInput` outside the lock.
3. Lock: commit. Throw before the pipe → nothing began. Otherwise `Begin`, and if an `earlyResult` was recorded, `End` with it in the same hold.

- The assembler's `End` with no open turn and `startPending` set records `earlyResult` with its outcome and `outputSeq`.
- Snapshots read fields only.
- A write that throws from the write or flush is never retried. The turn becomes `uncertain` ("can't verify"), and the chat says "May not have been sent."

**Simplification taken.** v10's separate `unknown` state (assembler overflow) and its reset rule are deleted. Overflow, an uncertain delivery and an overlapping prompt all set one flag, `uncertain`. The brief calls the delivery case `unknown`; it is the same display, and one flag is less to get wrong. The reset rule had to go anyway: it could report the next prompt finished on the earlier turn's result.

**Acceptance (9.3), pipe-level on the Linux tier:** the four cases in the brief. One is narrowed, see section 7.

## 2. Binding decision 2: overlapping input is never reported finished early

**Change (SPEC 3.7, 3.2).**

- A `turnStart` written while a turn is open sets `queuedStart` and announces nothing.
- The next `result` ends the open turn and begins the next ordinal with `uncertain: true`.
- A further `result` ends that turn with `uncertain` on its outcome. No further result leaves it open and uncertain.
- `uncertain` is in the snapshot, so attach, list and reload keep it.
- Prompt B is always written. Nothing delays or drops it.

**Row wording chosen.**

| State | Row |
|---|---|
| uncertain, running | Working: `?` orb, "can't verify · *desktop*", Open |
| uncertain, ended | To review: `?` orb, **"may have finished"** (or "may have failed"), neutral colour, Open. Never the green check, never "finished" |

**Limit, stated in the spec and in §13.** If the CLI folds two prompts into one result, the uncertain turn never ends by itself. Later prompts queue behind it and the chat stays "can't verify" one result behind until its process is restarted. Whether the CLI does that was not verified. It decides whether a "start clean" action is worth adding; none is added now.

**Acceptance (9.3).** The brief's journey, with both endings, each repeated across a reload, and a later clean turn.

## 3. Binding decision 3: per-desktop structural cells

**Checked.** `desktops` is one `$state` array and `updateDesktop` / `updateProcess` replace it (`desktop.svelte.ts:94, 305–313`). The task store's `byDesktop` is one record replaced at seven sites (`tasks.svelte.ts:121, 157, 184, 313, 327, 360, 372, 383`).

**Audit of every input in §2.3.**

| Input | Whole-collection replacement? | Result |
|---|---|---|
| desktops and processes | yes | `structure` cell per desktop |
| tasks | yes | `tasks` cell per desktop |
| widget panels | yes (`widget-panels.svelte.ts:135, 146, 474`) | `panels` cell per desktop |
| interruptions | yes (`interruptions.svelte.ts:168, 175, 273, 360, 371, 399`) | `interruptions` cell per desktop, plus one for unowned records |
| connection states | yes (`connection.svelte.ts:218, 397, 464, 497`) | `host` cell per connection key |
| session managers | yes (`session-manager.svelte.ts:117`) | read only by the splitter, to resolve a process's host into the `structure` cell |
| turn index, chat slots, activity cells, `agentTurns`, `railMarks` | no, keyed by design | unchanged |
| `AiChatSession` | no, per-session fields | unchanged |
| process tab state | not an input (`processStates`, a separate map, 447–456) | unchanged |

So sol's finding was two of five. All five are fixed the same way.

**Mechanism: one splitter per coarse store.** An `$effect` in the controller's root reads the store, projects each key with a pure function, and sets a cell only when it differs. Derivations read only their own cells.

**Deviation from the brief's wording.** The brief says to update cells "at membership replacement and at `updateDesktop` / `updateProcess` and at every task mutation". The splitter does that by observing the replacement, not by a call at each site. Reason: `updateProcess` has fifteen callers and tasks have seven writes; a missed site is a stale row nothing catches. The splitter cannot miss one and changes no store. The cost is one cheap comparison pass per write, counted in the budget.

**Acceptance (2.5, 9.3).** Mounted, on B with A untouched: process fields, process add and remove, task create, update and remove, panel, interruption, host. With Inbox selected, Projects selected and the rail collapsed. Derivation counts, splitter passes, cell writes, content and node identity.

## 4. Binding decision 4: Fable dev should-fixes 1 to 4

| # | Change |
|---|---|
| 1 | One outbound chain per process for `process.turn`, the shape of `AgentSurface._sendChains` (`AgentSurface.cs:60–105`): a link appended under the state lock, written outside it |
| 2 | ACP: `End` and the raising of `SessionIdle` are one hold, and the idle carries the snapshot. Checked: `End` belongs at `AcpService.cs:484`, the idle is raised at 489, so a `StartTurn` between them could queue `turnBegan` first |
| 3 | The limit case (an open return plus a newer turn whose `began` write was lost) is added to the "every acknowledged write" sentence |
| 4 | The 2s render wait is a pending measurement holding a `TurnRef`; it files nothing if a `began` moved the row. Unit test added |

## 5. Binding decision 5: Fable UX should-fixes 2 to 4

- **Copilot error with no idle.** `errorReported` is now in the snapshot. It is carried by `copilot.error`, which `SessionErrorEvent` already sends (`CopilotRpcHandler.cs:931–942`). The row reads "error reported · still open", then stalls after 20s.
- **Snapshot-only running turn.** Tooltip and accessible name end "started before this window opened · won't be listed when it ends".
- **The refused-message line is drawn** in the mockup's states view.

## 6. Binding decision 6: Fable appearance should-fixes 1 to 4

All four are in the mockup: every continuation backslash muted; 1px more right padding in the narrow well, plus a narrower hung mark when the room is under 2px (section 11); the Open row reads "can't verify · web"; the Abandoned header is one word with its sentence in the tooltip.

## 7. Rejected or limited, with reasons

| Item | Decision | Reason |
|---|---|---|
| Acceptance: "`process.attach` answers while the write is blocked" | **narrowed** to `process.attach` for *another* process | `process.input`, `process.attach` and `process.kill` share one ordering chain per process (`DispatchOrdering.cs:113, 207–211`). An attach for the same process waits behind a blocked input today, with or without B11. B11 must not make it worse and does not. Unblocking it means changing dispatch ordering for input, which is outside the rail |
| Acceptance: "killing the child releases the writer" | kept, with the kill done from outside the daemon | for the same reason a `process.kill` request for that process would queue behind the blocked write. **This looks like an existing defect** (a chat with a blocked stdin cannot be killed by its own kill request). It was read from `DispatchOrdering.cs` only and not reproduced |
| A call at every mutation site for the cells | replaced by splitters | section 3 |
| A separate `unknown` state for uncertain delivery | merged into `uncertain` | section 1 |
| A "start clean" action for a chat stuck uncertain | not added | depends on unverified CLI behaviour; §13 Q2 says to measure first |
| Fable UX should-fix 1 as written (begin the next ordinal when output arrives after the ending) | superseded | binding decision 2 covers the same case without inferring a turn from output |
| sol UX should-fix 3 (first-use cue "Start a task from a checkout's menu") | not taken | not in the brief; it adds a standing hint to the rail and deserves its own look |
| sol dev should-fix: reconnect pending state outliving the acknowledgement | not re-opened | already specified in 4.2; nothing new to change |

## 8. Other should-fixes taken

| Item | Change |
|---|---|
| §12 phase 2b-ii still named `agentTurns.onEnded` (sol dev) | names `apply` → pending measurement → reconcile |
| Measurement pending state (sol dev) | explicit: one record per key with a `TurnRef` (3.7) |
| Path filter interaction (sol UX 1, sol dev) | active prefix with Clear, subtree and task totals, zero-match line, focus stays in the field (3.8) |
| Two scope limits at once before B11 (sol UX 2) | the scope line keeps both, with View (4.3) |
| `Ctrl+Shift+B` wording (sol UX 4) | toggles between the rail and the originating work surface, with a fallback (5.1) |

## 9. Backend work (§11)

B11 changes; no new item.

- `AgentTurnState`: `uncertain`, `errorReported`; `unknown` removed; the lock guards fields only.
- `ProcessRpcHandler.cs` / `ManagedProcess.cs`: pending-start, write outside the lock, commit; `queuedStart`, `earlyResult`; the per-process `process.turn` chain.
- `AcpService.cs`: `End` and the idle in one hold.
- `CopilotRpcHandler.cs`: the state on `copilot.error`.

## 10. Not verified

- **No code was written or run.** Another agent is editing the branch; line numbers can drift.
- **How the CLI treats a message sent during a turn** (one result each, folded, or dropped). It decides how often an uncertain turn clears by itself.
- **The CLI's `result` success fields.**
- **That nothing in the `SessionIdle` handler blocks** when it is raised under the state lock. `AgentSurface.Send` was read (it records and appends a chain link); `Journal.RecordAndResolveOwner` was not.
- **The same-process ordering finding in section 7** (attach and kill behind a blocked input): read from one file, not reproduced.
- **Splitter cost and effect timing in a mounted app.** Under vitest, effects do not run, so every count is a mounted-suite target and nothing was measured.
- **Copilot SDK:** whether an idle always follows a turn-level error.
- Carried over: ACP `stopReason`, the local Copilot fallback, the assembler's cost on large output, the pipe-level tests' need for the Linux tier.

## 11. Renders

All twelve PNGs were re-rendered from the v11 mockup (headless Edge) and **all twelve were viewed in full**, both themes, sliced at native size: app, lenses, widths (7 slices each theme), states (4 slices each theme), legend, motion.

Metrics printed by the page: legend dark and light `pairs 42 bad 0` (minimum margin 1.05 / 1.02 over target); every view `brokenflags 0`, `bs-next-line 0`, `hidden-wells 0`, `split-pairs 0`, orb offset `0.000`, copy checks `10/10` (widths) and `1/1` (states, lenses).

Found by looking, and fixed before the final render:

- **States:** the taller Inbox rail (two new rows) pushed the Settled-today list under the Undo toast. The rail is taller now and the list shows.
- **States:** the Copilot "error reported · still open" row was cut to "still" at 264px by the agent label on the right. The label is dropped from that row; the second line is whole.
- **States:** "update the changelog" elided beside its Open button; the sample title is now "changelog entry".
- **Widths, 180px:** with 1px more padding the hung backslash after `--force-with-lease` still touched the well's border at 4× zoom. When the hang has under 2px of room the mark is drawn at 70% width. Checked at 3× in both themes: it now clears the border.

Not checked by render: tooltips and accessible names (the Abandoned sentence, the snapshot-only suffix, the "may have finished" explanation) exist as `title` / `aria-label` text only.
