SCORE: 9/10

Perspective: senior frontend developer on this codebase, round 5. Read: CHANGES-v5.md in full; SPEC.md v5 sections 2.5 and 3.7 in full, and 3.8, 4.2, 11 and 12 by search for the items under review; the score and must-fix headings of `r4-sol-developer.md`, not its body. I did not open the renders; nothing below judges appearance. Source claims were checked by reading files; nothing was built or run.

## 1. Verdict

All four of my round-4 amendments landed, and the four must-fixes sol-developer raised are answered with claims that match the source: the task-host defect is real, the lifecycle has the extra operations v5 names, and the preference store is an unconditional upsert. v5 is the first version where I found no false source claim. Two things still need a paragraph each before their phase: a backgrounded command's end never reaches the turn index as specified, and B9's emit point has to be a sequence cut inside the pump loop, not a line after the resume. Neither changes the design, so the score stays at 9.

### Round-4 amendment audit (mine)

| Amendment | Actual |
|---|---|
| 1. Re-key not atomic | **Landed.** Rows are keyed by a `MarkId` minted once; `threadKey` is a field; a re-key is one row write; the destination-wins table covers the restore call sites |
| 2. `reconnectHost` took `sms[0]` | **Landed.** `reconnectHost(key, preferSessionManagerId?)` (§4.2, line 785–787), with the banner-on-desktop-B test |
| 3. `/claude` end of replay | **Landed** as B9, with `unresolved: 'no-replay-marker'` for an older daemon. Emit point below |
| 4. Restore bypasses `appendExecution` | **Landed.** §2.5 says so. The withdrawal of "eviction calls forget" is correct: `appendExecution` keeps active, pending and pinned executions (`desktop-shared.ts:41–62`) |

### sol-developer's round-4 must-fixes, checked in source

| Item | Verified |
|---|---|
| **T0 task-host binding** | True and a defect today. `persist` writes `ownerProcessId: undefined` and no host (`tasks.svelte.ts:136–149`). The resolver falls back to the desktop's first process with a session manager (`desktop-restore.ts:579–583`). `taskStore.bindSession` (366) has no caller; the only `bindSession` calls are `widgetPanelStore`'s at 709 and 1046, which is where `bindOwner` belongs. `LayoutHandler.cs:446` reads `ownerProcessId` for any attachment, so the owner column needs no backend change as far as that read shows |
| **Lifecycle operations** | True. Rename at `execution-actions.svelte.ts:1058–1060` (`pendingExec.id = executionId`, `startTime` reset), collision branch at 1054–1056. `sm:exec:routed` at 1111–1132 splices the pending row, or ends it when `stopRequested`. `markBackgrounded` (487–499) writes `endTime` and `backgrounded`. System rows are created ended (512–519). `onRetireExecution` / `onRetireProcess` exist and `retireProcess` fans out to `retireExecution` (`process-runtime.ts:53–67, 93–94`); `unbind` is not a retirement, as the spec says |
| **B8 against `SessionStore`** | True: `SetUiPreference` is an unconditional upsert; `ui_preferences` has `updated_at`; there is no delete. Three nullable columns is an additive migration. The conditional set is one `INSERT … ON CONFLICT DO UPDATE … WHERE` under the existing `_connectionLock` |
| **Restoration barriers** | True: the history callback's failure path is only `console.warn` (`desktop-restore.ts:1559–1562`), and `completedMeanwhile` exists as described (1545–1550) |

## 2. MUST-FIX to reach 9/10

None. Two amendments are required before the phase named; each is a paragraph.

1. **§2.5 — a backgrounded command never finishes in the index (before 1c-i).**
   - The spec says a backgrounded turn "stays a live turn" and that "its real end arrives later as a process exit".
   - `markBackgrounded` sets `endTime` and then calls `ctx.deleteExecutionProcess(executionId)`, which unbinds the route. A console command has no process exit; its end is `sm:exec:complete`, and that handler returns at `if (!processId) return` (`execution-actions.svelte.ts:1180–1181`) because the route is gone. I read that handler only; the other completion paths should be checked for the same guard.
   - Even if it did not return, `endExecution` is idempotent on an execution that already has `endTime`, so it would not call `turnIndex.finished`.
   - Result as specified: the turn stays in the index for the page's life, and its row says working until the process is retired.
   - Change: the completion handlers call `turnIndex.finished(executionId, …)` for a backgrounded turn directly, before the route check. That is a second caller of `finished`, so "`endExecution` only" in the API comment becomes "`endExecution`, and the completion handlers for a backgrounded turn". Add it to the unit-test table as "running → backgrounded → `sm:exec:complete`", since the existing row assumes a process exit.

