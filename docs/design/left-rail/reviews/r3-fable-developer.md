SCORE: 8/10

Perspective: senior frontend developer on this codebase, round 3. Read: SPEC.md v3 (all 798 lines), CHANGES-v3.md, the head of the other r2 reviews. Source claims were checked by reading files on `feat/remote-browser-open`; nothing was built or run. I did not open the v3 renders this round — nothing below is a judgement on appearance.

## 1. Verdict

v3 resolves five of my six round-2 must-fixes in substance, and it is candid about what it did not trace. The reconnect act, the prompt getter, act registration by request id, the parity table and the phase order all now match the source. The one that is not resolved is the turn index: the idea is right, but the claim that it is "written at three transitions" for about 6 lines is wrong by a wide margin — an execution's end is written at 14 places in five files, most of them in a file the spec never lists. Until that has a single writer, rail rows will stick on "working" and return records will be missed, which is the same bug class this codebase has already paid for. Two smaller gaps (who can answer "was the pane visible", and the size of phase 1c) keep it at 8.

### Round-2 must-fix audit

| R2 # | Claimed | Actual |
|---|---|---|
| 1 Reconnect by key | Done | **Resolved.** `connection:reconnect` replies through `_sender.Reply` with `triggered` (`ConnectionHandler.cs:160–168`), so `request()` can read it. `sm:reconnect` (`SmReconnectHandler.cs:48–118`) resolves the config from the session registry, calls `TriggerReconnect` itself and falls back to `GetOrCreateBridgeAsync`, so the fallback works for WSL and after an SSH Disconnect as long as the session manager is still registered — which the spec correctly lists as untraced and puts in 1d's acceptance. Simplification in should-fix |
| 2 Inline-PTY input per output chunk | Done | **Not resolved as costed** — must-fix 1. `processActivity.apply` replacing the whole record is confirmed (`process-activity.svelte.ts:80–91`), so the per-id cells are needed as stated |
| 3 `returnedAt`, thread keys, resume | Done | **Resolved**, one wrong detail: the overlay stack cannot call `rekey(old, new)` (should-fix) |
| 4 Parity table | Done | **Resolved.** `.state-indicator` always rendered with `state-idle`/`state-executing` satisfies `sidebar-interactions.spec.ts:239–251`; a sized transparent element passes `toBeVisible()`. `.card-header` removed; counts corrected; click / double-click / chevron rows added and match `DesktopCard.svelte:166–167` |
| 5 Prompt copy, act registration | Done | **Resolved.** Getter over provider state; component registers by request id; `OverlayStack` does keep slots mounted. ACP's title-only prompt is confirmed (`AcpChat.svelte:689`: `req.toolCall?.title`), so `complete: false` → Open only is the right call. `CredentialPrompt { requestId, prompt }` held singly is confirmed, so B7 is real |
| 6 Phasing | Done | **Resolved for the holes I named**; 1c is now too large — must-fix 3 |

Other v3 claims checked and correct: `AiChat.svelte:220` mints a random attention source per mount; `DockCard.svelte:138–139` reports held-elsewhere and unverified as `needs-input`; `interruptions.svelte.ts:28–31` says an unverified session is very likely still running; `DesktopCard`'s close is a `<span aria-hidden>` with `onmousedown` and no `tabindex`; `AppHost.cs:29` only sets `SetDevToolsEnabled(true)`; `globalKeyDown` yields only to a focused terminal (`App.svelte:495–518`).

## 2. MUST-FIX to reach 9/10

1. **§2.5 / §8 — the turn index does not have three writers; give "ended" one writer before building on it.**
   - Creation has a single choke point already: `appendExecution` in `desktop-shared.ts:49`, called from six sites in `execution-actions.svelte.ts`. `bound` has one site (`recordInlinePtySession`, `desktop.svelte.ts:843`). Those two claims hold.
   - **Ending does not.** `endTime` is assigned or constructed at 14 places: `execution-actions.svelte.ts` (9: lines 494, 517, 569, 764, 806, 1118, 1187, 1230, 1260 — 517 and 764 are object literals for executions created already ended), `execution-stops.svelte.ts` (214, 312), `desktop.svelte.ts` (1049), `desktop-restore.ts` (1592), `utils/transcript-restore.ts` (89). The spec's touched-files table lists `desktop.svelte.ts` and `desktop-restore.ts` only; `execution-actions.svelte.ts` (1349 lines) and `execution-stops.svelte.ts` are not mentioned.
   - `appendExecution` also evicts past `MAX_EXECUTIONS`; an evicted running turn has to leave the index too.
   - "`desktop.svelte.ts` gains about 6 lines" may be true of that one file and is still misleading: the work is in the other four.
   - Consequence of missing one site: a row that says "working" forever and a return record that is never written. §2.5 makes `ended` the single trigger for both.
   - Change: add one function (for example `endExecution(execution, { exit, endTime })` in `desktop-shared.ts`) and route all 14 sites through it as a behaviour-neutral refactor under the existing specs; the turn-index call lives only there and in `appendExecution`. Add a hygiene test that fails on any other assignment to `.endTime` under `lib/stores` and `lib/utils`. Correct the touched-files table and the line estimate. Add a unit test that drives each ending path (complete, stop, PTY exit, lost, restore of an ended turn, eviction) and asserts the index is empty afterwards.

