# Left rail: what changed from v6 to v7

Round-6 scores: Fable UX 9, Fable developer 9, Fable appearance 9, sol appearance 9, sol UX 8, sol developer 8.
This round answers the two 8s. Every source claim below was read in the working tree this round; nothing was run.

Files: `SPEC.md` (v7), `mockup.html` (v7), renders `mockup-<view>-<theme>.png`.

---

## 1. The five binding decisions

### 1.1 Completion handler (sol UX 1, sol dev 1, Fable dev 1)

**The reviewers were right and v6 was wrong.** Read in source:

- `SmHandler.cs:51` forwards the daemon's `sm.complete` as **`sm:complete`**. That is every command that ran.
- `SmHandler.cs:177–184` sends `sm:exec:complete` only for `clear` / `cls` / `clear-host`.
- `onSmComplete` (`execution-actions.svelte.ts:1239`) reads the route, and with none it **holds** the event (line 1249) for a `sm:exec:started` that will never come. `markBackgrounded` (487–499) unbinds the route at line 499. So a backgrounded command's completion is held and dropped.

What v7 does (SPEC 2.5):

- `turnIndex.finished(executionId, { exit, reason: 'complete' })` is the **first statement of `onSmComplete`**, before the dismissed check, the route check and the hold. It returns the turn it removed.
- The route falls back to the turn's own process (`getExecutionProcess(id) ?? turn?.processId`), so the completion also reaches the backgrounded **block**.
- A completion that arrives before `sm:exec:started` finds no turn under the server id and is a no-op; the held event's replay (`earlyEvents.release`, 1083) finishes the turn after the rename. This is a unit-test row.
- The `sm:exec:complete` handler keeps its call.
- The lifecycle table, the allowed-callers hygiene rule (`desktop-shared.ts`, `onSmComplete`, the `sm:exec:complete` handler, `process:exited`), the unit-test table, the phase row and the E2E are corrected.
- E2E: a real `sleep 8` command, backgrounded, desktop switched, left to finish; exit 0 and exit 3; one row; after a reload, no duplicate.

**One behaviour change to know about.** Today a backgrounded block says "(backgrounded)" for ever: the template tests `backgrounded` before the exit code (`ExecutionBlock.svelte:235–244`). With the route fallback, `endExecution` writes the exit code and clears `backgrounded`, so the header shows `✓` or `✗ 3`. This is listed in 1c-i as its one visible change, with its own E2E.

### 1.2 Promotion (sol dev 2, Fable dev 2)

Source, where the two reviewers disagreed:

- Fable: "a docked tile has no Execution". **False.** `createDesktopPtyTerminal` (`execution-actions.svelte.ts:716`) calls `createPtyExecutionForProcess` (636–700), which mints a `pty-<uuid>`, appends it and binds it. It returns `null` only when the tile has no tab state.
- sol: `inline-pty-dock.ts` retires the old execution (line 96) before the tile exists (105–116) and ignores the returned id. **True.**

v7 follows the binding decision regardless of which was right about the execution:

- The index is **keyed by work key** once a turn has one. `executionId` is optional, and a second map (execution id → key) serves the calls that name a block.
- `turnIndex.adopt(workKey, { processId: tileId })` replaces `promote`. It clears `executionId`.
- **`turnIndex.pending` moved out of `appendExecution`** to the one submit site in `execute` (329–342). `appendExecution` is also how system rows, tombstones and every PTY block are appended (521, 549, 692, 770, 1074), so tile creation now registers nothing.
- Order: guards → `addProcess` + `createDesktopPtyTerminal` → `adopt` → retire the old block → `setForeground` → `dock`. If the tile cannot be created, the process is removed and **nothing is retired**; the turn still points at the inline block.
- The tile's exit **does** arrive as `process:exited` with the daemon id: the tile's block carries `attachSessionId`, and `settleExitedInlinePty` → `openBlocksHolding` matches it (`desktop.svelte.ts:1202–1268`).
- After a reload, restore removes a tile proven exited (`desktop-restore.ts:2074–2081`). That stays. The acceptance changed: **the row opens the task's details (outcome, Review changes); it never opens a dead tile**, and Open worker is offered only while something on the page shows the process (SPEC 3.8).
- Tests added: tile creation fails during a dock; one turn throughout, with a real tile; the exited-tile restore in E2E.

### 1.3 Turn identity and tombstones (sol dev 3)

The local `gen` counter is **deleted**. A row carries `turnId`, the work's own id, and `turnStart` where a thread can hold more than one turn (SPEC 3.7).

