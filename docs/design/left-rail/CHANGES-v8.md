# Left rail v8 — what changed since v7

Round 7: five reviewers at 9, sol developer at 8. Its three must-fixes were all about agent turns (B11). This round takes the coordinator's binding decision — **the daemon owns agent turn state and the frontend never infers it** — and the polish items from the other five reviews.

Files: `SPEC.md` (v8), `mockup.html` (v8), the twelve `mockup-*-{dark,light}.png` renders, this file. Nothing outside `test-results/sidebar-design/` was touched. No tman, no build, no commit.

## 1. The binding decision: the daemon owns agent turn state

### 1.1 What the spec now says (3.7, B11)

- **`AgentTurnState`** (`BeagleTerm.Core`): `{ turnOrdinal, completedOrdinal, lastOutcome?, lastCompletedAt? }`, with `Begin()` and `End(outcome?)` under one lock. `End` completes the oldest open turn; an exit ends every open turn.
- **ACP and Copilot** count the transitions of `TurnInFlight`. **`/claude`** counts input explicitly marked `turnStart`, and completes a turn when the daemon sees the CLI's stream-json result line.
- **Reconciliation compares ordinals** from `*.list`, `*.attach` and `sm:list-processes`. `isProcessing` is not an input anywhere. Which notifications a replay delivered no longer matters.
- When the daemon cannot say, the result is `unresolved` (`RestoreResult` reason `no-turn-state`), never a guess.
- Acceptance case, written as an E2E ("agent turns across a reload"): turn 1 done, turn 2 running, reload produces **no** return; turn 2's completion then produces **exactly one**.
- The page side is one small store, `lib/stores/agent-turns.svelte.ts` (`report` is a monotone max-merge; `stateOf`, `onBegan`, `onEnded`).

### 1.2 A premise in the brief that source does not support

The brief said the daemon's pipes path "already buffers line by line". It does not. `ManagedProcess.cs:743–779` reads **32 KB chunks** (`ReadBufferBytes`) and appends them (`_pump.Append` at 774, `AppendBase64` at 778). The only line splitting for `/claude` today is in the page (`utils/claude-pty.ts:160–163`).

So the **line assembler is new daemon work**, and B11 is sized **medium**, not small. The spec defines it: scan for `0x0A`, parse each complete line, test the **top-level** JSON `type === "result"` (a substring match would fire on a tool result that quotes one). A result line split across chunks is handled because recognition happens on assembled lines. The tail is capped at 4 MB; a line longer than that makes the process stop reporting turn state until the next `turnStart`, and the page shows `unresolved`.

### 1.3 The wire path, hop by hop

| Hop | Today (verified) | v8 |
|---|---|---|
| page | `process.svelte.ts:482–490`: `sendInput` is void, fire-and-forget `send('process:input', …)` | `processStore.startTurn` sends a correlated `request('process:input', { …, turnStart: true })` and gets `{ turnOrdinal }`. `sendInput` is unchanged for everything else |
| GUI relay | `ProcessHandler.cs:276` rebuilds `{ processId, data }`, dropping any other field; 277–279 read the reply only for a refusal | forwards `turnStart`, replies with the daemon's `turnOrdinal` |
| daemon | `ProcessRpcHandler.HandleProcessInput` (709–760) replies `{ processId, written: true }` at 757 | for a pipes process with `turnStart`: `Begin` **before** `WriteInput`, reply carries the ordinal |
| completion | none | new notification `process.turn { processId, turnOrdinal, completedOrdinal, outcome? }` → `process:turn` |

