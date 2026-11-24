SCORE: 7/10

Perspective: senior frontend developer on this codebase, round 2. Read: SPEC.md v2, CHANGES-v2.md, research-t3code.md, mockup.html (grepped for hooks), renders `lenses-dark` and `widths-dark` (the other renders were not opened). Source claims were checked by reading files on `feat/remote-browser-open`; nothing was built or run.

## 1. Verdict

v2 is a real revision, not a relabel: most of my round-1 must-fixes are resolved in substance (one blocked predicate over primary state, no clock in the structural derivation, `connectionStore` instead of the session-manager store, listing retention, a phase split, a selector table with counts that mostly match my grep). It is not yet a 9 because three of the new "verified against source" claims are wrong in ways that produce dead or misbehaving UI: Reconnect by connection key does nothing for WSL and nothing for SSH after a Disconnect; the inline-PTY input re-derives on every output chunk; and Inbox marks have no reload-stable `returnedAt`. Phase 2 has also inherited the oversize problem Phase 1 used to have, and the 1b→1d order ships child rows under `role="tablist"`.

### Round-1 must-fix audit

| R1 # | Claimed | Actual |
|---|---|---|
| 1 Selectors, `host-desktops.spec` | Done | **Mostly.** Counts for `.tab-name` 22/7, `.tab-close` 13/11, `.tab-rename-input` 9/3, `.unread-badge` 2/1, `.state-indicator` 1/1 match. `.connection-badge` is on the host tag in the mockup. Residual errors in must-fix 4 |
| 2 One source for Needs you | Done | **Resolved in design.** `blockedOnUser` getter exists (`ai-chat.svelte.ts:438`); `requestId` exists on Claude and ACP prompts as cited. Type gap and `DockCard` disagreement in must-fix 5 / should-fix |
| 3 No `now` in derivation, budget | Done | **Partly.** Clock is out. The budget ignores the most frequent event, output (must-fix 2) |
| 4 Connection claims, listings vanish | Done | **Resolved.** Retention is specified; the user-disconnect special case is dropped until B3. `refreshConnected` pruning confirmed at `host-desktops.svelte.ts:110` |
| 5 Attempt on the wire, share with banner | Done | **Resolved for display** (`attempt`, `maxAttempts`, `stage`, `stages`, `failureReason` are in `connection.svelte.ts`). The act wiring beside it is wrong (must-fix 1) |
| 6 Projects data | Done | **Resolved as a plan.** `FindGitDirectory` is `Directory.Exists` only (`PsRpcHandler.cs:817–830`), `getSessionInfo` exists and has no `latestInfo` fallback, `setWorker(taskId, executionId)` confirmed at `Terminal.svelte:759` |
| 7 tablist→tree | Done | **Resolved as a DOM contract**, but the phase order opens a hole (must-fix 6) |
| 8 Split Phase 1 | Done | **Resolved for Phase 1.** Phase 2 is now the oversized one (must-fix 6) |

## 2. MUST-FIX to reach 9/10

1. **§4.2 "Wiring, verified against source" — Reconnect by connection key is a dead button in two cases.**
   - `connection:detach` itself checks out: `ConnectionHandler.HandleConnectionDetach` → `TransportResolver.Disconnect(key)` → each manager cancels connect and reconnect loop, evicts and disposes the connection, raises `Disconnected`. It disposes the GUI's connection only; nothing in that path calls `sm.disconnect` or stops a daemon. I did not trace what each frontend session manager on that key is told afterwards — state that in the spec.
   - But `WorkspaceConnectionManager.Disconnect` also does `_lastConfigs.TryRemove(connectionKey)` with the comment "so reconnect cannot be triggered for this key", and `TriggerReconnect` returns false when the config is gone. So after the rail's **Disconnect devbox…**, the row's **Reconnect** → `connectionStore.reconnect(key)` → `connection:reconnect` restarts nothing on SSH.
   - For WSL the base `TriggerReconnect` always returns false ("leaving the caller to acquire the bridge afresh"). The handler replies `triggered: false`; `connectionStore.reconnect` is a fire-and-forget `send` and nothing in the frontend reads `triggered` (grep: zero uses).
   - The reconnect that works today is `sessionManagerStore.reconnect(smId)` → `sm:reconnect` (`OverlayStack.svelte:319`, `StatusBar.svelte:129`).
   - Change: define the rail's Reconnect as a `request()` that reads `triggered` and, when false, sends `sm:reconnect` for the session managers on that key (or add a backend by-key reconnect that acquires a bridge — then B4 is not "none"). Put this in `connection-summary.ts`'s act so the banner and the rail share it. Add to the `rail-connections` spec: disconnect then reconnect, on WSL and on SSH.

