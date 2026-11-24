
> plan · gpt-6.1-sol-fast

I’ll read the v9 spec and prior review history, then check the implementation claims against the stores, backend contracts, and E2E selectors. I’ll keep the review focused on frontend implementability and make no file changes.
✱ Glob "test-results/sidebar-design/**/*.md" 0 matches
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/reviews
→ Read .claude/rules
→ Read test-results/sidebar-design/SPEC.md [offset=401, limit=350]
→ Read test-results/sidebar-design/CHANGES-v9.md
→ Read test-results/sidebar-design/reviews/r8-sol-developer.md
→ Read test-results/sidebar-design/SPEC.md [offset=713, limit=300]
→ Read test-results/sidebar-design/SPEC.md [offset=1013, limit=350]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read .claude/rules/single-source-of-truth.md
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/flush-sync.md
→ Read .claude/rules/test-multi-desktop.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read test-results/sidebar-design/SPEC.md [offset=1363, limit=310]
→ Read test-results/sidebar-design/CHANGES-v8.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v7.md
✱ Grep "^SCORE:|^## |^### |^[1-9][0-9]?\. \*\*|^\*\*[1-9]|^\*\*MUST|^### [1-9]" in test-results/sidebar-design/reviews · 100 matches
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md [offset=75]
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md [offset=44]
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md [offset=44]
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md [offset=58]
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md [offset=87]
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md [offset=52]
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md [offset=104]
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md [offset=61]
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md [offset=60]
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md [offset=245]
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md [offset=64]
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md [offset=74]
→ Read test-results/sidebar-design/reviews/r6-fable-developer.md
→ Read test-results/sidebar-design/reviews/r6-fable-ux.md
→ Read test-results/sidebar-design/reviews/r6-sol-developer.md [offset=278]
→ Read test-results/sidebar-design/reviews/r6-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r6-sol-ux.md [offset=85]
→ Read test-results/sidebar-design/reviews/r6-sol-appearance.md [offset=75]
→ Read test-results/sidebar-design/reviews/r7-fable-ux.md
→ Read test-results/sidebar-design/reviews/r7-sol-ux.md [offset=89]
→ Read test-results/sidebar-design/reviews/r7-fable-developer.md
→ Read test-results/sidebar-design/reviews/r7-sol-developer.md [offset=1]
→ Read test-results/sidebar-design/reviews/r7-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r7-sol-appearance.md [offset=81]
→ Read test-results/sidebar-design/reviews/r8-sol-ux.md [offset=98]
→ Read test-results/sidebar-design/reviews/r8-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r8-fable-developer.md
→ Read test-results/sidebar-design/reviews/r8-fable-ux.md
→ Read test-results/sidebar-design/reviews/r8-sol-appearance.md [offset=1]
→ Read src/BeagleTerm.SessionServer/ProcessRpcHandler.cs [offset=700, limit=70]
→ Read src/BeagleTerm.SessionServer/CopilotRpcHandler.cs [offset=840, limit=140]
→ Read src/BeagleTerm.Core/Acp/AcpService.cs [offset=440, limit=85]
→ Read src/BeagleTerm/App/Handlers/ProcessHandler.cs [offset=248, limit=50]
→ Read src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte [offset=450, limit=350]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process.svelte.ts [offset=470, limit=230]
V9 addresses the three round-8 blockers in its contracts: snapshots have a non-emitting hydrate path, `/claude` completion carries an output watermark, and Copilot errors survive idle. I’m checking the new race cases those changes introduce, especially restore reconciliation and refused input after a locally abandoned turn.
→ Read src/BeagleTerm.SessionServer/AgentSurface.cs
→ Read src/BeagleTerm.SessionServer/ManagedProcess.cs [offset=700, limit=125]
→ Read src/BeagleTerm.SessionServer/ProcessRpcHandler.cs [offset=1020, limit=100]
→ Read src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte [offset=800, limit=311]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [offset=1, limit=410]
→ Read src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
→ Read tests/playwright/fixtures/index.ts [offset=130, limit=110]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1030, limit=290]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=580, limit=40]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=270, limit=55]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=2060, limit=45]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=560, limit=45]
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read test-results/sidebar-design/mockup.html [limit=310]
→ Read test-results/sidebar-design/mockup.html [offset=611, limit=320]
→ Read test-results/sidebar-design/mockup.html [offset=311, limit=300]
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=300, limit=180]
→ Read src/BeagleTerm.Frontend/src/lib/stores/ai-chat.svelte.ts [offset=290, limit=100]
→ Read src/BeagleTerm.SessionServer/OutputNotificationFrame.cs [offset=1, limit=135]
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=156, limit=55]
→ Read src/BeagleTerm.SessionServer/Capabilities/GitRpcHandler.cs [offset=250, limit=115]
→ Read src/BeagleTerm/App/Handlers/UiPreferencesHandler.cs
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [offset=45, limit=85]
→ Read src/BeagleTerm.Frontend/src/lib/stores/ai-chat.svelte.ts [offset=455, limit=70]
→ Read src/BeagleTerm.Frontend/src/lib/stores/environment.svelte.ts [offset=55, limit=65]
SCORE: 8/10

