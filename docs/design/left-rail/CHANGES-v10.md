# Changes in v10 (round 10)

Round-9 scores: sol dev 8, Fable dev 8 (down from 9, because of the refusal v9 added). The other four reviewers were at 9 on v8 and have not seen v9 or v10.

`reviews/r9-sol-developer.md` and `reviews/r9-fable-developer.md` were read in full. Every source claim in them that this round relies on was checked against the tree and held; the lines are cited below. Nothing visual changed: the mockup differs from v9 only in its heading.

## 1. Binding decision 1: a `/claude` prompt is never refused for turn bookkeeping

**Fable's finding, checked.** Stop waits `STOP_CONFIRM_MS` (5s) for the agent's own end of turn, then settles the turn locally and re-enables the composer (`AiChat.svelte:272–312`, `ai-chat.svelte.ts:150–163`). The daemon's turn is still open then, because no `result` arrived. Today the next prompt is written to stdin unconditionally (`ProcessRpcHandler.cs:709–760`). v9's "refused while a turn is open" would have dropped it, and the chat shows nothing for a refused input (section 2).

**Change (SPEC 3.7).**

- The write is always admitted. A `turnStart` that finds a turn open begins nothing and announces nothing, which is the rule Copilot already had.
- The next `result` ends the open turn. A further `result` finds no open turn and is ignored.
- The one exception kept from v9: an open turn marked `unknown` (assembler overflow) is closed with no outcome by the next `turnStart`, which begins the next ordinal.
- The "a turn is open" refusal row and the §13 Q2 sentence are deleted. ACP's own refusal (`AcpService.cs:456`) is existing product behaviour and stays.
- Stated cost: the second message's work can be reported finished one result early.

**Acceptance (9.3).** Backend: second `turnStart` on an open turn, bytes reach the child's stdin, one ending, a surplus result changes nothing, no ordinal skipped or reused. E2E: send, Stop, no result in 5s, local settle, second prompt, with a mock CLI that ignores the interrupt.

## 2. Binding decision 2: the refusals that exist are shown in the chat

**Source checked.** Three refusals exist today and none is shown:

| Refusal | Where | What reaches the page |
|---|---|---|
| process exited | `ManagedProcess.cs:414`, answered as an internal error at `ProcessRpcHandler.cs:748–753` | `process:error` with `processId`, no code, no correlation id (`ProcessHandler.cs:279`) |
| held by another window | `OwnershipGuard.RefuseIfForeignAsync` (`ProcessRpcHandler.cs:731`, `OwnershipGuard.cs:61–72`) | the same; the holder is dropped at 279 |
| GUI could not route | `ProcessHandler.cs:136`, 149 | a code and **no** `processId` (100–109) |

- `AiChat.sendMessage` has already cleared the composer, appended the message and raised the spinner (`AiChat.svelte:335–353`). `ClaudeChat.sendResponse` returns true whenever a process id exists (472–477).
- The spawn error handler returns once a process is bound (1024–1026). The store acts only on `held-elsewhere` (`process.svelte.ts:653–668`).
- **A second defect found while checking:** for a restored chat, the attach error handler (973–1018) takes an uncorrelated error that names its process and reports "Could not reattach". So an input refusal on a restored chat is mislabelled today.

**Change, the smallest that works.**

1. **`sendInput` needs a correlation id, and this is where:** `process.svelte.ts:482–490` mints one, sends it and returns it. `ProcessHandler.Scope` (107–109) already echoes a request's correlation id on every `process:error`, so routing needs nothing else. It is required, not tidy: the GUI's own two refusals name no process, and a correlated error is what the restored chat's attach handler already ignores (978–981).
2. One backend line: `ProcessHandler.cs:279` passes the refusal's code and holder the way the attach path does at 477–483 (`BridgeRefusals.HolderClientId`, `BridgeRequestPipeline.cs:181`).
3. One new `process:error` handler in `ClaudeChat`, matching on the ids of its own inputs. Another desktop's chat never held the id, so it is unaffected.