2. **§2.3 / §2.5 — the inline-PTY input breaks the budget, and "nothing is added to `desktop.svelte.ts`" is not achievable as written.**
   - `findDaemonProcessOwner` is a closure inside `desktop.svelte.ts` (line 507) over the private `processStates`, `membership` and `runtime.liveSession`. `liveTerminalsOf(desktopId)` has to be added there or those have to be exported.
   - `appendOutputToExecution` replaces the whole `TabState` (`{ ...current, executions: newExecs }`, line 481) on every output chunk. A `$derived` that scans `state.executions` for headers re-runs at output rate for every desktop with a chatty process. "Reads execution headers only" is about what it reads, not when it re-runs.
   - The stated budget covers a `processActivity` update, a clock tick and a lens switch. It does not cover an output chunk, which is the hot path.
   - Change: maintain a small live-terminal index written at the three transitions (inline PTY created, session bound in `recordInlinePtySession`, execution ended), not derived from `executions`. Add "an output chunk on any process re-derives nothing and re-renders no rail row" to the render-count test. The same applies to §3.1's `term:<executionId>` items for command turns ≥ 5s, which as written scans every execution of every desktop.

3. **§2.4 / §3.3 / §3.6 — `returnedAt` and thread keys are not reload-stable, so marks will misbehave after a reload.**
   - `returnedAt` is "derived once in `rail-marks`" — a module that is not in §8's file list. For a chat it comes from an `isProcessing` true→false transition, which does not exist after a reload. Combined with "settle is cleared by a newer `returnedAt`", either every settled chat returns unsettled on each reload, or every idle chat reappears unseen. The persisted mark shape (`seenAt`, `settledAt`, `snoozedUntil`, `snoozeRequestId`) has no `returnedAt`.
   - Thread key `agent:<journal session id>`: a chat has no session id until `*.created`, and per AGENTS.md a resumed chat is a **new journal entry** over the original conversation. Marks keyed by journal id are orphaned by Resume, and the resumed chat arrives as a new unseen thread.
   - Change: persist `returnedAt` in the mark (or name the durable source per kind: `execution.endTime`, last transcript entry time for chats, interruption time), specify the key for a resumed chat (the slot's persisted attachment id, or carry the mark across on resume), and add a reload test: settle three items, reload, all three stay settled and seen.

4. **§9.1 — four entries in the parity table are wrong; one breaks a spec.**
   - `.state-indicator` "kept on the tile badge element" contradicts §7.1 "quiet is blank" and §7.4's badge list (no badge when idle). `sidebar-interactions.spec.ts:240–251` requires `.sidebar .tab.active .state-indicator` to be **visible on an idle desktop** with class `state-idle`, then `state-executing` while a command runs, then `state-idle` again. Either the element always renders with those classes (visually empty when idle still has to pass `toBeVisible`), or the test is listed as migrated.
   - `.card-header` 1/1 is `stalled-requests.spec.ts:192` on a background-job card in the right rail, not a sidebar contract. Remove it from the table so nobody preserves it for the wrong reason.
   - `desktopSidebar()` is 11 uses in 5 files, not 18/6; `.resize-handle` is 2/2, not 1/1. Small, but the table's value is that the counts can be trusted.
   - Missing rows: double-click on `.tab` starts rename (`desktops.spec.ts:61,80`, `desktop-persistence.spec.ts:71`, `sidebar-interactions.spec.ts:205`), and a plain click on `.tab` activates (many). §5.1 defines `Enter` and `Space` but not what a pointer click on a desktop row does versus a click on the chevron. Specify it: click activates and never toggles; the chevron toggles.

5. **§3.4 / §2.4 — `AiChatSession.prompt` is a second copy of provider state, and the act cannot simply be "registered on the session".**
   - ACP's prompt lives in `acpChatStateOf(session)` (`kept.pendingPermission`, with `failure` and `answeredPermission` handling in `AcpChat.svelte` ~135–195). Claude's lives on `session.pendingPermission` / `pendingQuestion`. A written `session.prompt` beside them is the drift `single-source-of-truth` forbids. Make `prompt` a getter each provider supplies from its own state.
   - The answer logic (send, failure line, re-enable) is in the components. "Registered on the chat session, not on a component, so it survives the overlay being closed" only holds if that logic is extracted into per-provider functions that take the session. Chat components do stay mounted while hidden (`OverlayStack` keeps every slot mounted), so the simpler option — the component registers and unregisters its act with the request id — is viable; pick one and say which.
   - Copilot: permission requests already carry `requestId` (`CopilotPermissionRequestPayload`); only `CopilotInputRequestPayload` (`sessionId`, `question`) lacks one. The spec says "Copilot's input request gets a generated id" without saying the permission path already has one.
   - `isBlocked(n: RailNode)` cannot cover credential and replace-server requests, which are not `RailNode`s. Give the predicate's real signature (over an `InboxItem` union, or two functions), since "the ONLY definition" is the point.

6. **§12 — two phasing holes.**
   - **1b before 1d ships an invalid tree.** 1b introduces `NodeRow` children under desktop rows; roles change in 1d. Between them, child rows sit inside `role="tablist"` (today's container, required because each card is `role="tab"`). That is an axe `aria-required-children` failure and a regression against the comment in the current sidebar. Either move the role change into 1b, or 1b renders the new desktop row only and children arrive with 1d. "Phases 1a–1d each ship alone" is false as ordered.
   - **1a is not a pure refactor.** Today's sidebar renders no children, so extracting `rail-nodes.ts` "(processes + inline PTYs + chats + tasks + casualties)" in 1a is new, unreached code behind "every existing spec green". Limit 1a to what the current UI uses (`desktop-menu.ts`, `NotOpenSection`, the desktop-level aggregate); the node model lands with its first consumer.
   - **Phase 2 is the new oversized phase**: predicate shared with go-to, three reporter changes, `inbox-items`, persisted marks, settle/undo, snooze timers, pulse, approval card with inline acts, task rows and reveal. Split: 2a read-only Inbox (predicate, reporter fields, sections, Open); 2b marks, settle, undo, snooze; 2c inline approval (the only part that can send a wrong answer to an agent, so it gets its own review and the stale-click E2E).

## 3. Should-fix

- **§2.4 `gotoStateOf` change:** AGENTS.md states the dock card shows `needs-input` for held-elsewhere **and unverified**. Moving `unverified` out of blocked changes `Ctrl+Alt+J`, the go-to overlay and — unless `DockCard` is changed too — leaves the right rail saying "needs input" where the left says "lost". List `DockCard` among the callers.
- **§3.8 / §5.1 `Ctrl+Alt+J`:** `goto-entries` is built from desktop processes only. Widening to agents and non-navigable items is a rewrite of `nextNeedingInput`'s cycling (it keys on `processId`), not a call-site swap.
- **§5.1 key routing:** `globalKeyDown` is a window **capture** listener that yields only to a focused terminal. With focus in the rail, global `Ctrl+Up/Down/Left/Right` (desktop prev/next) still fire, so `Ctrl+Left/Right` word-movement in the filter field switches desktops (the rename input has this today). `Ctrl+W` with a rail row focused closes the active desktop, not the focused row. Say whether the rail context pre-empts global keys, and add it to the key-routing tests. `Ctrl+Shift+B`, `Ctrl+Z`, `Ctrl+F`, `Ctrl+PageUp/PageDown` are unbound in `keybindings.svelte.ts` — that part of the clash check is right. `Ctrl+F` in WebView2 may open find-in-page; verify in the Photino host, not the browser.
- **§5.1 `rail` context:** `KeyContext` is a closed union and `KEYMAP` an object typed with exactly three keys; adding `rail` also touches the help overlay and shortcut settings. Cheap, but say so.
- **§4.2 two state sources:** a node's `disconnected` status and the host tag both need one owner. `sessionManagerStore` state is per manager, `connectionStore` per key; they can disagree during `settleReconnecting`. Name which one `rail-nodes` reads.
- **§6.1 B1 delivery:** the capability recipe is request/response; "delivered with every cwd change" is a push riding `sm.complete`. Name the message, and note the local Windows daemon needs the same handler tests as the Linux tier (path case, drive roots).
- **§3.6:** one JSON blob of up to 500 marks rewritten through `ui:pref:set` on every seen/settle is fine at this scale, but debounce it; "seen when the desktop and pane are visible" can fire in bursts.
- **§3.3 snooze** calls `attentionStore.clear` — the reporter's effect in `AiChat` will re-`request` on its next run. Suppression has to live in the store (`mute` keyed by request id), as round 1 said.
- **§4.3 Undo for Close:** `reattachDesktop` restores contents; say whether the tab returns to its old position.
- **CHANGES-v2 "Not verified"** is honest about Projects at 264 only; the 180px render shows the pulse and attention rows wrapping as specified.

## 4. What is already strong

- `connection:detach {connectionKey}` exists, is the right act, and is correctly distinguished from `sm:disconnect`.
- Reading `connectionStore` for attempt/stage and sharing `connection-summary.ts` with the banner.
- One blocked predicate over primary state, `attentionStore` reduced to escalation, `blockedSince` at the reporter.
- Discriminated `RailNode` with inline PTYs, tasks and casualties; `rail-sources.ts` registration for the context-provided overlay manager matches the existing `setGitCall` / `setWorkerStopper` pattern.
- Task worker resolution by execution id is correct against source; "worker ended" is not overclaimed as "ready for review".
- Approval bound to a request id and checked at click time; Enter never approves.
- Width decision (keep stored width, clamp instead of discard) and the explicit migration of the `toBe(200)` assertion.
- New destructive actions isolated in their own phase.

## 5. Answers to the open questions

1. **Daemon-owned marks (B5)** — per-window is enough for v2; fix reload stability (must-fix 3) first, since a daemon table would inherit the same key problem.
2. **Default snooze** — 30 minutes; "until it asks again" depends on request-id tracking that is the newest and least proven code in the design.
3. **`MIN_TURN_MS` 5s** — use "ended while not looking" as the gate and keep 5s only as a floor; a pure duration threshold makes the Inbox scan every execution (must-fix 2) and fills Came back with commands the user watched finish.
4. **Manual "group with…" for forks** — no; it is persisted user state that can go stale, and adjacency by name is sufficient.