- **Which writes start a turn** (`ClaudeChat.svelte`): the initial prompt after init (546) and `handleSendMessage` (1076). Permission answers (493), question answers (507, 609), interrupts (519) and control errors (620) never carry `turnStart`.
- **Races.** A completion that arrives before the acknowledgement carries its own ordinal; a late acknowledgement at or below `completedOrdinal` is already finished and never shows Working. The same rule covers ACP, where `AcpRpcHandler.cs:388–389` starts the turn and replies `{ ok: true }` without it. Refused input and a disconnect before the acknowledgement each have a row in the race table.
- **Turns the daemon starts itself** (an initial prompt on create) have no request whose reply could carry the ordinal. The spec moves `Begin` ahead of `acp.created` / `copilot.created` for that case. Today the turn starts after it (`AcpService.cs:392` then 406; `AcpRpcHandler.cs:263`; `CopilotRpcHandler.cs:300` then 322). **The reorder was not traced**; the stated fallback is one `turnBegan` notification with the same payload.
- **An idle that ended no turn changes nothing.** ACP also raises `SessionIdle` after a resumed load (`AcpService.cs:402`), so completions report the whole state and the page reads `completedOrdinal` moving.

### 1.4 Ordering uses the ordinal (B8)

- Rows carry `inc` (incarnation: the persisted attachment id) and `turn` (an integer). `ui:pref:set { key, value, inc, turn, rev, by }`.
- Same `inc`, higher `turn`: applied. Lower `turn`: refused as stale. Different `inc`: refused always. Tombstones keep `(inc, turn)` and refuse a write-back of the turn they deleted.
- **No timestamp is compared.** `turnStartedAt` is display only.
- **A resume supersedes explicitly**: `ui:pref:rekey { from, to, fromInc, toInc }` moves the row and re-stamps it, and every task row mirroring that worker, to `(toInc, 0)`. The resumed conversation's first turn is `(toInc, 1)` and wins by the ordinary rule.
- Notices are keyed `notice:<kind>:<hostKey>:<daemonInstanceId>`, which removes the last use of time for ordering.
- Tests named in the spec: equal and decreasing timestamps still supersede; stale turns are refused; a resume advances; tombstones keep their protection.

**Deleted:** the transcript-header turn counter from v7, and every place the page derived a turn from `isProcessing` or from replayed events.

## 2. Polish