The chat then shows a reason line worded from the code and local state, puts the prompt back in the composer (left alone if the user has typed something new), and sets `isProcessing` from `agentTurns.stateOf(key)?.running`.

**Acceptance (9.3).** Unit and E2E for exited and foreign-holder, with a second desktop's `/claude` chat asserted unchanged throughout.

## 3. Binding decision 3: one rule for every snapshot and notification

**Sol's and Fable's findings, checked.** v9's per-field max-merge gave `unknown` no order inside an ordinal, a repeated snapshot could swallow a completion, and the `*.created` an attach synthesizes (`AgentSurface.cs:264–269`) would have set a zero baseline, because the chats bind creates and attaches in one handler (`AcpChat.svelte:323–361`).

**Change (SPEC 3.7).**

- `AgentTurnState` gains `stateVersion`. It goes up on begin, end, `unknown` set and `unknown` cleared, and on nothing else. Every snapshot and notification carries it.
- The page has one call, `agentTurns.apply(key, kind, state)`. A message applies only if its version is greater than the held one; the held state is replaced whole.
- **Only a live `began` creates a mark. A snapshot never does.** Any applied message that advances an ordinal reconciles the existing mark.
- Before a key's first snapshot, live messages are held as one max-by-version record per key, capped at 32 keys like `earlyOutput` (`process.svelte.ts:160–175`) and dropped on `forget`. This is still needed with versions: a journal replay of old `turnBegan` records precedes `*.attached` and would otherwise create marks.
- An attach's synthesized `*.created` sets no baseline. `created(key)` is called only when the chat has no attach target.

**Removed:** `hydrate`, `report`, `onBegan`, `onEnded`, the max-merge, the arrival-ordered queue, once-per-ordinal event bookkeeping, and the "agent completion races the attach" case analysis (three orders, now one sentence).
**Added:** one integer, one kind argument, `created`.

**Consequence, stated in the spec.** A turn whose beginning this page never applied live, and which has no stored mark, is listed in Working from the daemon's state and files no return when it ends. That follows directly from "snapshots never create marks".

**Acceptance (9.3).** Stale running snapshot after a completion, pre-overflow snapshot after `unknown`, repeated idle, late `began`: each dropped. Attach to `{4,4}` with journalled `turnBegan` and idle records and no mark files nothing.

## 4. Binding decision 4: reconcile against both ordinals

**Sol's finding, checked against v9's own table:** a working mark at turn 1 with state `{2,1}` satisfied `completedOrdinal ≥ n` and filed a return for turn 1 while turn 2 was running.

**Change.** Working mark at `n`, state `{c, d}`: if `c > n` the mark moves to `c` with no return for `n`; then if `d ≥ c` one return is filed for `c`, otherwise it stays Working. Both steps are one write. A row with `ret` set is never touched. Task rows use the same rule with the encoded `workerGen·2²⁰ + workerTurn`.

- `workerTurn` is asserted below 2²⁰; the encoder throws at the boundary (Fable should-fix 6).
- `ThreadRow` now declares the `worker` field (sol should-fix).

**Acceptance (9.3).** The four cases from the brief, as unit rows and as E2E per agent: attach during turn 2; the same with marks hydrated late; one more reload before turn 2 ends; `{2,2}` while away.

## 5. Binding decision 5: Fable should-fixes 3 to 5

- **Begin and write are one critical section.** Under the state lock: `WriteInput`, then `Begin` and the queued `process.turn`. The assembler's `End` and every snapshot take the same lock. A write that throws has begun nothing, so v9's rollback is deleted. Writes without `turnStart` do not take the lock.
- **Copilot counts a beginning only at the two send sites** (`CopilotRpcHandler.cs:322`, 573). The delta site (866) still raises `TurnInFlight` for `busy` and begins no ordinal.
- **`SessionErrorEvent` with no idle afterwards** leaves the turn open and the row Working, as the chat's spinner does today. No mechanism is added. Listed as unverified below.

