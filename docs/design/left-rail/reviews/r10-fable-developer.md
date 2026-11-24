SCORE: 8/10

## 1. Verdict

v10 fixes my round-9 must-fix properly: a `/claude` prompt is never refused for turn bookkeeping, and the three refusals that do exist get a real, correlated path to the chat that sent the input. The single `apply(key, kind, state)` ordered by `stateVersion` is simpler than v9's two calls and I could not break it on one wire. The score stays at 8 for one reason: the state lock is now held across a blocking stdin write, and that same lock is taken by the stdout read loop and by every attach and list snapshot. I judge that unsafe, and I have to own part of it: my round-9 should-fix 3 offered "hold the state lock across both" as one of two options. Having traced who else takes the lock, I withdraw that option.

Read this round: `CHANGES-v10.md`, SPEC v10 §3.7 (the state type, the wire-path and refusal tables, `agent-turns`, the reconcile table and its four orders), and the scored part of `r9-sol-developer.md`. Not re-read: §§2–7, the mockup, the PNGs.

## 2. MUST-FIX to reach 9/10

1. **Do not hold the turn-state lock across `WriteInput`. — §3.7 wire-path table (daemon row), "Why the lock is held across a blocking write", the `AgentTurnState` "One lock" bullet; B11; §9.3**

   What the write is: `ManagedProcess.WriteInput` (409–434) is a synchronous `Write` + `Flush` on `_process.StandardInput.BaseStream` (`PipeProcessConnection.cs:190`). It has no timeout and blocks for as long as the child does not drain its stdin and the pipe is full. The pipe is small: about 64 KB on a Linux host, and the OS default of a few KB for the local Windows daemon. A pasted prompt exceeds that routinely.

   Who else takes the lock in v10:
   - the read loop, in the assembler's `End`, when it holds a complete `result` line;
   - **every snapshot**: the `process.attach` reply and the `sm.listProcesses` row for a pipes process (§3.7, "A snapshot for an attach or list reply is taken under it too").

   The failing sequence is the one v10 was written for. The CLI ignores an interrupt and is not reading stdin; Stop settles locally after 5s; the user sends the next prompt, larger than the pipe. `WriteInput` blocks holding the lock. Then:
   - `sm.listProcesses` for that session manager blocks on the snapshot. That is the request restore uses to verify every process on the desktop, and it will not time out: the daemon heartbeats in-flight requests and deadlines are on silence. A reload hangs restore for that host until the chat's process is killed.
   - If a `result` does arrive, the read loop blocks in `End`, stdout stops draining, the child blocks on its own write, and it never returns to stdin. That is a true deadlock, not a stall.

   Today the same blocked write stalls only that process's own input chain. So this is new blast radius, added by rail bookkeeping, on the path where the user is already dealing with a stuck agent. The spec lists it as unverified; I do not think it needs verifying against the real CLI, because the lock does not need to be held there at all.

   **Change:** never do I/O under the state lock. Replace "write, then begin, in one hold" with a pending-start flag:
   1. lock: set `startPending`; unlock.
   2. `WriteInput`, outside the lock.
   3. lock: if the write threw, clear `startPending` and leave. Otherwise, if `earlyResult` was recorded, `Begin` then `End` (two versions, `began` then `ended` queued in that order); else `Begin`. Clear both flags; unlock.
   4. `End` from the assembler, under the lock: an open turn ends as now. No open turn and `startPending` set: record `earlyResult` (with its outcome and `outputSeq`) and return. No open turn and no pending start: ignored, as now.

   This keeps everything the lock was bought for: a throw begins nothing, no snapshot ever shows a turn that did not start, and an immediate result is not lost between the write and the begin. Snapshots take the lock for a few field reads and can never wait on a pipe.

   **Acceptance (backend, Linux tier for the pipes path):** a child that does not read stdin, a `turnStart` larger than the pipe: `sm.listProcesses` and `process.attach` both answer while the write is blocked; killing the process releases the writer and begins nothing. An immediately answering mock CLI: `began` then `ended`, in version order, one ending. A result that arrives during the write while an earlier turn is open ends that turn, and the write then begins the next ordinal.

## 3. Should-fix

1. **Name the send path that keeps `process.turn` in version order. — §3.7 "One lock, and it orders what leaves"; CHANGES §9**
   v10's page rule drops anything not newer, so an out-of-order pair loses an event outright (a late `began` is dropped and the turn files nothing). v9's merge tolerated that; v10 trades it for simplicity, which I accept, but the order then has to be a designed property. For ACP and Copilot it is: `AgentSurface.SendGated` and the per-session chain. For `/claude` nothing equivalent exists: `process.turn` is sent from two threads (the input handler and the read loop), and `ServerClient`'s write lock is not FIFO, which is the exact reason `AgentSurface._sendChains` exists (its comment, 60–66). Specify a per-process outbound chain for `process.turn`, enqueued under the state lock and written outside it.