| Thread | `turnId` | Exists today? |
|---|---|---|
| console command | the server execution id | yes |
| inline PTY / tile | the daemon process id | yes |
| lost / can't verify | the lost session id | yes |
| notice | the daemon instance id it is about | the id exists; that both notice payloads carry it was **not verified** (see 6) |
| ACP, Copilot chat | `<session id>:<turn>` | **no** |
| `/claude` chat | `<process id>:<turn>` | **no** |
| task | its worker's | follows the worker |

**The brief asked for "the agent's prompt/turn id … from source". There is none.** Read:

- ACP: `acp.input` answers `{ ok: true }`; `acp.attached` reports `busy`, `pendingPermissionIds`, `agentSessionId`. `AcpService.StartTurn` (`Core/Acp/AcpService.cs:451`) is the one place `TurnInFlight` goes 0 → 1.
- Copilot: `TurnInFlight = true` at `CopilotRpcHandler.cs:322`, 573, 866; `copilot.idle` at 922; attached `busy` at 1038.
- `/claude`: a pipes process fed by `process.input`; `ClaudeChat` reads no turn id from the stream and ends a turn on the stream's `result`.
- `AgentSessionJournal` has a per-entry sequence counter that is internal and not on the wire.

So this is **new backend work, B11** (section 5): the daemon counts turn starts per conversation and reports `turn` and `turnStartedAt`. I did not invent a frontend id to avoid it, because a frontend id is the counter the decision removed.

The write rule (B8) is now a table, not a tuple comparison:

- no row → apply;
- same `turnId` → apply only a higher `(rev, by)`: idempotent, revision-ordered;
- different `turnId` → apply only if its `turnStart` is newer;
- a tombstone that deleted this `turnId` → **refuse, whatever the revision**; a newer turn may recreate the row;
- a rekey source → **refuse everything**, and name the destination.

Restore recovers the `turnId` (history, the attachment, the attach reply) and never mints one. Tests: two windows observing one start; a window that missed a start; a higher-revision write against a deleted row and against a rekeyed row.

### 1.4 B9 coalesced runs (sol dev 4)

Confirmed: `TakeNext` calls `_ring.TryPeekRun(afterSeq, MaxCoalescedBytes, …)`, and `TryPeekRun` (`DetachOutputRing.cs:414–435`) joins adjacent chunks of one page with no upper bound and reports the last sequence. One frame can hold the last replayed chunk and newer ones.

v7 (SPEC 3.7, B9):

