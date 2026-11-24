SCORE: 9/10

## 1. Verdict

v11 removes the deadlock I reported in round 10: no I/O happens under the turn-state lock, and the pending-start commit keeps the protection the lock was bought for. The designer's narrowing of my acceptance criteria is correct, and I accept it: a same-process attach or kill already waits behind a blocked input today. I found no remaining contract defect that should stop implementation. Section 2 lists five things the implementation must get right that the spec leaves open or slightly wrong; none changes the design.

Read this round: `CHANGES-v11.md` in full, SPEC v11 §2.5 (the cell and splitter rules and the budget table) and §3.7 (the state type, the wire path, the `/claude` table and the case table), the scored part of `r10-sol-developer.md`, and my own r10. Not re-read: §§3.1–3.6, 3.8, 4–7, the mockup and the PNGs.

## 2. MUST-FIX to reach 9/10

None blocks the score. These are the points to settle while implementing, in the order they will come up.

1. **The splitter must not read its own cells reactively. — §2.5, "One splitter per coarse store"**
   The spec says the splitter "sets a cell only when the projection differs from the one held". If "the one held" is read from the `SvelteMap` inside the `$effect`, the effect subscribes to the cell it then writes. Every real change then runs the splitter twice (the second pass finds no difference), which breaks the "1 splitter pass" row of the budget. Keep the last projections in a plain, non-reactive `Map` beside the `SvelteMap` and compare against that, or wrap the read in `untrack`. Put the comparison in `rail-cells.ts` with the projections, so the ordinary gate tests it; effects do not run under vitest.

2. **Seed the cells synchronously when the controller is created. — §2.5, "Lifetime"**
   An `$effect` first runs after the current flush, so for one pass every derivation reads `undefined` and yields no nodes. Run each projection once, directly, in the controller's constructor before creating the effects. The "desktop created after mount" case then stays the only one that goes through the `undefined` path.

3. **Say what happens to a recorded `earlyResult` when the write then throws from the write or flush. — §3.7 `/claude` table, row "the write threw from the write or the flush"**
   With no turn open, that row does `Begin(uncertain: true)` and does not mention `earlyResult`. If one was recorded, the result that would end this turn has already been consumed, so the turn stays open until a later result. Apply it: `Begin(uncertain: true)` then `End` with the early result in the same hold, as the success row does. Clear `earlyResult` on every exit from the commit.

4. **`queuedStart` should be a count. — §3.7 `/claude` table, rows "the write returned, and the turn that was open is still open" and "a `result` line, a turn is open"**
   As a boolean, a second overlapping prompt (C, sent after a second unconfirmed Stop) is folded into the first. If the CLI answers each message, C's result is ignored while no turn is open, or ends the *next clean* turn D early and reports it "finished" with no `uncertain` flag. That is the guess the spec's own rule forbids. Count queued starts; each result that ends a turn begins the next uncertain one while the count is above zero. The stated limit for a CLI that folds prompts is unchanged in kind.

5. **ACP: fix the lock order for "`End` and the idle in one hold". — §3.7 "Queued under the lock, written outside it"; CHANGES §4 item 2 and §10**
   Raising `SessionIdle` under the state lock runs `AgentSurface.SendGated`, which takes `_gateLock` and then `_sendChainLock` (`AgentSurface.cs:89–133`), and the first link of a chain starts its write synchronously up to the first await (line 105). So the order is state lock, then gate lock, then chain lock. Two rules follow: nothing may take the state lock while holding `_gateLock` (take the attach snapshot before or after the gate, never inside it), and the handler must do nothing under the state lock beyond record-and-enqueue. CHANGES lists `Journal.RecordAndResolveOwner` as unread; read it before relying on this. If it does file I/O inline, have `End` return the snapshot and enqueue the idle through a small ordered queue instead of raising the event under the lock.

## 3. Should-fix

1. **File the blocked-kill defect separately. — §3.7 "What stays blocked while a write is blocked"**
   Confirmed in source, wider than stated: `process.kill`, `process.attach`, `process.transcript`, `process.resize` and `sm.stop { processId }` all resolve to the `process:<id>` chain (`DispatchOrdering.cs:99–101, 113, 207–211`), and `HandleProcessInput` calls the synchronous `WriteInput` on that chain. So closing a `/claude` chat, or shutting down its desktop, hangs behind a blocked stdin write. It predates B11 and is rightly out of the rail's scope, but v11's "always admit the prompt" makes the blocked write easier to reach, so it should be tracked.

2. **Correct a count. — §2.5, "Why a splitter and not a call at each mutation site"**
   `updateProcess` appears twelve times in `desktop.svelte.ts` including its definition, not fifteen callers. The argument for a splitter does not depend on the number.

3. **The `structure` splitter has three inputs. — §2.5 cell table**
   It reads desktops, session managers and connection states to resolve a process's host. A session-manager map replacement therefore runs it. That is cheap and correct, but the budget test should count it, so a connect burst shows up as a number.

4. **Two owners delete cells. — §2.5 "Lifetime"**
   Both the splitter ("a cell whose key is gone is deleted") and entry disposal delete a desktop's cells. Harmless, but pick one in the code so a later change does not have to keep both right. The splitter is the natural owner, since it also owns `host` and `unowned` cells that no entry covers.

## 4. What is already strong

Verified in source this round:

- **Pending-start commit.** `overlapped` is captured when the `turnStart` arrives, so a result that ends the open turn during the write still makes the new turn `uncertain`. The reader's `End` never waits on a pipe. Snapshots read fields only, so `sm.listProcesses` (the manager's chain) and every other process answer while a write is blocked.
- **One write in flight per process.** `process.input` is on the `process:<id>` chain and stays there even though it bypasses execution slots (`DispatchOrdering.cs:354–356`), so each private field is a single value, as the spec says.
- **The narrowing.** `Process` is `Scoped("process", processId)` (113) and covers kill, input, attach, resize, transcript (207–211). The designer's claim holds, and the acceptance test with a kill from outside the daemon is the right substitute.
- **`uncertain` in place of `unknown`.** One flag, carried in the snapshot, and no reset rule. The "may have finished" wording is honest about what the daemon can prove.
- **The five coarse inputs.** `desktops` is one `$state` array replaced by `updateDesktop` and `updateProcess` (`desktop.svelte.ts:94, 305–313`). Tasks replace `byDesktop` at 157, 184, 313, 327, 360, 372, 383, and `mutate` writes a task in place first (153–158), which the projection's field copy handles. Widget panels replace their map at 146 and 474.
- **The per-process `process.turn` chain** and the pending measurement holding a `TurnRef` close my r10 should-fixes 1 and 4. Should-fix 3 is added to the limit sentence. Should-fix 2 is taken, subject to item 5 above.

## 5. Answers to open questions

1. `USER_PRESENT_MS` and the 60s window: keep both internal and clock-injected; tune from real use.
2. B11 for `/claude`: measure how the CLI treats a message sent during a turn before adding a "start clean" action. Until then the uncertain row with Open is enough.
3. One `sm:reconnect` then the stragglers: keep it, decided by the two-desktops-one-host test in 1d.

Review file: `C:\Users\dev\work\beagle-term\test-results\sidebar-design\reviews\r11-fable-developer.md`. No other file was modified; nothing was built or run.
