
> plan · gpt-6.1-sol-fast

I’ll read the v8 spec and review history, then check its store, backend, and selector contracts against the current code. I’ll keep the review focused on implementation risk and make no file changes.
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read test-results/sidebar-design/SPEC.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
✱ Glob ".claude/rules/*.md" 0 matches
→ Read .claude/rules
→ Read test-results/sidebar-design/CHANGES-v8.md
→ Read test-results/sidebar-design/SPEC.md [offset=406, limit=300]
→ Read test-results/sidebar-design/CHANGES-v7.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read test-results/sidebar-design/reviews/r7-sol-developer.md
→ Read test-results/sidebar-design/reviews/r7-fable-developer.md
→ Read test-results/sidebar-design/SPEC.md [offset=706, limit=310]
→ Read .claude/rules/single-source-of-truth.md
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/flush-sync.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/test-multi-desktop.md
→ Read test-results/sidebar-design/SPEC.md [offset=1016, limit=310]
→ Read test-results/sidebar-design/SPEC.md [offset=1326, limit=310]
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/mockup.html [limit=320]
✱ Grep "^SCORE:" in test-results/sidebar-design/reviews · 42 matches
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md [offset=75]
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md [offset=44]
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md [offset=44]
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md [offset=87]
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md [offset=52]
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md [offset=58]
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md [offset=104]
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md [offset=61]
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md [offset=60]
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md [offset=245]
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md [offset=74]
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md [offset=64]
→ Read src/BeagleTerm.SessionServer/CopilotRpcHandler.cs [offset=280, limit=65]
→ Read src/BeagleTerm.Core/Acp/AcpService.cs [offset=350, limit=160]
→ Read test-results/sidebar-design/reviews/r7-fable-ux.md
→ Read test-results/sidebar-design/reviews/r7-sol-ux.md [offset=89]
→ Read test-results/sidebar-design/reviews/r6-sol-appearance.md [offset=75]
→ Read test-results/sidebar-design/reviews/r7-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r6-sol-ux.md [offset=85]
→ Read test-results/sidebar-design/reviews/r6-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r7-sol-appearance.md [offset=81]
→ Read test-results/sidebar-design/reviews/r6-fable-developer.md
→ Read test-results/sidebar-design/reviews/r6-sol-developer.md [offset=278]
→ Read test-results/sidebar-design/reviews/r6-fable-ux.md
→ Read src/BeagleTerm.SessionServer/ManagedProcess.cs [offset=680, limit=165]
→ Read src/BeagleTerm.SessionServer/ProcessRpcHandler.cs [offset=690, limit=90]
→ Read test-results/sidebar-design/mockup.html [offset=596, limit=260]
→ Read test-results/sidebar-design/mockup.html [offset=321, limit=275]
→ Read src/BeagleTerm.Frontend/src/lib/stores/rpc.ts [limit=260]
V8 addresses the previous review’s three main gaps: daemon-owned turn state, the full input relay path, and ordinal-based ordering. I’m checking the restore boundary and completion delivery order next; those still need to agree with the rule that replay never creates a new Inbox return.
→ Read src/BeagleTerm/App/Handlers/ProcessHandler.cs [offset=245, limit=50]
→ Read src/BeagleTerm.SessionServer/ProcessRpcHandler.cs [offset=1000, limit=100]
→ Read src/BeagleTerm/App/Handlers/AiChatMessageHandler.cs [offset=25, limit=65]
→ Read src/BeagleTerm/App/Handlers/AiChatMessageHandler.cs [offset=630, limit=100]
→ Read src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=390]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1030, limit=285]
✗ Read src/BeagleTerm/Acp/LocalAcpChannel.cs failed
Error: File not found: C:\Users\dev\work\beagle-term\src\BeagleTerm\Acp\LocalAcpChannel.cs
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=155, limit=65]
→ Read src/BeagleTerm.SessionServer/CopilotRpcHandler.cs [offset=535, limit=65]
→ Read src/BeagleTerm.SessionServer/CopilotRpcHandler.cs [offset=835, limit=110]
→ Read src/BeagleTerm.SessionServer/Capabilities/GitRpcHandler.cs [offset=250, limit=120]
→ Read tests/playwright/fixtures/index.ts [offset=135, limit=95]
→ Read src/BeagleTerm/App/Handlers/UiPreferencesHandler.cs
→ Read src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte [offset=455, limit=205]
✱ Glob "**/*AcpChannel*" in src · 3 matches
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read src/BeagleTerm.SessionServer/PtyOutputPump.cs [offset=510, limit=145]
→ Read src/BeagleTerm.Core/Acp/LocalAcpChannel.cs [limit=240]
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [offset=70, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte [offset=1025, limit=85]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=580, limit=35]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=565, limit=35]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=2050, limit=45]
✱ Grep "turnAbandoned|beginTurn|settleStop" in src/BeagleTerm.Frontend/src/lib · 11 matches
SCORE: 8/10