2. **ACP: the idle must carry the state captured at `End`, and be queued in order with the next `turnBegan`. — §3.7 agent table, ACP row**
   `End` happens at `AcpService.cs:484` in Core; the idle is raised at 489 and queued by `AcpRpcHandler`'s handler. "A change and the queuing of its notification happen in the same hold" is not true of that shape as written. A `StartTurn` admitted between 484 and 489 queues `turnBegan` (version n+1) ahead of the idle (version n); the page moves the mark to the new turn and drops the idle, and the finished turn's return is lost. The window is tiny and needs a prompt sent without having heard idle, but say how the rule is met: raise the idle inside the hold, or pass the captured snapshot with the event and keep Begin's queueing behind it.

3. **State the limit for an open return when a newer turn's beginning was never stored. — §3.7 reconcile table, "the row's `ret` is set"**
   A row holding turn 1's return, with state `{2, 1}` from a snapshot, is never touched, so turn 2's unwatched ending files nothing and turn 1's stale return stays. It needs turn 2's `began` write to be lost before a reload, which the "every acknowledged write, and no more" limit already covers. Add this case to that sentence so it reads as decided.

4. **The 2s measurement and a fast next turn. — §3.7 "The measurement belongs to a live ending"**
   Reconcile for a live `ended` waits up to 2s for `whenRendered`. Say that the wait holds a `TurnRef` and does nothing if a `began` for the next ordinal has moved the row meanwhile. The "every act names a turn" rule implies it; the test list in 9.3 should include it.

## 4. What is already strong

Verified in source this round:

- **Input always admitted.** `ProcessRpcHandler.HandleProcessInput` (709–760) writes unconditionally today, and v10 keeps that. `Begin` on an open turn changes nothing and bumps no version; `End` with no open turn changes nothing, so a surplus result is inert. No ordinal is skipped or reused.
- **The refusal path.** `sendInput` sends no correlation id today (`process.svelte.ts:482–490`). `ProcessHandler.Scope` (107–109) echoes only the request's correlation id, and its comment gives the reason. Line 279 passes `processId` and neither code nor holder, while the attach path at 470–483 passes both. The restored-chat misreport is real: `ClaudeChat.svelte:973–981` takes an uncorrelated error naming its attach target as a failed reattach. A correlated input error fails `lifecycle.isCurrent` there and at the spawn handler (1024–1026), so the new handler matching the chat's own input ids is the only one that acts. A `held-elsewhere` code with a process id reaches the store's existing handler (653–668) unchanged.
- **One `apply`.** Version-greater-or-drop with whole-state replacement removes v9's merge seams. Only a live `began` creates a mark. The pre-baseline holding area is one record per key, 32 keys, dropped on `forget`, matching `earlyOutput` (160–175). The attach's synthesized `*.created` sets no baseline (`AcpChat.svelte:323–361`), which closes my r9 should-fix 1.
- **Reconcile against both ordinals.** The table handles `{2,1}` against a mark at 1 (moved, no return), `{2,2}` (one write, one return for turn 2), and a second reload. Task rows use the same rule on the encoded turn, and a new `workerGen` is always greater, so a replaced worker supersedes without a special case.
- **Copilot begins only at the two send sites.** `CopilotRpcHandler.cs:322` (initial prompt) and 573 (`copilot.send` with no pending input request) are the only places a prompt is sent; the question-answer branch (566–569) sends none. The delta site keeps `TurnInFlight` for `busy` only.
- **My r9 should-fixes.** 1, 2, 4, 5 and 6 are taken as asked. 3 was taken in the form I now reject (must-fix above).

## 5. Answers to open questions

1. `USER_PRESENT_MS` and the 60s window: keep both internal and clock-injected; tune from real use.
2. B11 for `/claude`: resolved as far as the design goes. The result's success fields stay unverified and the "unset outcome" fallback covers it.
3. One `sm:reconnect` then the stragglers: keep it, decided by the two-desktops-one-host test in 1d.
4. CHANGES §7, "begin after the write, outside any lock" rejected: the rejection is right for that alternative, and the pending-start flag in must-fix 1 gives the same protection without the lock.

Review file: `C:\Users\dev\work\beagle-term\test-results\sidebar-design\reviews\r10-fable-developer.md`. No repository source was edited; nothing was built or run.
