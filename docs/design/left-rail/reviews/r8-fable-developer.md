SCORE: 9/10

Perspective: senior frontend developer on this codebase, round 8. Read: CHANGES-v8.md in full; SPEC.md v8 by search for the items under review (the dock rule and `railGraph.sync` in §2.5, the race table and the opening of the write rule in §3.7, the backend test list in §9.3, the 1c-i phase row); the score and must-fix headings of `r7-sol-developer.md`, not its body. I did not read the full B11 row, §12 or the renders. Source claims were checked by reading files; nothing was built or run.

## 1. Verdict

Moving agent turn state to the daemon is the right decision, and v8 costed it honestly: it found that the pipes path reads 32 KB chunks and has no line assembly, so B11 is medium and not small. Every source claim I checked is true, including the two turn-starting call sites, which are the only ones. Both of my round-7 notes landed. I have no must-fix; three notes below are for B8 and B11 when they are implemented.

### My round-7 notes

| Note | Actual |
|---|---|
| `rail-graph` membership by explicit calls | **Landed.** `railGraph.sync(ids)` from `setDesktops` plus the two resets. I checked the store: `desktops` is assigned at exactly four places in `desktop.svelte.ts` — 595 (`setDesktops`), 1344 and 1701 (resets), and 306, which maps an updater over the list and cannot change membership. So the three call sites cover it |
| No flush between `addProcess` and the retire | **Landed** as a stated rule (§2.5), with the dock test asserting exactly one `process:attach` |
| Which `/claude` writes start a turn | **Landed and verified**, below |
| Tests that mention `backgrounded` | Four files read by the author; five others listed as unread. Acceptable as stated |

### Claims verified this round

| Item | Verified |
|---|---|
| **Pipes output has no line assembly today** | True. `ReadOutputAsync` reads into a `ReadBufferBytes` (32 KB) buffer and hands each chunk to `_pump.Append` and the transcript (`ManagedProcess.cs:741–779`). The assembler is new work, and that loop is where it goes |
| **Stdout is clean for the assembler** | A pipes process is a `PipeProcessConnection`, which redirects stderr and drains it on its own path with a per-line cap (`PipeProcessConnection.cs:86–124`). So stderr cannot interleave into the JSONL the assembler scans, and a bounded line drain already exists there to copy |
| **Turn-starting call sites** | `buildClaudeUserMessage` is used at `ClaudeChat.svelte:546` and `:1076` and nowhere else. Every write in the component goes through one `sendResponse` (472–477), so permission answers, question answers and interrupts share the path but not the builder. Marking `turnStart` by call site is therefore unambiguous |
| **Page hop** | `processStore.sendInput` is a void `send('process:input', …)` (`process.svelte.ts:482–491`). A separate correlated `startTurn` leaves it untouched for every other write |
| **GUI relay** | `ProcessHandler.cs:276` rebuilds the payload as `{ processId, data }`, so any extra field is dropped today, and the reply is read only for a refusal (277–279). Both changes v8 names are needed |
| **ACP ordering** | `AcpRpcHandler.cs:388–389` calls `_ = _acp.StartTurn(…)` and then replies `{ ok = true }`. `StartTurn` validates synchronously and flips `TurnInFlight` with a `CompareExchange` (`AcpService.cs:451–459`), so the ordinal exists before the reply is written and can ride on it. A fast turn can complete before the reply; the race table's first row covers exactly that |
| **Race table** | Coherent. `report` as a max-merge makes arrival order irrelevant; a late start reply at or below `completedOrdinal` fires nothing; a refusal or a disconnect before the reply writes nothing and the next attach is authoritative |

## 2. MUST-FIX to reach 9/10

None.

## 3. Should-fix

- **B8 "different incarnation: refused always" and a task whose worker is replaced.** The re-stamp to `(toInc, 0)` is specified for a resume, where `ui:pref:rekey` runs. A task row mirrors its worker's incarnation. I found no rule in the spec for a task that gets a different worker without a resume (a new worker started for the same task). As written, that row's writes would be refused for good. Either the task row carries its own incarnation (the task id) with the worker's `(inc, turn)` as a field, or assigning a worker re-stamps the row the way a resume does. Add the case to the B8 tests.
- **B11 assembler: line endings and where it runs.** Strip a trailing `\r` before parsing; this stream has carried CR line endings before. Run the scan after `_pump.Append` and outside the ring lock, as the transcript append already does, so a slow parse cannot stall delivery. Gate it on pipes mode so no PTY pays for it.
- **B11 "stops reporting until the next `turnStart`" after an over-long line.** State what the open turn becomes at that point. If it stays open, the next result line would end the wrong turn under "End completes the oldest open turn". The simplest rule: overflow marks every open turn's state unknown, the page shows `unresolved`, and the next `turnStart` begins from a clean count.
- **§2.5 `railGraph.sync` at the resets.** A reset empties `desktops` while the app is re-initialising. Say that `sync([])` disposes every entry, so a re-initialise cannot leave derivations from the previous session alive.

## 4. What is already strong

- The daemon owns turn state; the page only reports what it is told, with a merge that cannot move backwards.
- Reconciliation by comparing ordinals, so it no longer matters which notifications a replay happened to deliver.
- `unresolved` when the daemon cannot say, never a guess.
- The premise check on "already line-buffered", with the cost re-estimated instead of the finding buried.
- Ordering by `(incarnation, turn)` with no timestamp anywhere in the decision.
- A correlated `startTurn` beside an unchanged fire-and-forget `sendInput`, which keeps the change to the PTY input path at zero.
- The reorder of `Begin` ahead of `*.created` is flagged as untraced with a named fallback, not asserted.

## 5. Answers to the open questions

I did not read §13 in v8; these answer the points CHANGES-v8 leaves open.

1. **Presence constants** — keep both internal and clock-injected.
2. **One result line per queued user message** — do not depend on it. The composer is disabled while a turn runs, so the page sends one at a time; keep that as the contract and treat a second open turn as the overflow case above.
3. **`Begin` before `acp.created` / `copilot.created`, or a `turnBegan` notification** — prefer the notification. It needs no reordering inside two services whose create paths were not traced, and the page's max-merge already handles it arriving in any order.
4. **One `sm:reconnect` for the caller's manager, then stragglers** — accept; the 1d test decides.