## 1. Verdict

V8 genuinely addresses round 7’s three main findings: agent turn state belongs to the daemon, turn-start acknowledgements have an inventoried frontend→GUI→daemon path, and ordinals replace wall-clock ordering. The component boundaries, rune-store design, selector-preservation strategy, and early phases are now credible for this codebase. I would implement the navigation phases from this specification, but the new agent-state contract still has restore, delivery-order, and failure-classification gaps that prevent a proud-to-ship 9.

## 2. MUST-FIX to reach 9/10

1. **Separate agent-state hydration from live transition reporting. — §3.7, §9.3, B11**

   Section 3.7 sends **every** starting reply, completion, attach, and list result through `agentTurns.report()`, whose contract fires `onEnded` when `completedOrdinal` first reaches an ordinal. Later, the same section says hydration never emits and only reconciliation can turn restored state into a return.

   Those contracts conflict. On a fresh page, attaching to `{ turnOrdinal: 4, completedOrdinal: 4 }` is the first observation of all four completions. An emitting `report()` can file historical returns—even with no stored tracking row—or rewrite an already-settled return before marks hydration finishes. Avoiding transcript-derived events does not solve snapshot-derived events.

   **Change:** define separate snapshot/hydration and live-update operations, or an explicit reporting mode. Attach/list snapshots must establish the baseline without emitting historical beginnings or endings; reconciliation must remain behind both restoration barriers. Specify how live notifications racing that baseline are retained and applied exactly once.

   **Acceptance:**
   - Attach to an idle conversation with several previous turns and **no mark** → no return.
   - Attach with an already-settled current return → it stays settled.
   - Attach with an acknowledged working mark whose turn ended while away → one reconciled return.
   - Completion races attach and marks loading → one ending, without importing earlier turns.

2. **Order completion observation after the corresponding result has reached the rendered surface. — §§3.1, 3.7; B9/B11**

   The proposed `/claude` assembler runs immediately after `_pump.Append` and sends `process.turn` when it recognizes a result. In current source, actual output delivery occurs later: `ManagedProcess.cs:774–779` appends, records the transcript chunk, then awaits `_pump.DeliverAsync()`.

   Consequently, the new completion notification can reach `agentTurns.onEnded` **before the result bytes reach `ClaudeChat`**. Awaiting Svelte `tick()` cannot wait for a future network message. The observation probe could measure the previous message end and a still-“Thinking” status, incorrectly suppressing or creating a return.

   The attach wording also needs correction: §3.7 describes the `process.attach` reply as a closing statement after replay, but `ProcessRpcHandler.cs:1056–1098` deliberately sends that reply **before** replay. B9’s marker is what closes the presentation replay.

   **Change:** distinguish authoritative completion from readiness to measure its presentation. Give a completion an output watermark or another explicit ordering guarantee, and measure only after the surface has consumed the corresponding output and completed layout. Preserve immediate daemon-state updates while detached; do not make authoritative completion depend on a client draining output. For restore, explicitly retain the attach state and apply the spinner correction after the matching B9 marker.

   **Acceptance:** an immediate result, a split result line, delayed output delivery, and completion during attach replay must each measure the correct turn’s final presentation. The watched case must create no return, and the unwatched case exactly one.

3. **Preserve known Copilot turn failures through idle. — §3.7 outcome table, B11, §9.3**

   V8 identifies Copilot failure only at the two `SendAsync` exception sites and specifies `done` at `SessionIdleEvent`. Source exposes another authoritative failure path: `CopilotRpcHandler.cs:931–942` handles `SessionErrorEvent`, explicitly described as a **turn-level error**, and forwards `copilot.error`.

   A send can succeed, the agent can subsequently fail, and idle can then arrive. Under the specified table, that failed turn becomes a successful-looking “finished” return. That also undermines the failure-wakes-snooze rule.

   **Change:** retain a known failure against the current ordinal when `SessionErrorEvent` arrives, and have idle complete that ordinal without overwriting its failure with `done`. Clear the pending outcome only when a new turn begins. Keep outcome metadata associated with its completed ordinal so an older snapshot cannot overwrite a newer outcome.

   **Acceptance:** successful send → turn-level error → idle → one **failed** return; then a successful next turn → finished, with no inherited failure. Include duplicate idle and stale-state delivery.