2. **§3.7 / B9 — where `process.replayed` is emitted (before 2b-ii).**
   - It cannot go after `await managed.ResumeAfterAttachAsync()` in `ProcessRpcHandler` (line 1090). For a pipes process `ResumeAsync` does nothing under the gate (the snapshot branch is `_hasScreen` only, `PtyOutputPump.cs:409–419`) and then starts the ordinary drain. `DeliverAsync` returns early when a send fails or nothing more can be taken (`549–552`), and I did not trace `WaitForCreditAsync`; a later `DeliverAsync` then finishes the replay. A marker written after the resume call returns can therefore precede replayed chunks.
   - The loop has no boundary between replayed and live chunks: both come out of `TakeNext()` in sequence order.
   - Change: capture the target sequence (`_ring.NewestSeq`) under `_lock` when the claim is taken, per claim epoch. In the `DeliverAsync` loop, inside `_deliverGate`, after committing the chunk whose `Seq` reaches the target, send the marker once through the same `TrySendAsync` path. If the target is already delivered or the ring is empty, send it at the first pass. For a screen process, send it after the snapshot frame in `ResumeAsync`.
   - "Before any live chunk" then means "after the last chunk that existed at claim time", which is the cut the page needs. State it that way.
   - A marker send that fails stays owed and is retried with the next drain, like a chunk.

## 3. Should-fix

- **§3.8 "Choose host" has a stronger proof available.** The daemon keeps a persisted `TaskWorktreeRegistry` (task id → worktree root) and rejects a task-scoped git call whose `taskId` is not bound there (`GitRpcHandler.cs:351–356`). Verify the chosen host with a task-scoped call; fall back to matching path and branch from `git:worktree:list` only when the registry has no entry. Path and branch alone can match on two hosts that hold clones at the same path.
- **B8 tombstones and today's readers.** `GetUiPreference` and `GetAllUiPreferences` are used by `PortForwardService`, `SmConnectHandler` and `WatchRuleHandler`. Say that both filter `deleted_at`, or that tombstones are only ever written under the `inbox.` prefix.
- **B8 `by` tie-break** uses a window id minted at page load. A reload mints a new one, so a retry after reload of the same logical write can lose to itself; harmless, but say that a refused write whose `current.value` equals the intended value counts as applied.
- **§2.5 estimate.** With the completion-handler change above, 1c-i touches the `sm:exec:complete` path as well; adjust the line estimate and the hygiene test's scope (it guards `endTime`, not calls to `turnIndex.finished`; consider a second rule that only `desktop-shared.ts` and the named handler may call it).
- **CHANGES-v5 §6** can drop two items I was able to check: the `sm:reconnect` success payload is `{ sessionManagerId, state: 'reconnecting' }` (`SmReconnectHandler.cs:88–92`), and `git:worktree:list` rows carry `path`, `branch` and `isMain` as the frontend already reads them (`tasks.svelte.ts:202–204`).

## 4. What is already strong

- T0 as its own phase, ahead of the rail, fixing a defect that exists today, with a reversed-connect-order E2E.
- The lifecycle table: each operation tied to the line where it happens, retirement joined to the existing hooks with no new call site.
- Durable work keys chosen from what restore actually keeps (the attachment's daemon process id; the server execution id).
- Restoration results as data, with `unresolved` creating and deleting nothing. A failed history fetch is no longer read as "finished while you were away".
- Write order for an unwatched ending (record acknowledged before the mark is cleared), and the stated limit on what a reload guarantees.
- B8 moved to the write boundary: conditional set, tombstones, ranged list with `since`.
- The correction of v4's own wrong diagnosis of `hasConnectedRemotes`.

## 5. Answers to the open questions

I did not read §13 in v5, so these answer the questions as CHANGES-v5 states them.

1. **Presence constants (2 minutes, 60 seconds)** — keep both as internal constants with an injected clock; no setting.
2. **One `sm:reconnect`, then stragglers** — accept, with the caller's manager preferred; the 1d two-desktops test decides the straggler rule.
3. **The new one-line block result (`[data-block-result]`)** — acceptable from the implementation side: it is one element at the end of `ExecutionBlock` and gives the observer something that means "the outcome was readable". Keep it out of the E2E selectors that count block children.
4. **Preference rows versus a dedicated table** — rows are adequate with B8 as now specified; revisit with B5.
