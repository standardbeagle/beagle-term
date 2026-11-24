SCORE: 9/10

Perspective: senior frontend developer on this codebase, round 6. Read: CHANGES-v6.md in full; SPEC.md v6 §2.5 (lifecycle), §3.1 (observation), the thread-row model in §3.7, the B8–B10 rows of §11, and §12–13 in full; the score and must-fix headings of `r5-sol-developer.md`, not its body. I did not open the renders; nothing below judges appearance. Source claims were checked by reading files; nothing was built or run.

## 1. Verdict

v6 answers both of my round-5 amendments and sol-developer's five must-fixes, and the deletions that follow the "no old data" direction make the design simpler without touching the runtime rule that a failed restore deletes nothing. One of my amendments was answered at the handler I named, and that handler is the wrong one: I pointed at `sm:exec:complete` in round 5 after reading only that handler, and the spec followed me. The real completion of a console command is `sm:complete`. That and the docked tile's missing execution id are both one-paragraph corrections inside phase 1c-i, so the score holds at 9, but the first one must be made before any code is written from §2.5.

### Round-5 amendment audit (mine)

| Amendment | Actual |
|---|---|
| 1. A backgrounded command never finishes | **Design landed; wrong handler, and the error is mine.** "Completion belongs to the turn, `endTime` to the block" is the right model, and finishing the turn before the route check is the right fix. But it is placed in `sm:exec:complete`. See amendment 1 below |
| 2. B9's emit point | **Landed.** Cutoff and epoch captured with the claim; marker sent inside the `DeliverAsync` loop after the cutoff chunk, at once for an empty ring, after the snapshot frame for a screen process; a failed send stays owed. This matches the pump: `_claimEpoch` and `_ring.NewestSeq` are read under `_lock` in `ResumeAsync`, and the pipes commit already compares `next.ClaimEpoch == _claimEpoch` (`PtyOutputPump.cs:409–419, 556–558`) |

### What I verified for sol-developer's round-5 must-fixes

| Item | Verified |
|---|---|
| **Dock promotion** | True as described. `inline-pty-dock.ts` takes the live session, removes the block, calls `ctx.retireExecution(executionId)`, then creates the tile with `attachSessionId: daemonProcessId` (~91–116). Calling `promote` before the retire, with a retire hook that only removes a turn still pointing at the retired id, is correct. One gap: amendment 2 |
| **Observation** | True. `.ai-chat` is the root (`AiChat.svelte:491`), `.chat-header .status` is fixed chrome (500), `.messages` is the scrolling list (535). A geometry check at the ending fixes the real flaw in v5: an observer delivers nothing for a target that stays in view |
| **B8** | Sane against `SessionStore`. `ui_preferences` is `(key, value, updated_at)`; five nullable columns and a counter are additive. One row per thread with a derived key means two windows meet on one row, and a re-key of one row in one transaction is atomic, which is what my round-4 objection needed |
| **B10** | True. `GetDiffSinceBase` returns `null` for a failed `merge-base`, an empty sha, and a failed `git diff` alike (`GitStatusService.cs:166–179`), so the three are indistinguishable today |
| **Phases** | 2b-i → 2b-ii → 2b-iii is the right order, and 2b-ii states its limit. Each phase can ship alone as written |

## 2. MUST-FIX to reach 9/10

None that changes the design. Two corrections are required in phase 1c-i before implementation.