## 3. Should-fix

1. **Make rekey idempotence explicit when the destination already exists. — §3.7, B8**

   “Destination wins” conflicts with the subsequent unconditional restamping to `(toInc, 0)`. A repeated rekey after the destination has already started turn 1 must not reset that row to turn 0 or modify its return.

   Distinguish the initial move from a repeated operation. Test retry-after-ack-loss and a destination that already contains newer work, including mirrored task rows.

2. **Specify the exact request failure channels for all three providers. — §3.7 wire table**

   `request()` defaults to `${method}:result` and `${method}:error` (`stores/rpc.ts:255–256`). Current `HandleCopilotInputAsync` reports failures on **`copilot:error`**, not `copilot:input:error` (`AiChatMessageHandler.cs:644–667`).

   ACP explicitly gains `ReplyError` in the proposal; Copilot needs the same explicit treatment or matching `errorTypes`. Otherwise the chat can display a refusal while its new correlated request waits for a silence timeout.

3. **Constrain the unverified queued-message assumption. — §3.7, open question 2**

   “Each result ends the oldest open turn” depends on one result per accepted user message. The spec acknowledges that this has not been verified, while relying on the composer being disabled.

   Define daemon admission for a second `turnStart`, particularly after a locally abandoned stop. Until the CLI’s queue behavior is established, refusing another turn-starting input is a more dependable contract than assigning potentially incorrect ordinals. Permission and control replies must remain usable.

4. **Define cleanup and unavailable-state handling for the new agent store. — §§3.7, 8**

   Name when `agent-turns` entries are removed, how resume/rekey transfers ownership, and how an explicit “turn state unavailable” invalidates previously cached certainty. A missing state field must not accidentally leave an old cached “running” answer authoritative.

5. **Keep the mounted performance and compatibility gates decisive. — §§2.5, 9, 12**

   `SvelteMap` membership, explicit `railGraph.sync`, status/telemetry separation, and controller-owned derivations are sound design corrections. Their budgets remain unmeasured targets. Preserve the collapsed/alternate-lens tests, teardown assertions, unchanged multi-desktop coverage, and the shared `sessionsList()` helper audit.

## 4. What is already strong

- **Earlier lifecycle findings are substantively resolved in the proposed contracts.** Current source confirms the `sm:complete` route, the old dock’s retire-before-create order, and restore’s removal of proven-exited tiles. V8 addresses each mechanism and gives ended tasks an honest destination.
- **The rune architecture fits the repository.** Dedicated stores, pure builders, replace-only shallow-map cells, disposed roots, execution-owned render state, and bare `flushSync()` respect the named rules.
- **T0 fixes a real existing defect.** Tasks currently persist neither owner nor host and can restore through the first available session. The proposed durable binding and reversed-connect-order test target that defect directly.
- **Backend gaps are now acknowledged accurately.** B8 is more than preference storage, B10 needs an independent inventory and typed failures, and B11 introduces a real daemon parser.
- **E2E compatibility is treated as behavior.** The permanent `isDesktopExecuting` owner, visible idle indicator, active-desktop unread rule, deliberate host-spec migration, and explicit lens navigation are appropriate.
- **The visual reference is implementable.** The supplied HTML and renders provide useful component anatomy and width states while clearly distinguishing static evidence from production interaction proof.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds internal and clock-injected; validate passive reading and tailing before exposing settings.
2. **B11 `/claude` details:** Verify result outcome fields against real CLI records, and enforce single-open-turn admission until queued-message/result correspondence is proven.
3. **Reconnect sequencing:** Accept caller-manager-first and serialized stragglers provisionally; require both sessions to execute commands and shared pending state to survive the initial acknowledgement.

*Read-only review of the v8 spec, HTML and supplied renders, v2–v8 change records, round-1–7 review bodies, research, named rules, current sidebar, and supporting source. No files were modified or tests run.*