## 1. Verdict

V9 genuinely addresses round 8’s three blockers in the proposed contracts: non-emitting hydration, output-watermarked `/claude` measurement, and Copilot failure preservation through idle. The component boundaries, rune-store architecture, selector strategy, and early navigation phases now fit this codebase well. I would implement those phases, but the full Inbox still has gaps around refused input and reconciling snapshots with existing working marks that prevent a proud-to-ship 9.

## 2. MUST-FIX to reach 9/10

1. **Handle refused `/claude` input in the actual chat; the existing frontend does not display that refusal. — §3.7 wire/race tables, §8, B11, §9.3**

   V9 newly refuses a second `turnStart`, but says “the chat shows the refusal as it does today.” Source does not support that claim:

   - `AiChat.svelte:335–353` clears the composer, appends the user message, and sets `isProcessing = true` before sending.
   - `ClaudeChat.svelte:472–477` returns success whenever a process ID exists; it does not await delivery.
   - `ProcessHandler.cs:276–279` forwards a daemon refusal as `process:error`.
   - Claude’s error handlers cover an outstanding **attach** (`ClaudeChat.svelte:973–1018`) or **spawn** (`1024–1039`). Neither handles ordinary input refusal for a live, originally spawned chat.

   This is reachable without deliberately racing the composer: `AiChat` can settle an unconfirmed Stop locally and enable input while the daemon still has an open turn. The next prompt is then refused, but its text has already left the composer and the chat can remain “Thinking.”

   **Change:** define a request-specific input-refusal path through the GUI and chat, including routing/correlation, visible error feedback, preservation of the unsent prompt, and correction from authoritative turn state. A turn-start notification can remain the sole successful-start announcement; the notification design does not remove the need to handle rejection.

   **Acceptance:** unconfirmed Stop → compose another prompt → daemon refuses → no new ordinal or working mark; the prompt remains recoverable and the chat explains the refusal. Also cover exited-process and foreign-holder refusals, with another desktop’s chat unaffected.

2. **Reconcile the current authoritative turn before filing an older working mark. — §3.7 reconcile table and required cases, §9.3**

   The revised agent rule still permits a contradiction:

   - Persisted row: turn **1**, `workingAt` set, no return.
   - While this page is away, turn 1 ends and turn **2** starts.
   - Attach snapshot: `{ turnOrdinal: 2, completedOrdinal: 1 }`.

   The reconcile table currently files a return for turn 1 because `completedOrdinal ≥ n`. Yet §3.3 says newer work supersedes the previous return, and §3.7’s required “turn 1 done → turn 2 running → reload” case promises **no return**.

   Hydration intentionally emits no beginning, so nothing in the specified flow advances that persisted row to turn 2 before this comparison. The frontend can therefore show current Working activity alongside a newly filed obligation for superseded work.

   **Change:** explicitly compare the mark’s turn with **both** authoritative ordinals. Define how discovering a newer current turn supersedes older marks without emitting historical lifecycle events. Preserve the distinction between adopting known running work and importing historical completions. Specify the corresponding behavior for task rows using their worker generation/turn.

   **Acceptance:** start with an acknowledged **working**, rather than settled, turn-1 mark; finish it and start turn 2 while the page is absent; attach during turn 2. No open turn-1 return, correct turn-2 Working state, and exactly one eventual turn-2 return. Repeat with delayed marks hydration and another reload before turn 2 finishes.