2. **§3.1 — "watched" needs an owner that can see the pane; today nothing named in the spec can.**
   - The rule is evaluated "once, at the end transition", which per must-fix 1 happens inside stores that have no view of the DOM.
   - `attentionStore.isLookingAt` exists but is private to the store (not in its returned object), and it only knows window focus and the active desktop.
   - "The pane holding the work is on screen (not scrolled away, not behind an overlay)" is a third fact with no source named. One exists: the live shelf already observes which running blocks are out of view (`stores/live-shelf.svelte.ts`: `liveShelfVisibility`, `observeVisibility`; `Terminal.svelte:1292–1315`, which also folds in the active desktop and a hidden layer). I did not read that store's API, so whether it can answer for a given execution id at the moment of ending is unchecked.
   - Change: name the source — `liveShelfVisibility` if it can answer by execution id, otherwise a small registration seam like `rail-sources.ts` through which the mounted terminal reports "execution X is in view" — read by `turnIndex.ended`; define the answer when no terminal is mounted for that process (not watched), and export `isLookingAt`. Without this the watched-6-second E2E has nothing to implement against, and the Inbox-emptiable decision rests on it.

3. **§12 — phase 1c is now the oversized phase.** It carries the node model, the turn index (with the refactor above), per-id activity cells, child rows, the role change, `isBlockedNode` with `gotoStateOf` and `DockCard`, a new key context with global pre-emption, the filter, focus recovery and the announcer. That is the primary navigation's semantics, the global key handler and the execution lifecycle changing in one shippable step. Split it:
   - **1c-i** — the `endExecution` refactor, turn index, activity cells. No UI change; the existing specs are the safety net, plus the derivation-count test. `.state-indicator` keeps reading `isDesktopExecuting` (see should-fix).
   - **1c-ii** — child rows + tree roles + `isBlockedNode`/`gotoStateOf`/`DockCard` + the `rail` key context and pre-emption. These must land together, as v3 says.
   - **1c-iii** — filter and announcer. Neither is needed for a valid tree.

## 3. Should-fix

- **§4.2 `reconnectHost` can be simpler, and needs a rule for several managers.** `sm:reconnect` already calls `TriggerReconnect(connectionKey)` first, so when a session manager exists the leading `connection:reconnect` is redundant; it only adds anything for an SSH host with a cached config and no session manager. Consider: managers on the key → `sm:reconnect`; none → `connection:reconnect`; `triggered: false` → "nothing to reconnect". Also say whether the fallback sends `sm:reconnect` for every manager on the key or for one: each call starts its own `GetOrCreateBridgeAsync` and its own `sm:state-changed`. Cover two desktops on one host in the `rail-connections` spec.
- **§3.7 rekey on resume happens at bind, not in the stack.** `restartChat` (`desktop-overlay.svelte.ts:355–370`) knows the replaced id and passes it as `init.restartOf`; the new id only exists when the chat component binds and calls `recordAgentAttachment`. Put `rekey(restartOf, newId)` there (six call sites across the three chat components, or once inside `recordAgentAttachment`). Note that Claude's attachment id is a process id, not a journal id; "persisted attachment id" is the right term, "journal session id" is not true for `/claude`.
- **§9.1 `.state-indicator` source.** `DesktopRow` lands in 1b but "`state-executing` comes from the turn index" lands in 1c. Say 1b keeps `desktopStore.isDesktopExecuting`. Better, keep it permanently: two definitions of "this desktop is executing" will drift.
- **§2.4 `gotoStateOf` "uses `isBlockedNode`".** `gotoStateOf` takes `(process, activity, interruption)`, not a `RailNode`, and `DockCard` has neither. Define the predicate over the primitive facts and have `isBlockedNode` call it, so the three callers do not each need to build a node.
- **§2.5 per-id cells** are described as a two-line change. They also need `since` carried across an `apply` that does not change state, and removal in `forget`/`exited`. Small, but not two lines.
- **§3.7 marks blob** now also stores `workingAt` per agent turn start. With the 500ms debounce this is fine; say it is included in the 500-record cap accounting.
- **§5.1 `Ctrl+W`** falling through to "close the active desktop" when a child row is focused will surprise; consider making it a no-op on non-desktop rows, as `Ctrl+arrows` are.
- **CHANGES-v3 §4** should add the two items above that were asserted and are wrong or unowned: the number of end sites, and the source of pane visibility.

## 4. What is already strong

- `reconnectHost` as one shared act with the reply actually read, and E2E for both transports run alone and last.
- The spec says plainly what it did not trace (post-detach session-manager state, the B1 delivery DTO, the derivation budget) and assigns the first to a phase's acceptance.
- Prompt as a provider getter; acts registered by the mounted component and keyed by request id; "no registered act → Open only".
- Return records written once and persisted with `returnedAt`; prune only when restore is complete, the desktop is attached and the host is connected.
- The corrected parity table can now be trusted; the always-rendered `.state-indicator` is a cheap, correct answer.
- Tree roles arriving with the first child rows; 1a reduced to what the current UI uses; inline approval isolated in 2c with its own review.
- Dropping `Ctrl+F` rather than shipping an unverified accelerator.
- Interruptions override the node they are about instead of adding a second row.

## 5. Answers to the open questions

1. **B6 before or after 2b** — after; 2b's risk is marks and reload, and the scope line is an honest interim. Do B6 before calling the Inbox complete.
2. **`sm:reconnect` fallback or B4 first** — the fallback is acceptable and is in fact the primary path, since `sm:reconnect` already tries the by-key reconnect itself; B4 only when a host with no session manager shows up in practice.
3. **Watched failure as a seen row** — no; keep one rule. It also avoids needing the visibility source (must-fix 2) to be right in both directions.
4. **Daemon-owned marks (B5)** — not yet; revisit when two windows on one instance is a reported workflow.