| Item | From | v8 |
|---|---|---|
| Copy feedback | Fable UX, sol appearance | the glyph becomes a check for 1s in the same box, and one "Copied" goes to the live region. No toast. Failure says "Couldn't copy". Drawn at 180px |
| Copy target and order | Fable appearance, sol UX | 18×15 glyph, 24×24 target. DOM order is well, Allow, Deny, Copy, so Tab reaches the decisions first. Focus ring drawn at 180px |
| Unknown exit | Fable UX | footer reads "exit unknown"; the header's `—` gets a tooltip |
| Long outcomes in the footer | sol appearance | a badge that is a sentence is cut at its dash ("Abandoned"); the footer is always one line. Drawn |
| One spelling | Fable UX | "failed · exit 1" in rows, renders and E2E text |
| Agent rows before B11 | Fable UX | a per-phase table in 12; a 2b-ii build without B11 says "Commands and terminals only · agent turns aren't tracked yet" in the scope line |
| `›\` line at 180px | Fable UX, Fable appearance | the backslash hangs in the well's right padding (see 4) |
| `--base main` | Fable appearance | a long flag keeps its value when the pair fits a line; otherwise they are two tokens |
| Disconnected-checkout menu | Fable appearance | menu widened so the long label has right padding; label kept |
| `rail-graph` membership | Fable dev, sol dev | `SvelteMap`, updated by `railGraph.sync` at the one choke point (`setDesktops`, `desktop.svelte.ts:595`) and the two resets (1344, 1701). Derivation-count tests are mounted-only |
| Dock retire | Fable dev | nothing may flush between `addProcess` and the retire; the dock test asserts exactly one `process:attach` |
| `backgrounded` tests | Fable dev | the four named files were read at their hits; none asserts the execution badge after completion. Five other files mention the word and were not read |
| B10 | sol dev | "one bounded collection, not an atomic snapshot"; name-status is the list, numstat joined by path |
| Past 2,000 paths | sol UX | "Filter by path" (`pathPrefix`). Drawn |
| Review with no worker | sol UX | "Back to task" takes focus. Spec only |
| Obsolete backslash assertion (7.7) | sol dev, sol UX, sol appearance | rewritten to match the wrapping rules |
| Phase gates | sol dev | 1d keeps the existing multi-desktop specs unchanged; the reconnect act stays pending past the first acknowledgement, which only says an attempt started (`SmReconnectHandler.cs:87–92`) |

## 3. Rejected or limited

- **"Already line-buffered" for `/claude`.** Rejected as a premise (1.2). The decision stands; the cost is higher than the brief assumed.
- **Relabelling the disconnected-checkout menu.** The brief offered padding or a new label. Padding alone fixes it, and the current label matches its sibling ("Connect prod-db and start a task…").
- **Timestamps as a tie-break after ordinals.** Not kept even as a fallback; two orderings are how the v7 rule became ambiguous.
- **A separate turn id.** `(inc, turn)` is the identity; a third name would be a second source of truth.
- **Live motion for the copy check and real-app composition** (sol appearance, sol UX). Still out of reach of a static mockup with no build. They remain acceptance work in the spec.
- **Drawing "Back to task".** Specified, not drawn.

## 4. One thing the render changed

The hanging backslash did not fit the first time. With v7's narrow well the room was 5.3px against a 6.6px character, so the rule fell back to the `›\` line it was meant to remove. Below 200px the well now gives 2px of left padding and a quarter character of indent to the line. The backslash then fits **with no clearance**: at 180px it sits against the well's inner edge. That is stated in 3.6. 208px and up do not need the hang.

## 5. Backend work

- **B8** (changed): `inc`, `turn` on rows; decision table without timestamps; `ui:pref:rekey` re-stamps.
- **B10** (changed): `pathPrefix` filter; wording.
- **B11** (rewritten, now medium): `AgentTurnState`; ACP and Copilot transitions; the `/claude` line assembler; `process.turn`; state on created, idle, attached, list and `sm.listProcesses`; `ProcessHandler` forwards `turnStart` and returns the ordinal.

## 6. Not verified

- The result line's other fields (`subtype`, `is_error`) and whether the CLI emits exactly one result per user message when messages queue. Only `type: "result"` was confirmed, from the page's own parser (`ClaudeChat.svelte:641–651`, `claude-messages.ts`).
- Whether moving `Begin` ahead of `acp.created` / `copilot.created` is safe in either service.
- ACP's stop reason as a source for `outcome`.
- Whether `AiChatMessageHandler`'s forwarder passes notification payloads whole, and the local `CopilotService` fallback path.
- `LocalAcpChannel`'s idle forwarding beyond its attach statement (183–190).
- The assembler's parse cost on a busy stream.
- Five of the nine test files that mention `backgrounded`.
- Everything a static page cannot show: keyboard order in a real DOM, the live region, the 1s timing, screen-reader output, approval races.
- No code was run. Every source claim is from reading the files at the cited lines on `feat/remote-browser-open`, which another agent is editing.

## 7. Renders

All six views were rendered in both themes after the last mockup change and every PNG was viewed in full, in slices: lenses (2 each), app (2 each; height raised to 2200 for the longer result stage), widths (7 each), states (4 each), legend (2 each), motion (1 each).

Page metrics from the last run: `brokenflags 0`, `bs-next-line 0`, `hang 1`, `hidden-wells 0`, `copy-ok true` in every view; legend contrast `pairs 40 bad 0` in both themes (the page reports `min 1.05` dark and `1.02` light as the smallest margin over a pair's own target).

Seen and left:

- At 180px the hung backslash touches the well's inner edge (4).
- At 180px the long request still splits `gh pr create` / `--fill` / `--base main \`; the pair `--base main` holds, the line does not fit `--fill` beside `create`.
- The Abandoned block's header sentence wraps to two lines in the schematic terminal. That is the app's existing badge text, not a rail element.