## 6. Other should-fixes taken

| Item | Change |
|---|---|
| Backslash rule contradicted itself (3.6 fallback against two absolute statements) | the absolute statements now name the fallback and say the fixture has no such case (`bs-next-line 0` at every rendered width) |
| §7.2 cited 40 contrast pairs from the v6 page | 42 pairs, 0 failing, tightest 1.05 dark and 1.02 light, from this round's render |
| `expectActiveTabOn()` described with one check | both checks named and kept: the tab badge and the status bar's connection label (`tests/playwright/fixtures/index.ts:163–184`) |
| Pending notifications unbounded | one record per key, 32 keys (section 3) |

## 7. Rejected or limited, with reasons

| Proposal | Decision | Reason |
|---|---|---|
| Begin after the write returns, outside any lock (the brief's alternative for 5) | rejected | an immediate result between the write and the begin finds no open turn and that turn never ends. The lock closes it, at the cost in section 9 |
| Create a working mark from a snapshot that shows a running turn | rejected | it is the history import two reviews found; the brief rules it out. The cost is the consequence stated in section 3 |
| Give `sendInput` refusals a processId on the GUI's own two errors instead of a correlation id | rejected | `ProcessHandler.cs:100–109` leaves it out on purpose, and a processId alone is what the restored chat's attach handler misreads |
| Report refusals for ACP and Copilot input the same way | not done | the brief narrows this to `/claude`; those chats have their own error messages and were not reported broken |
| A recovery mechanism for a Copilot error with no idle | not done | binding: leave it Working, say so |
| Any mockup change | none | no visible behaviour changed in the rail. The refused-input line is in the chat, which the mockup does not draw |

## 8. Backend work (§11)

B11 changes; no new item.

- `AgentTurnState`: `stateVersion`; one lock that also orders the notifications.
- `ProcessRpcHandler.cs`: `turnStart` never refused; write then begin under the lock.
- `CopilotRpcHandler.cs`: begin helper at 322 and 573 only.
- `ProcessHandler.cs`: forward `turnStart` at 276; code and holder at 279.
- Page: `sendInput` correlation id; the `ClaudeChat` refused-input handler; `agent-turns.svelte.ts` with one `apply`.

## 9. Not verified

- **No code was written or run.** Every test in 9.3 is a specification. The branch is being edited by another agent, so line numbers can drift.
- **The lock across a blocking write.** `WriteInput` is a synchronous write and flush (`ManagedProcess.cs:409–434`). The read loop waits on the lock only when holding a complete `result` line. A CLI that stops reading stdin at that moment with more than a pipe's worth of output queued could stall both. Not checked against the real CLI.
- **How `process.turn` is kept in version order on the wire.** The spec requires that the change and the queuing of its notification happen in one hold of the lock. The concrete send path for a pipes process was not designed further or tested; the daemon test with an immediately answering mock CLI is what would prove it.
- **Copilot SDK:** that a turn-level error is always followed by an idle, and the order of its events.
- **The CLI's `result` fields** that say success or failure, and whether a message sent while a turn is open gets its own result. The second no longer affects correctness, only the "one result early" cost.
- **ACP `stopReason` values** and the GUI's local Copilot fallback, as in v9.
- **The assembler's cost** on large pipes output, as in v9.

## 10. Renders

All 12 PNGs were re-rendered after the heading change. Metrics match v9: 42 contrast pairs, 0 failing, min 1.05 dark and 1.02 light; `brokenflags 0`, `bs-next-line 0`, `hidden-wells 0`, `split-pairs 0`.

Viewed in full: app, lenses, legend and motion, in both themes. Viewed only at the top 1200px, dark: states and widths. Their light versions and lower parts were not viewed again this round; they are unchanged from the v9 renders, which were viewed in full.
