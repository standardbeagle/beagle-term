SCORE: 9/10

Perspective: senior frontend developer on this codebase, round 7. Read: CHANGES-v7.md in full; SPEC.md v7 by search for the items under review (the `rail-graph` passage and budget table in §2.5, the turn-identity and write-rule rows of §3.7, the backend test list in §9.3, and the B8 and B11 rows of §11); the score and must-fix headings of `r6-sol-developer.md`, not its body. I did not re-read §12 or the renders, so nothing below judges phasing changes or appearance. Source claims were checked by reading files; nothing was built or run.

## 1. Verdict

Both of my round-6 corrections are in, and the first is now right against the code: the turn finishes in `onSmComplete`, before the hold that used to swallow a backgrounded command's completion. My second correction rested on a false premise, and v7 was right to say so: a docked tile does have an execution. The design it adopted (index by work key, `adopt`, tile created before the old block is retired) is sound either way. Every source claim I checked this round is true, and v7 is candid that the agent turn id it was asked to read "from source" does not exist and needs backend work. I have no must-fix; four notes below are for the phases that implement them.

### My round-6 corrections

| Correction | Actual |
|---|---|
| 1. Completion is `sm:complete`, not `sm:exec:complete` | **Landed and correct.** `SmHandler.cs:51` forwards `sm.complete`; `:177–186` sends `sm:exec:complete` for `clear`/`cls` only. `onSmComplete` (`execution-actions.svelte.ts:1239`) holds an unrouted completion at 1249. Putting `turnIndex.finished` first, before the dismissed and route checks, fixes it. The fallback `getExecutionProcess(id) ?? turn?.processId` lets the completion reach the backgrounded block as well. The early-completion case is right: `earlyEvents.release` at 1083 replays after the rename |
| 2. A docked tile has no execution id | **My premise was wrong.** `createDesktopPtyTerminal` (716–729) calls `createPtyExecutionForProcess` (635), which mints and appends a block for the tile. The correction v7 made anyway is the better design: the index is keyed by work key, `executionId` is optional, and `adopt` only moves the owner |
| Should-fixes | Follow-scroll before measuring, the block's own `.pane` as clip root, `measure` awaited by the consumer, and the B8 churn estimate are all stated |

### Other claims verified

| Item | Verified |
|---|---|
| **Tile exit path** | `process:exited` → `settleExitedInlinePty` → `openBlocksHolding` matches a block by live session **or** by a `pty` output's `attachSessionId` (`desktop.svelte.ts:1234–1257`), so a tile's exit does arrive there with the daemon id. My round-6 doubt is answered |
| **Exited tile after reload** | Restore removes a tile proven exited (`desktop-restore.ts:2070–2081`). Opening the task's details instead of a dead tile is the right destination |
| **Backgrounded badge** | The template tests `backgrounded` before the exit code (`ExecutionBlock.svelte:235–244`), so the stated behaviour change is real and correctly called out. No Playwright spec asserts the "(backgrounded)" text on a terminal block (the two hits are agent-chat and perf specs) |
| **B9** | `TryPeekRun` (`DetachOutputRing.cs:414–437`) joins adjacent chunks of one page bounded only by bytes, and `TakeNext` calls it at `PtyOutputPump.cs:609`. A `throughSeq` bound is one more condition in that loop, and passing `long.MaxValue` when no marker is owed keeps today's behaviour |
| **B10** | `MaxCapturedOutputBytes` is 8 MB (`GitServiceBase.cs:19`). One reply with a stated cap is simpler and removes the stale-cursor question |
| **B11 sources** | Real. ACP: the only 0 → 1 of `TurnInFlight` is the `CompareExchange` in `AcpService.cs:456`. Copilot: `TurnInFlight = true` at `CopilotRpcHandler.cs:322`, 573, 866, cleared at 330, 581, 921; `busy` on attach at 1038. Neither reports a turn number today, so B11 is new work, as v7 says |
| **B8** | The decision table fits `SessionStore`: read, decide and write under the existing connection lock in one transaction. Seven nullable columns are additive. Tombstones confined to `inbox.` keeps today's readers clear of them |

## 2. MUST-FIX to reach 9/10

None.

## 3. Should-fix

- **§2.5 `rail-graph` and the test runner.** There is no `$effect.root` anywhere in `lib` today, and under vitest Svelte resolves to its server build, where effects do not run. So the membership effect and the "standing reader" effect can only be tested mounted. Two changes make the controller testable in the ordinary gate:
  - drive membership from explicit `add(desktopId)` / `remove(desktopId)` calls at the sites that already create, remove and restore desktops, with the effect kept only as the standing reader;
  - state that every `rail-graph` assertion about derivation counts lives in the mounted suite, and that the unit tests cover the pure node builder only.
- **§2.5 dock order: two blocks hold one process for a moment.** With tile → adopt → retire, the tile's block and the inline block both name the daemon process until the retire. That is safe only if nothing flushes in between, since a mounted tile block sends `process:attach` and takes the stream. CHANGES-v7 lists this as untraced. Make it a rule in the spec ("no flush between `addProcess` and the retire"), and assert it in the dock test by counting `process:attach` sends.
- **B11 `/claude`: say which writes start a turn.** `ClaudeChat` also writes permission answers and control messages to the process. Only the user-message write may carry `turnStart: true`; name the call site, and test that answering a permission prompt does not advance the turn.
- **1c-i unit tests that mention `backgrounded`.** Five frontend test files do (`execution-actions.test.ts`, `desktop.test.ts`, `desktop-lifecycle.test.ts`, `inline-pty-lifecycle.test.ts`, `acp-activity.test.ts`). I did not read their assertions; 1c-i's "existing specs untouched" claim should be checked against the first four, since the badge now changes on completion.

## 4. What is already strong

- The completion fix is placed where the event is actually lost, with the early-arrival replay named and tested.
- `turnIndex.pending` moved to the one submit site, so tile creation and system rows register nothing.
- Turn identity taken from the work itself, with the missing agent turn id admitted and assigned to the backend instead of minted in the page.
- Tombstones that remember the turn they deleted, and a rekey source that refuses everything and names its destination.
- B9 bounded at the ring, where the coalescing happens.
- One owner for node derivations that outlives lens switches and a collapsed rail.
- Failures never folded into an overflow summary; host incidents derived, not stored.
- A "Not verified" list that again names the real open points.

## 5. Answers to the open questions

I did not read §13 in v7; these answer the questions as CHANGES-v7 states them.

1. **Presence constants** — keep both internal and clock-injected.
2. **`/claude` turn id: server-counted but client-prompted** — acceptable. The chat is the only party that knows a user message from a control write, and the count lives beside the process. If the CLI's stream turns out to carry a per-turn id, prefer it.
3. **One `sm:reconnect` for the caller's manager, then stragglers** — accept; the 1d test decides.
