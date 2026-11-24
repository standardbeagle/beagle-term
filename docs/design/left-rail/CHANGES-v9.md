# Changes in v9 (round 9)

Round-8 scores: Fable UX 9, dev 9, appearance 9; sol UX 9, appearance 9; **sol dev 8**. This round answers sol's three developer must-fixes with the coordinator's binding decisions, and takes the Fable and sol should-fixes listed below. Files: `SPEC.md`, `mockup.html`, the twelve `mockup-<view>-<theme>.png`, this file.

Only `reviews/r8-sol-developer.md` was read in full. The other five round-8 reviews were taken from the coordinator's summary.

## 1. Binding decision 1: hydration is separate from live reporting

**Sol's finding, checked:** v8 sent attach and list snapshots through the same emitting `report()` as live events, so the first attach to a conversation with four finished turns produced endings the page had never been told about as events.

**Change (SPEC 3.7):**

- `agentTurns.hydrate(key, snapshot | null)` sets the baseline and never emits. `agentTurns.report(key, live)` max-merges and emits only above what is held, once per ordinal.
- A live message that arrives before `hydrate` is queued per key and applied once after it. Journal replay of `turnBegan` and idle is therefore harmless: it merges at or below the snapshot.
- Reconcile stays behind both restoration barriers. Only a **working mark at turn n with `completedOrdinal ≥ n`** gives a return. No mark, or a settled one, gives nothing. v8's "row is behind `completedOrdinal`" branch and its "write a working mark at hydrate" branch are deleted. A turn the state shows running with no mark is listed in Working from `stateOf().running`.
- Reconcile and a live ending never both write, because each checks the row's `ret` for that turn first.

**Acceptance (9.3), sol's four cases:** idle conversation with history and no mark gives no return; a settled return stays settled; a working mark whose turn ended while away gives one reconciled return; a completion racing attach and marks loading gives one ending, in each of the three orders.

## 2. Binding decision 2: authoritative completion is separate from readiness to measure

**Source checked:**

- Pipes output frames carry **no seq today**. `OutputNotificationFrame.cs:31–53` builds exactly `{processId, data}`, pinned by `OutputNotificationFrameGoldenTests`.
- `PtyOutputPump.Append` (`PtyOutputPump.cs:460–477`) returns void. The delivered run's last seq is already known at 609–614 (`TryPeekRun … out seq`).
- The GUI relay needs no change. `BridgeNotificationRouter.cs:251–274` forwards the frame, and `MessageSender.cs:87–104` writes every property of the payload.
- The page drops it today: `process.svelte.ts:615–643` decodes `payload.data` and calls listeners with bytes only.
- `ProcessRpcHandler.cs:1056–1098` claims, replies, then replays. v8's "closing statement after replay" was wrong.

**Change:**

| Hop | Change |
|---|---|
| Daemon | `Append` returns the chunk's seq. Pipes `process.output` frames gain `seq` (the run's last seq). The PTY frame and the drop marker are unchanged. `process.turn` carries `outputSeq`, the seq of the chunk holding the result line's newline. |
| GUI | none |
| Page | `ProcessOutputPayload.seq?`, listeners receive `(bytes, seq)`, `consumedSeq(processId)`, and `whenRendered(processId, outputSeq)`, which resolves when `consumedSeq ≥ outputSeq`, then `tick()` and one animation frame. |

- Daemon state updates at once, also while detached. The measurement waits at most 2s (the existing agent grace). A hidden document or layer, no subscriber, or the bound being reached counts as unwatched and gives one return. Measurement never delays state.
- Attach wording fixed: the reply's turn state is hydrated when the reply arrives, and the spinner is corrected on the matching B9 `process:replayed`.
- **ACP and Copilot need no watermark.** Turn end is ordered after its content on one per-session chain: `AgentSurface.cs:89–107, 160–188` (one send chain, one drainer), `AcpRpcHandler.cs:79–84` (delta and idle both via `SendGated`), `AcpConnection.cs:18, 345, 367` (notifications dispatched on the read loop before the prompt response completes), `RemoteAcpChannel.cs:63–82` and `AiChatMessageHandler.cs:496–511` (synchronous forwards).

**Acceptance:** an immediate result, a split result line, delivery delayed behind `process.turn`, and a completion during attach replay. Watched gives no return; unwatched gives exactly one.

## 3. Binding decision 3: Copilot turn-level errors survive idle

**Source checked:** `CopilotRpcHandler.cs:931–943` handles `SessionErrorEvent` ("A turn-level error; the session itself is still usable") by sending `copilot.error` only. The following idle would have completed the turn as `done`.

**Change:** `AgentTurnState.NoteFailure()` records a pending failure. `End` stores `pendingOutcome ?? outcome`. `Begin` clears it. The outcome is stored as `lastOutcome { ordinal, outcome }`, and the reader never lets a lower ordinal replace a higher one.

**ACP checked for the same path:** there is none. `AcpService.cs:462–490` catches the `session/prompt` failure locally and ends the turn in the same place, and `ReportFailure` has only two callers (407, 488). ACP ends `failed` directly when the prompt throws.

**Acceptance:** send succeeds, turn error, idle gives one failed return; the next successful turn inherits nothing; a duplicate idle changes nothing; a stale snapshot does not overwrite the outcome.

## 4. A deviation from round 8 that needs your decision

**I replaced round 8's correlated turn-start reply with a notification.** Every turn's beginning is now announced by `acp.turnBegan`, `copilot.turnBegan` or `process.turn`, whoever started it. The coordinator's brief only asked for `turnBegan` in place of reordering `Begin` ahead of `*.created`; I applied it to every turn.