3. **Define repeated and stale snapshot handling, not only first hydration. — §3.7 `agentTurns`, B11, §9.3**

   `hydrate()` is specified for **every attach and list reply**, but its relationship to an already-hydrated live entry is incomplete.

   A non-emitting snapshot that advances `completedOrdinal` can consume the advance before the matching live completion arrives. The later `report()` then sees no increase and emits nothing. Unless reconciliation runs for that snapshot too, an existing working mark is left unfinished. “Reconcile once per thread” does not establish that repeated-snapshot behavior.

   The new `unknown` flag also changes **within an ordinal**. Ordinal maxima alone cannot distinguish a pre-overflow snapshot from the later overflow state; blindly replacing it can restore false certainty.

   **Change:** specify one complete snapshot-application rule for initial hydration, reconnect hydration, and subsequent list/attach responses. Counters and outcomes must not regress; unavailable/unknown state needs explicit ordering semantics. Any snapshot that absorbs an unhandled completion must trigger generation-checked reconciliation of existing marks, without importing untracked history.

   **Acceptance:** hydrated running turn → completed snapshot → matching live idle; reverse delivery order; stale running snapshot after completion; pre-overflow snapshot after `unknown`; and a genuinely newer turn clearing `unknown`. Each must preserve authoritative state and produce at most one return.

## 3. Should-fix

- **Make synthetic-created handling explicit. — §3.7.** `AgentSurface.AttachAsync` synthesizes `*.created` on every attach (`AgentSurface.cs:264–269`). Zero hydration must be restricted to genuine creation, not that replay announcement; otherwise replayed turn notifications bypass the intended pre-hydration queue.

- **Bound pending agent notifications. — §§3.7, 8.** Name limits and cleanup for per-key messages awaiting hydration, especially failed attach, disconnect, and abandoned keys. Whole-state notifications should permit compact retention rather than an indefinitely growing event queue.

- **Tighten the task DTO. — §§3.7–3.8.** The prose says the worker’s `(inc, turn)` is stored in the task row’s value, but `ThreadRow` does not declare that field. Declare it and the valid range of `workerTurn` used by the `2²⁰` encoding.

- **Keep the mounted gates decisive. — §§2.5, 9, 12.** Per-ID cells, explicit `railGraph.sync`, disposed roots, and identity preservation are credible designs, not measured results. Retain alternate-lens/collapsed tests and unchanged multi-desktop coverage. The current `expectActiveTabOn()` still directly queries `.tab-bar` and additionally checks the foreground host in the status bar; preserve both readiness checks during helper migration.

- **Resolve remaining reference contradictions.** The backslash fallback allowed in §3.6 conflicts with §7.7’s absolute prohibition; §7.2 still cites old contrast evidence. These can otherwise become incorrect implementation assertions.

## 4. What is already strong

- **Earlier lifecycle corrections hold:** ordinary completion is `sm:complete`; docking adopts before retirement; exited-worker navigation respects restore’s deletion of proven-exited tiles.
- **T0 fixes a real source defect:** tasks currently persist neither owner nor host and can restore through the first available manager.
- **Rune ownership fits the rules:** dedicated stores, pure builders, shallow-map replacement, execution-owned render state, disposers, and bare `flushSync()`.
- **Backend gaps are identified honestly:** B8 is conditional persistence, B9 changes ordered delivery, B10 needs independent inventory, and B11 adds a real parser.
- **The notification-based turn start is a sensible simplification:** it avoids reply-versus-completion coupling while preserving existing create ordering.
- **Compatibility and phasing are substantially improved:** deliberate selector migrations, permanent `isDesktopExecuting` ownership, and separate inline-approval acceptance reduce navigation risk.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds internal and clock-injected; validate passive reading and tailing before exposing settings.
2. **B11 `/claude`:** Keep daemon-owned admission and counting, verify actual result outcome fields, and complete the frontend refusal path before enforcing single-open-turn admission.
3. **Reconnect sequencing:** Accept caller-manager-first plus serialized stragglers, with shared pending state lasting until both sessions are usable and repeated activation unable to overlap recovery.

*Read-only review of v9, v2–v9 change records, round-1–8 review bodies, research, HTML, supplied renders, named rules, current sidebar, and supporting source. No files were modified or tests run.*