- `TryPeekRun` gains a `throughSeq` bound. While a marker is owed, `TakeNext` passes `replayCutoff`; otherwise `long.MaxValue` (today's behaviour, byte for byte).
- The marker is sent and committed **before any newer chunk is selected**.
- Eviction already past the cutoff → the marker at once, with `gap: true`.
- Claim validation covers the marker's send and commit (the epoch comparison the pipes commit already makes).
- New test: old and new chunks in the same backing page. Both id-spaces' pump contract tests stay.

### 1.5 Derivation lifetime (sol dev 5)

v6 put each desktop's `$derived` in `DesktopRow`, which unmounts when another lens is selected.

v7: one controller, `rail-graph.svelte.ts`, under one `$effect.root` disposed with `rail-sources`. It holds a keyed map of per-desktop entries, each its own child root. One membership effect adds an entry for a new desktop and disposes the entry of a removed one. Rows, the other lenses, the pulse and the badges only read. It is alive while the rail is collapsed. The acceptance in the brief is in SPEC 2.5 word for word (Inbox selected, Projects selected, collapsed; one derivation touched; stable identities; cleanup on removal).

---

## 2. Other sol should-fixes

| Item | Decision |
|---|---|
| Result-line specimen must use the real badge (sol appearance) | **Taken.** The header shows `✗ {exitCode}` (`ExecutionBlock.svelte:241`), not "exit 1". The footer reuses the header's `{#if}` chain as one snippet. Redrawn with `✗ 1`, `✓`, `—` (unknown exit) and "(cancelled)" |
| B10 paging contract (sol dev) | **Taken by deleting the paging.** One reply, no cursor, so "what does a cursor mean after the worktree changed" is not a question. At most 2,000 listed paths, totals from the whole listing, `complete: false` if a listing hit the 8 MB capture cap (`GitServiceBase.MaxCapturedOutputBytes`). A listed path that no longer differs returns no hunks: "No longer changed · Refresh" |
| Keep `taskId` on inventory and patch (sol dev) | **Taken.** `taskStore.diff` sends it (`tasks.svelte.ts:245–249`) and `GitRpcHandler.cs:349–358` enforces the worktree binding; the new inventory method carries the same check |
| Durable marks for non-thread items (sol dev) | **Taken, mostly by deletion.** Host incidents are **not stored**: they are the connection's live state, and Settle hides the current outage in memory only. So no recurrence rule is needed. Notices are keyed by kind and host with the daemon instance id as their turn |
| Clipboard proof distinct from the `copy-ok` metric (sol dev, sol appearance) | **Taken.** The 2c acceptance reads the clipboard in E2E, for the glyph and for a native selection across a continuation line. The spec says the page metric is not that proof |
| T0 acceptance through existing task APIs (sol dev) | **Taken.** T0's E2E is driven through `TaskPanel`'s existing diff and worker link; no rail and no B10 |
| How marks loaded in 2b-ii stay safe until 2b-iii (sol dev) | **Taken.** They are held: not shown, not rewritten, not pruned. Pruning already requires a restoration result |
| Overflow summary needs a useful destination (sol UX) | **Taken by removing the problem.** Failures are never summarised. At the limit, the oldest row that did not fail gives way |
| Carry task creation through the disconnected-host detour (sol UX) | **Taken.** "Connect devbox and start a task…" connects and then opens the same New task step; a failed connect offers Retry, which resumes the act. Drawn, with the multi-checkout chooser |
| Draw "Working 4 · 1 can't verify", the inventory failure, the oversized patch (sol UX) | **Taken.** All drawn in `mockup-states` |
| Pinned-project launch and review loading → list focus in the keyboard/NVDA walk (sol UX) | **Taken.** In the phase 3 and 2b-iv acceptance; the loading state now says where focus goes when the list arrives |
| Copy evidence wording (sol UX) | **Taken** with the clipboard item above |
| Keep the whole-app composition gate; preserve the metadata floor; judge motion live (sol appearance) | Unchanged from v6; still in 1b's and 5's acceptance and in 7.4 |

---

## 3. Fable items

| Item | Change |
|---|---|
| 8px tile-to-text gap on chevron rows | Restored. The chevron takes its room from the row's left padding; the empty pinned row's tile lines up with the others |
| Copy command visible at every width | A copy glyph in the well's top-right corner, floated so only the first line gives way. The footer row is Snooze and Open. The "moves into the card's menu below 232px" rule is deleted |
| Don't split `--force-with-lease` at 180 | The token stays whole; the backslash goes to the next line behind the `›` mark. **The no-lone-backslash rule and the hang-in-the-padding case are both deleted** (the hang case was never drawn at any width in v6) |
| "1 unwatched · View" | "1 closed · View" |
| Result line: badge jumps to the header, carries the block's menu, `aria-hidden` | In SPEC 3.1 |
| Draw "Working 4 · 1 can't verify" with Retry; a Settled-today row with reason "watched" | Drawn in "Inbox in use" |
| `Enter` hint on a focused empty pinned row | Drawn in "Projects menus"; in SPEC 6.3 |
| Dialog countdown regular weight | Regular weight, muted colour |
| Details panel scrolls, never under the footer at 180 | Stated in 5.x (`Alt+Enter` row); the 180px figure is tall enough to show the whole panel |
| Measure after the terminal's own follow-scroll | The terminal's probe is async: `tick()`, then the same pin `repinFollowing` uses, then rectangles. Read in `Terminal.svelte`: the follow effect (~1274–1291) tracks the execution list and the last block's output count, **not** the result line, so without this a tailed block would be measured 22px under the fold |
| Name the terminal clip root | The block's own `.pane` (`Terminal.svelte:1515`, 1536; `overflow-y: auto` at 1626), by `closest('.pane')`, because a split has two |
| `measure` is async; the consumer awaits it; a restart in between | Stated. The write names the `turnId` that ended, so a newer turn's row is not touched |
| Order of magnitude of B8 row churn | Low thousands of rows, under 1 MB, almost all `cmd:` tombstones waiting for the 7-day prune |

---

## 4. Rejected or limited

- **A frontend-minted agent turn id.** Rejected: it is the local counter under another name. B11 instead.
- **Keeping an "ended worker" presentation record so Open worker survives a reload.** Rejected. It would be a second store for something restore deliberately forgets. The task's details are the destination.
- **Counting failures inside the overflow summary with a link.** Rejected in favour of never summarising a failure.
- **A cursor with a snapshot token for the review inventory.** Rejected: the reply fits in one message for any change a person reviews, and the cap is stated.
- **A stored, recurrence-aware host-incident mark.** Rejected: derive it.
- **`↳` as the continuation mark** (Fable appearance, offered as a fallback). Not taken. `›` is muted, regular weight and hangs outside the text column; with the copy glyph and the backslash rule changed I did not also change the mark. If the rendered well still reads as a prompt, it is a one-character change.
- **Fable dev's premise that a tile has no execution.** Not adopted as fact (it has one), though the design no longer depends on it.
- **Limited: the `/claude` half of B11.** The daemon does not parse a pipes process's protocol, so the chat marks the write that starts a turn (`process.input { turnStart: true }`). That makes the id server-counted but client-prompted. It is listed as open question 2.

---

## 5. Backend work

| Item | v6 → v7 |
|---|---|
| **B8** | the conditional write is the decision table in 3.7; columns are `turn_id`, `turn_start`, `rev`, `writer`, `seq`, `deleted_at`, `moved_to`; a tombstone keeps the turn it deleted; a rekey source refuses everything |
| **B9** | `TryPeekRun` gets a `throughSeq` bound; the marker is committed before newer chunks; `gap: true`; six pump tests |
| **B10** | simpler: one reply, no cursor; `listed`, `totals`, `complete`; `taskId` on both requests |
| **B11 (new)** | a turn number and start time per agent conversation, on the starting reply, on idle, on attach and in lists. ACP: `AcpService.StartTurn`. Copilot: one `BeginTurn` helper over three sites. `/claude`: `process.input { turnStart }` counted by `ManagedProcess`. Also `LocalAcpChannel`. Small to medium. Needed by 2b-ii for agent and task threads only; terminal and command threads ship without it |

B1–B7 are unchanged.

---

## 6. Not verified

- Nothing was run. No build, no test, no app.
- **That nothing flushes between `addProcess` and `dock`** in the reordered dock. I read `addProcess` (`desktop.svelte.ts:414–423`) and `createPtyExecutionForProcess` and saw no flush; I did not trace every callee.
- **That the older-server notice carries a daemon instance id.** The daemon-stopped notice does (`sm:daemon-stopped` → `instanceId`, `interruptions.svelte.ts:418–437`, optional); I did not read the `connection:olderServerAttached` payload. A notice without one is memory-only, which the spec allows for.
- **The Claude CLI's stream.** Whether it carries a per-turn id that would replace the `/claude` counter was not inspected.
- That a float inside the request well leaves the `copy` handler and native selection intact. The page metric checks token text only.
- That `ExecutionRenderState` survives a desktop switch for an ended block (carried from v6).
- That a new desktop on an unconnected host can be started from a recorded `connectionKey` and profile URI alone (carried from v6); "Connect … and start a task" depends on the same thing.
- The PTY restore verdicts' mapping to "alive" and "exited" beyond the one `exited` branch read.
- Cost of `--numstat` plus `--name-status` on a very large change.
- Screen-reader output, real keyboard routing, motion, and the rail beside the real terminal.


## 7. Renders

All twelve PNGs were re-rendered from the final `mockup.html` and viewed in full, in slices, after the last change that touched them.

| View | Themes viewed | Page metrics (from the page's own self-check) |
|---|---|---|
| app (1420x2000) | dark, light | no self-check line for this view; viewed only |
| lenses | dark, light | `cpy 1/1`, `hidden-wells 0`, `split-pairs 0`, `brokenflags 0` |
| widths | dark, light | `wrapped-tokens 7`, `bs-next-line 1`, `cpy 10/10`, `copy-ok true`, `hidden-wells 0`, `split-pairs 0`, `brokenflags 0` |
| states | dark, light | `h 4970` (window 5100), `cpy 1/1`, `wrapped-tokens 2`, `brokenflags 0` |
| legend | dark, light | `pairs 40 bad 0` in both themes |
| motion | dark, light | static frame only |

The states metrics line is from the render before the last two figure-size fixes (demo box 252 to 266px, result-line figure 640 to 675px); neither changes page height, and both fixes were confirmed by eye in the final images: "docs-site" is whole in the focused pinned row, and the result-line stage shows its input box unclipped.

What the renders do not show: motion beyond one frame, keyboard routing, screen-reader output, and the rail beside the real terminal (the terminal and right rail in the app view are schematic stand-ins).
