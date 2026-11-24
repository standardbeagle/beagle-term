SCORE: 9/10

Perspective: senior frontend developer on this codebase, round 4. Read: SPEC.md v4 (sections 2.5, 3.1, 3.5–3.8, 4.2, 11–13 in full; the rest by heading), CHANGES-v4.md, my r3 review and the must-fix list of `r3-sol-developer.md`. I did not re-read the four UX and appearance r3 reviews or open the renders; nothing below judges appearance. Source claims were checked by reading files; nothing was built or run.

## 1. Verdict

v4 resolves all three of my round-3 must-fixes, and the seven from sol-developer as far as I checked them, and this time the source claims hold: every one I checked is true except the uncorrelated `ui:pref:set` reply, which v4 itself flags as B8. The execution-ending refactor is now costed against the real 14 sites and lands first with no UI change, which removes the risk I scored it down for. What remains is four small amendments, all in phase 1d or 2b, none of which changes the design. I would build from this.

### Round-3 must-fix audit

| Must-fix | Actual |
|---|---|
| Mine 1 — one writer for an ending | **Resolved.** The 14 sites in §2.5 match the source line for line. `endExecution` / `endedExecution` beside `appendExecution`, a hygiene test, eviction calling `forget`, and both omitted files now in the touched-files table. Nothing in `lib` clears an `endTime` once set, so the test's rule is sound |
| Mine 2 — owner for "watched" | **Resolved.** `liveShelfVisibility` can feed it: `use:observeVisibility` is on every `.exec-slot` (`Terminal.svelte:1486`), not only running ones, so the item CHANGES-v4 lists as unverified is in fact fine. `visible[id] === true` is a one-line addition; today only `isHidden` is exposed. `isLookingAt` is private at `attention.svelte.ts:106`, as stated. Unknown → not watched is the right default |
| Mine 3 — 1c oversized | **Resolved.** 1c-i has no dependency on 1a/1b and no UI |
| sol 1 — identity, hydration, generations | **Resolved** in design; two details below (amendments 1 and 4) |
| sol 2 — persistence vs the preference protocol | **Resolved**, with B8 correctly sized against the code (see below) |
| sol 3 — observation contract | Resolved, as mine 2 |
| sol 4 — index retention, telemetry | Resolved: live turns only; split status and telemetry cells |
| sol 5 — snooze at the escalation boundary | Resolved: `request()` and `relight()` both end in `light()` (`attention.svelte.ts:115`, `142–145`) |
| sol 6 — review the task's changes | **Resolved.** `git:diffSinceBase` exists end to end: `tasks.svelte.ts:241–249`, `GitMessageHandler.cs:65`, `GitRpcHandler.cs:266–269`, `GitDiffSinceBaseRequest(Cwd, Base, Path?)`. `TaskPanel.svelte:35` already calls `taskStore.diff` |
| sol 7 — phase dependencies, B6 split | Resolved: dependency table, B6a/B6b |

Other claims checked and correct:
- **B8.** `HandleSet` reads no ids and answers `ui:pref:saved { key }` by plain `Send`. `SessionStore` has get, get-all and upsert only, with no delete. `ui:pref:list` is an uncorrelated dump of every row and nothing in the frontend calls it.
- **Dialogs.** `App.svelte:890–907` mounts both dialogs as described. Escape on the replace dialog is `dismissAll`. `focus-trap.ts` does not restore focus.
- **Reconnect.** `tryRequest('sm:reconnect')` matches the backend: `ReplyScope.ForMethod` answers `sm:reconnect:result` / `:error`, and the success result is `{ sessionManagerId, state: 'reconnecting' }` (`SmReconnectHandler.cs:88–92`). That closes another of CHANGES-v4's unverified items.

## 2. MUST-FIX to reach 9/10

None. The four amendments below are required before the phase named on each; I am not holding the score for them because each is a paragraph in the spec and none changes the design.

1. **§3.7 / B8 — re-key is not atomic under one-row-per-record (before 2b).**
   - The storage key embeds the thread key (`inbox.t.<threadKey>`, `inbox.r.<threadKey>#<turn>`), so `rekey` is a delete and a set for the mark and for every record, each acknowledged on its own.
   - A reload partway through leaves records under a key no thread owns. They are protected, so they are never evicted and count toward the 200-per-desktop bound.
   - Change, either one: mint a stable mark id when the slot is created, key the rows by it, and keep `threadKey` as a field, so a re-key is one row write; or give B8 one transactional `ui:pref:apply { set, delete }`.
   - Also say what `rekey` does when the destination already has marks. `recordAgentAttachment` has six call sites, including restore paths where the chat binds to an id it already had; the destination must win.