- **Deleted:** `processStore.startTurn`, the ordinal on the `acp.input` / `copilot.send` / `process.input` replies, and the `send` → `request` change in `AcpChat` and `CopilotChat`. `/claude` keeps fire-and-forget `sendInput(…, { turnStart: true })`; `ProcessHandler.cs:276` must still forward `turnStart`.
- **Why:** it removes the ack-versus-completion race, and it makes sol's should-fix 2 moot. That should-fix was real: `rpc.ts:255–256` defaults to `:result` / `:error`, while `AiChatMessageHandler.cs:644–667` reports failures on `copilot:error`.
- **Cost:** three new notification names in three maps. B11 gets smaller overall, since no request or reply changes.
- **Reversible:** restoring the reply path touches only the "where the state travels" table in 3.7 and the B11 row.

Also new: **one open turn for every agent.** A second `/claude` `turnStart` is refused while a turn is open. This deletes v8's "oldest open turn ends first" rule, and with it the open question about whether a mid-turn message gets its own result line.

## 5. Fable should-fixes taken

| Item | Change |
|---|---|
| Hung backslash at 180 | drawn in the muted `›` colour |
| Contrast table | two new rows: hung backslash (6.15:1 dark, 6.19:1 light, target 4.5) and copy-confirmed check (8.04:1, 7.41:1, target 3) |
| "Can't verify" with `no-turn-state` | offers **Open** instead of Retry |
| Settled today | the count is dropped everywhere; the unfolded list ends "Commands: this window only" |
| B8, task given a new worker without a resume | task row `inc` is the task id; `turn = workerGen · 2²⁰ + workerTurn`; the worker's `(inc, turn)` is a field. Test added. A re-key no longer re-stamps task rows |
| Assembler | strips a trailing `\r`, runs after `_pump.Append` outside the ring lock, pipes only |
| Assembler overflow | the open turn becomes `unknown` (`unresolved`); the next `turnStart` begins a clean count |
| `railGraph.sync([])` | disposes every entry; tested |
| `turnBegan` over reordering | taken, and extended (section 4) |

## 6. Sol should-fixes

| Item | Result |
|---|---|
| 1. Rekey idempotence | **Taken.** An existing destination wins untouched; `(toInc, 0)` applies only to a row actually moved; a repeat is a no-op. Tests for retry after a lost reply and a destination already at turn 1 |
| 2. Request failure channels | **Moot**, by section 4 |
| 3. Queued-message assumption | **Taken** as single-open-turn admission |
| 4. Cleanup and unavailable state for `agent-turns` | **Taken:** `invalidate(key)` on disconnect, `forget(key)` on close and rekey, `hydrate(key, null)` gives `unresolved` |
| 5. Mounted perf and compat gates | unchanged from v8; still in 9.3 |

## 7. Rejected or limited

- **"Open the chat to check" as visible subtitle text.** Tried and rendered: it clipped at 264px beside the button. It is the Open button's accessible name and tooltip instead. The row reads "can't verify" with Open. This is a partial take of the Fable item.
- **A watermark for ACP and Copilot.** Not added; the ordering above makes it unnecessary.
- **"Label window-session command rows honestly"** as per-row labels. I took the brief's other option (drop the count) plus one footer line, which is less to draw.
- **Persisting turn state in transcript headers.** Still in memory only; a daemon restart is already handled as `unknown`.

## 8. Backend work, changed from v8

- **B11** is rewritten: `AgentTurnState` with `NoteFailure`; `turnBegan` notifications; `outputSeq`; `seq` on pipes frames; `Append` returns a seq; no reply changes. Size stays medium, smaller than v8's.
- **B8:** `ui:pref:rekey { from, to, toInc }` (no `fromInc`), idempotent; no task-row re-stamp. Task payload gains `workerGen`.
- **B9:** unchanged, but now also the moment the `/claude` spinner is corrected.

## 9. Not verified

- **Copilot SDK event order.** That the SDK raises idle after its last delta and after `SessionErrorEvent` is assumed. Only our handler's forwarding order was read.
- **The Claude CLI `result` line fields** (`subtype`, `is_error`) that say success or failure.
- **ACP stop reason.** `AcpService` does not read `stopReason`; a turn the agent ends as cancelled or refused reports `done`.
- **The local Copilot fallback** (`_copilotService` without a bridge) has no turn state in this design.
- **Whether `ClaudeChat`'s parser handles the result line synchronously** inside the output callback. `whenRendered` assumes consumed-then-one-frame is enough.
- **Assembler parse cost** on the pipes read loop. Not measured.
- **The five `backgrounded` test files** named in v8. Not opened.
- **No code was run.** No build, no test, no `tman`. Source was read on a branch another agent is editing, so line numbers can drift.
- **Screen-reader output and keyboard behaviour** of the new Open row are specified, not exercised.

## 10. Renders

All six views were rendered in both themes after the last mockup change and every PNG was viewed in full, in slices: app (2 per theme), lenses (2), legend (2), states (4), widths (7), motion (whole).

- Page metrics after the last render: 42 contrast pairs, 0 below target; `hidden-wells 0`, `split-pairs 0`, `brokenflags 0`, `bs-next-line 0`, `copy-ok true`.
- Seen: the muted hung backslash at 180px; both new contrast rows passing in both themes; the Working section with "2 can't verify", one Retry and one Open row; Settled today without a count at 180, 208 and 264px and in the sans-serif fixture; "Commands: this window only" in the unfolded list.
- One fix came from looking: the first Open row clipped its subtitle, which led to the rejection in section 7.