1. **§2.5, §12 (1c-i), the unit-test table — the completion handler is `sm:complete`, not `sm:exec:complete`.**
   - `sm:exec:complete` is sent by the backend in one case only: a `clear` / `cls` / `clear-host` that it handles locally, with `exitCode = 0` (`SmHandler.cs:177–186`). Its frontend handler is at `execution-actions.svelte.ts:1173`.
   - The completion of every real console command is the daemon's `sm.complete`, forwarded as `sm:complete` (`SmHandler.cs:51`) and handled by `onSmComplete` at `execution-actions.svelte.ts:1239`.
   - `onSmComplete` does not return on a missing route; it calls `earlyEvents.hold(…)` (line 1249). After `markBackgrounded` has unbound the route, the completion is held, nothing replays it, and it ages out. So the turn never finishes, exactly as before.
   - As specified, the test "running → backgrounded → `sm:exec:complete`" would pass while a real backgrounded command stayed "working".
   - Change: `turnIndex.finished(payload.executionId, { exit, reason: 'complete' })` goes at the top of `onSmComplete`, before the route check and before the dismissed check is allowed to return for a backgrounded turn. Keep the call in `sm:exec:complete` too; it is harmless there.
   - A completion that arrives before `sm:exec:started` finds no turn under the server id, so `finished` is a no-op; the held event's replay calls `onSmComplete` again after the rename and finishes it then. State that, and add it as a test row.
   - The second hygiene rule's allowed callers become `desktop-shared.ts`, `onSmComplete`, the `sm:exec:complete` handler and `process:exited`.

2. **§2.5 — a docked tile has no execution id.**
   - The tile is a desktop process (`tileId`) with a desktop-level PTY (`createDesktopPtyTerminal(tileId, …)`); no `Execution` is created for it. CHANGES-v6 lists this as unverified.
   - `promote(workKey, { executionId: tileExecutionId, processId: tileId })` therefore has nothing to pass, `Turn.executionId` is declared required, and `forDesktop` is "keyed by executionId".
   - Change: key the index by the work key once a turn has one (by execution id only before that), make `executionId` optional, and have `promote` clear it and set `processId: tileId`. The retire-hook rule ("only if the turn still points at the retired id") then holds trivially.
   - `process:exited` at `desktop.svelte.ts:1202` is the store's inline-PTY handler (`settleExitedInlinePty`). Putting `finishedByWorkKey` first in it works for a tile only if a tile's exit also arrives as `process:exited` with the same daemon id. I did not trace the tile's exit path; confirm it in 1c-i, and the dock → exit test must use a real tile.

## 3. Should-fix

- **§3.1 measure after the follow-scroll, not just after `tick()`.** For a terminal tailing a long command, inserting the result line grows the block; the scroller's follow-to-bottom runs after the DOM update. If it runs later than `tick()`, the end sentinel is below the fold at the moment of measurement and the most common watched case files a row. The spec's own mounted test ("a tall block, tailed to its end, whose result line is inserted by the ending") is the check; say in the contract that the terminal's probe resolves after its own follow-scroll.
- **§3.1 name the terminal's clip root.** "The transcript scroller of its Terminal" is the nearest `.pane` ancestor (`Terminal.svelte:1626`, `overflow-y: auto`); with splits there are several, so the probe must use the block's own pane.
- **§3.1 `measure` is asynchronous and `turnIndex.finished` is not.** Say that `onEnded` delivers the transition and the consumer awaits `measure`, and that the generation check covers a turn that restarted in between.
- **B8 row churn.** Every tracked command over 5 seconds writes a thread row and, if watched, deletes it into a 7-day tombstone. That is fine at one user's volume; state the expected order of magnitude so nobody is surprised by the table's size.

## 4. What is already strong

- "Completion belongs to the turn; `endTime` belongs to the block." This removes the ambiguity that produced three rounds of lifecycle findings.
- One geometry measurement per ending, with named clip roots that exist in the DOM today.
- The result line as a property of the block (taller than its pane when it ends), not of where the user had scrolled.
- One row per thread with a derived key; one write at an ending; re-key as one transaction.
- B9 written against the pump as it is, with the claim epoch on both the marker and the attach reply.
- B10's typed result in place of three kinds of `null`.
- Deleting the legacy paths outright, while keeping "unresolved creates nothing and deletes nothing" for live sessions.
- The "Not verified" list again names the right things; the tile's execution id was on it.

## 5. Answers to the open questions

1. **Presence constants** — keep 2 minutes and 60 seconds as internal, clock-injected constants; both err toward an extra row, which is the safe direction.
2. **One `sm:reconnect` for the caller's manager, then stragglers** — accept; the 1d two-desktops-one-host test decides the straggler rule and the request count.