2. **§4.2 — `reconnectHost` picks `sms[0]`, which breaks the banner it is shared with (before 1d).**
   - `OverlayStack`'s banner reconnects its own pane's manager today and is driven by that manager's `sm:state-changed`.
   - With `sms[0]` "in desktop order", the banner on desktop B reconnects desktop A's manager, and B's banner shows nothing happening until the 5-second straggler pass.
   - Change: `reconnectHost(key, preferSessionManagerId?)`; the banner passes its own, the rail row passes the row's desktop's. Assert it in the two-desktops-one-host spec.

3. **§3.7 — `/claude` has no end-of-replay signal (before 2b).**
   - Reconcile runs "at the end of the `process:attach` replay", and CHANGES-v4 says no such marker is known.
   - Decide now: either the attach reply carries the replayed byte count and the component reconciles once it has consumed that many, or `/claude` reconciles from `sm:list-processes` (running or exited) without reading the replay.
   - Without a decision, the "finished while you were away" row for Claude is unimplementable.

4. **§2.5 — restore does not go through `appendExecution` (1c-i).**
   - "Called only from `appendExecution`" is true for live starts. Restored executions are built by `transcript-restore.ts:68` and prepended at `desktop-restore.ts:1600`, bypassing it.
   - The touched-files table does put `turnIndex.hydrate` in `desktop-restore.ts`, so the design is right; §2.5 should say so, and say that restore bypasses the eviction too.
   - Separately, an execution created already ended (lines 517, 764) passes through `appendExecution`; state that `started` is skipped when `endTime` is set. The unit test already expects an empty index.

## 3. Should-fix

- **§3.6 "Decide later" buys under a minute.** The backend refuses an unanswered replace question after 60 seconds, so the card's Replace / Keep older state lives for whatever is left of that. The existing "older server kept · Replace now" path covers everything after. Consider making Decide later simply close the dialog and let the question expire into that notice; it removes `presented`, the second answer surface and most of the mount-condition changes.
- **§3.7 window-focus merge** re-lists every `inbox.` row on each focus. `ui_preferences` already has an `updated_at` column; let the prefix listing take `since`.
- **B8 prefix listing** should be a range (`key >= p AND key < p_end`), not `LIKE`, since keys contain ids with `_`.
- **§3.7 "last writer wins by `updatedAt`"** is only true if a window merges before it writes; the upsert is unconditional. Either say "last arrival wins" or have B8's set take an `ifUpdatedBefore`.
- **§3.7 working marks** are debounced 500ms, but the "finish, then reload at once" case says the mark "was acknowledged when the turn started". Write the working mark immediately; it is one row per turn.
- **§2.5 hygiene test:** also fail on `endTime` shorthand in an object literal (`{ ...e, endTime }`).
- **CHANGES-v4** says "14 sites in 6 files"; the spec and the source say five.

## 4. What is already strong

- 1c-i: a behaviour-neutral refactor with a gate-level test, landing before any UI.
- The observation contract: five named facts, each with a source, and suppression only on positive proof.
- Transition / hydrate / reconcile as three separate operations with deterministic ids. This is the same lesson as "never make a failed reattach delete state", applied in the other direction.
- Generations: a stale Undo or a late grace callback is a no-op by construction.
- Reconnect as one awaited request whose refusal is read and shown.
- Task review built on a call that already exists, with the missing status field and commit count admitted, not invented.
- The "Not verified" list is accurate. Three of its items I could check, and they came out in the spec's favour.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS`** — 2 minutes as a constant; not a setting until someone asks.
2. **One `sm:reconnect`, then stragglers** — yes, with the caller's own manager preferred (amendment 2); let the 1d test fix the straggler rule.
3. **One row per record vs a dedicated table** — rows are sane at this volume (hundreds of small rows, one SQLite upsert each); move to a table only with B5.
4. **"Decide later" on the credential dialog** — no; and consider thinning it on the replace dialog too (first should-fix).
