
> plan · gpt-6.1-sol-fast

I’ll review v11 against the earlier must-fixes and the current frontend and backend contracts, focusing on implementability, reactivity, and test risk. I’ll keep the review read-only.
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
✱ Glob ".claude/rules/*.md" 0 matches
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v11.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/SPEC.md [offset=396, limit=420]
→ Read test-results/sidebar-design/SPEC.md [offset=700, limit=300]
→ Read .claude/rules
→ Read test-results/sidebar-design/SPEC.md [offset=1390, limit=400]
→ Read test-results/sidebar-design/SPEC.md [offset=1000, limit=390]
→ Read .claude/rules/single-source-of-truth.md
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/flush-sync.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/test-multi-desktop.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read test-results/sidebar-design/reviews/r10-sol-developer.md
→ Read test-results/sidebar-design/reviews/r10-fable-developer.md
→ Read test-results/sidebar-design/SPEC.md [offset=1703, limit=100]
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read test-results/sidebar-design/CHANGES-v7.md
→ Read test-results/sidebar-design/CHANGES-v8.md
→ Read test-results/sidebar-design/CHANGES-v9.md
→ Read test-results/sidebar-design/CHANGES-v10.md
→ Read test-results/sidebar-design/research-t3code.md
✱ Grep "SCORE:" in test-results/sidebar-design/reviews · 62 matches
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md [offset=75]
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md [offset=87]
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md [offset=104]
→ Read src/BeagleTerm.SessionServer/AgentSurface.cs [limit=340]
→ Read src/BeagleTerm.SessionServer/ManagedProcess.cs [offset=395, limit=60]
→ Read src/BeagleTerm.SessionServer/ProcessRpcHandler.cs [offset=705, limit=70]
→ Read src/BeagleTerm.SessionServer/AgentSessionJournal.cs [limit=300]
→ Read src/BeagleTerm.Core/Acp/AcpService.cs [offset=365, limit=145]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=410]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md [offset=245]
→ Read test-results/sidebar-design/reviews/r6-fable-developer.md
→ Read test-results/sidebar-design/reviews/r6-sol-developer.md [offset=278]
→ Read test-results/sidebar-design/reviews/r7-fable-developer.md
→ Read test-results/sidebar-design/reviews/r7-sol-developer.md [offset=108]
→ Read test-results/sidebar-design/reviews/r8-fable-developer.md
→ Read test-results/sidebar-design/reviews/r8-sol-developer.md [offset=119]
→ Read test-results/sidebar-design/reviews/r9-fable-developer.md
→ Read test-results/sidebar-design/reviews/r9-sol-developer.md [offset=125]
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md [offset=44]
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md [offset=44]
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md [offset=58]
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md [offset=52]
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md [offset=61]
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md [offset=74]
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md [offset=64]
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md [offset=60]
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r6-fable-ux.md
→ Read test-results/sidebar-design/reviews/r6-sol-appearance.md [offset=75]
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r6-sol-ux.md [offset=85]
→ Read test-results/sidebar-design/reviews/r6-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r7-fable-ux.md
→ Read test-results/sidebar-design/reviews/r7-sol-ux.md [offset=89]
→ Read test-results/sidebar-design/reviews/r7-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r7-sol-appearance.md [offset=81]
→ Read test-results/sidebar-design/reviews/r8-fable-ux.md
→ Read test-results/sidebar-design/reviews/r8-sol-ux.md [offset=98]
→ Read test-results/sidebar-design/reviews/r8-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r8-sol-appearance.md [offset=88]
→ Read test-results/sidebar-design/reviews/r10-fable-ux.md
→ Read test-results/sidebar-design/reviews/r10-sol-ux.md [offset=108]
→ Read test-results/sidebar-design/reviews/r10-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r10-sol-appearance.md [offset=100]
→ Skill "agnt"
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md [limit=95]
→ Read tests/playwright/fixtures/index.ts [offset=145, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=280, limit=40]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=585, limit=32]
→ Read test-results/sidebar-design/mockup.html [limit=300]
V11 addresses the main round-10 findings: it moves the stdin write outside the state lock and defines keyed structural cells for the coarse stores. I’m checking two remaining edges before scoring it: whether notification enqueueing can still perform I/O under that lock, and whether uncertainty stays honest after more than one overlapping prompt.
✗ Read src/BeagleTerm.SessionServer/ServerClient.cs failed [limit=210]
Error: File not found: C:\Users\dev\work\beagle-term\src\BeagleTerm.SessionServer\ServerClient.cs
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
✱ Grep "RecordAndResolveOwner|Persist\?\.Invoke|Record\(" in src/BeagleTerm.SessionServer/AgentSessionJournal.cs · 8 matches
→ Read test-results/sidebar-design/mockup.html [offset=301, limit=300]
→ Read test-results/sidebar-design/mockup.html [offset=601, limit=300]
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
✱ Grep "class ServerClient|Task WriteLineAsync|ValueTask WriteLineAsync" in src/BeagleTerm.SessionServer · 2 matches
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read src/BeagleTerm.SessionServer/AgentSessionJournal.cs [offset=785, limit=95]
→ Read src/BeagleTerm.SessionServer/CopilotRpcHandler.cs [offset=845, limit=125]
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=265, limit=95]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1165, limit=145]
→ Read src/BeagleTerm.SessionServer/SessionServer.cs [offset=1770, limit=100]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process.svelte.ts [offset=470, limit=205]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=560, limit=32]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=2060, limit=35]
→ Read src/BeagleTerm.SessionServer/DispatchOrdering.cs [offset=195, limit=35]
→ Read src/BeagleTerm.SessionServer/PtyOutputPump.cs [offset=390, limit=100]
→ Read src/BeagleTerm.SessionServer/ManagedProcess.cs [offset=740, limit=48]
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=155, limit=35]
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [offset=48, limit=80]
→ Read src/BeagleTerm/App/Handlers/UiPreferencesHandler.cs
→ Read src/BeagleTerm.Frontend/src/lib/stores/environment.svelte.ts [offset=65, limit=55]
→ Read src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts [limit=120]
SCORE: 8/10

## 1. Verdict

V11 substantially resolves round 10’s two frontend implementation blockers: the stdin write leaves the state lock, and keyed structural cells now separate per-desktop derivations from coarse-store replacements. The component boundaries, selector strategy, lifecycle refactor, and phased rollout fit this codebase well. I would implement the navigation phases from this specification, but B11 still has incomplete uncertainty and notification-enqueue contracts that can undermine the Inbox’s authoritative state.

## 2. MUST-FIX to reach 9/10

1. **Preserve uncertainty across multiple overlapping prompts; a boolean cannot represent the supported input flow. — §3.7 `/claude` transition table, B11, §9.3**

   `queuedStart` remembers only whether *some* later prompt was delivered. Nothing limits that to one: `AiChat.svelte:302–325` permits locally settling an unconfirmed Stop, and that operation can be repeated.

   A deterministic failure sequence is:

   - A remains open.
   - Stop is locally settled; B is delivered.
   - Stop is locally settled again; C is delivered before A returns.
   - Both writes set the same `queuedStart = true`.
   - A’s result ends ordinal 1 and begins uncertain ordinal 2.
   - B’s result ends ordinal 2, leaving no open turn although C is still running.
   - Sending D now starts a **certain** turn under the specified “certainty returns” rule.
   - C’s result can end D as ordinary finished work.

   This reintroduces premature completion after the first overlap appeared to be handled correctly.

   **Change:** define the mechanism for arbitrarily repeated overlaps. Do not restore certainty merely because the current synthetic ordinal closed. Either establish prompt/result correspondence from the protocol, or keep uncertainty latched until a verified resynchronization boundary, such as a new process incarnation. A pending-start count alone is insufficient if the CLI can fold prompts.

   **Acceptance:** extend the current A/B test to A/B/C, followed by D, including reload between results. Every prompt must reach stdin; unresolved attribution must never become an ordinary finished return for newer work.

2. **Make the proposed notification enqueue genuinely enqueue-only under the state lock. — §3.7 locking and ACP contracts, B11**

   The blocking stdin-write deadlock is addressed. However, the referenced implementation does not establish the stronger replacement claim that notification handling performs no I/O under the state lock:

   - `AgentSurface.SendGated` can call `Drain` synchronously (`AgentSurface.cs:120–133`).
   - `Drain` calls `Send` synchronously (`:160–185`).
   - `Send` directly invokes `WriteQuietlyAsync` for the first link and uses `ExecuteSynchronously` for subsequent links (`:99–105`).
   - That reaches `ServerClient.WriteCoreAsync`; when its semaphore is immediately available, execution proceeds into the stream write before yielding (`SessionServer.cs:1839–1863`).

   Thus raising ACP’s idle event under the new state lock, or copying that chain for `process.turn`, can execute the write path while the caller still holds the lock. “It returns a Task” does not make it an enqueue-only operation.

   **Change:** explicitly separate immutable notification enqueueing from draining. The state-lock section may append the captured notification to an ordered queue; serialization, journal callbacks, and transport writes must run outside that critical section. If ACP retains event invocation inside the hold, its subscriber path needs this guarantee too.

   **Acceptance:** use a controllable notification sink to assert that no sink invocation occurs while the producer holds the state lock. Exercise both the first notification and a notification whose preceding chain link has already completed, while retaining version-order assertions.

3. **Carry uncertain outcomes into the durable return model and its reload rendering. — §§3.2, 3.7 `ThreadRow`, reconciliation, B8/B11**

   The daemon’s `lastOutcome` carries `uncertain`, and the UI promises “may have finished” after an uncertain ending. But the declared persisted `ThreadRow.ret` contains only outcome, exit/count data, and timestamps—there is no uncertainty field. `past` likewise has no corresponding field.

   As written, the specified return cannot retain the fact that prevents it becoming an ordinary green “finished” row. Depending on a currently attached daemon to reconstruct that fact would contradict the durable-return contract, especially when restoring a saved return without a successful attach.

   **Change:** define a shared typed return outcome that includes uncertainty, and preserve it through filing, hydration, reconciliation, settle/undo, and any retained past entry. State that a saved uncertain return remains uncertain when current daemon state is unavailable. Also replace B11’s obsolete “overflow sets `unknown`” wording with the actual `uncertain` contract.

   **Acceptance:** persist an uncertain ended return, reload with its host unavailable, and verify the neutral “may have finished” treatment and Open action remain. Repeat after Settle and Un-settle.

## 3. Should-fix

- **Specify splitter dependency isolation. — §2.5.** Comparisons against destination cells should be untracked, or use nonreactive comparison caches. Otherwise an `$effect` that reads and writes its own `SvelteMap` cells can subscribe to its output and perform extra passes. Count settled splitter passes, not merely node derivations, in the mounted test.

- **Extend the structural-cell inventory for Projects. — §§2.5, 6.1.** The current cell table does not name the keyed repository/cwd input needed when B1 arrives. Identify its owner and invalidation boundary before phase 3; do not let node derivations regain whole-store dependencies through `environmentStore`.

- **Track outstanding prompt refusals by correlation ID, rather than only “last prompt.” — §3.7.** Multiple unconfirmed sends are possible under the supported Stop flow. A late error for an earlier prompt must still find its text and optimistic message without disturbing a newer composer value.

- **Keep reconnect’s pending lifetime explicit in the implementation API. — §§4.2, 12.** The phase gate correctly says it lasts until sessions are usable. The example helper still returns at the initial acknowledgement. Give the shared per-host operation an explicit owner and terminal outcomes so the banner and rail cannot independently clear it.

- **Remove remaining reference contradictions.** Examples include the 10px versus 12px unseen gutter, the “Inbox only” title-wrapping statement despite the needs-you tree exception, and narrow well padding described below 200px but applied below 232px in the mockup.

## 4. What is already strong

The earlier findings are genuinely addressed in the current design contracts:

| Area | Assessment |
|---|---|
| **Round-10 coarse invalidation** | Structural projections and equality-checked keyed cells address the actual desktop-array and task-record replacement patterns in source. |
| **Earlier command lifecycle** | Ordinary completion really uses `sm:complete`; finishing before route lookup targets the backgrounded-command defect directly. |
| **Docking and ended workers** | Source confirms retire-before-create today and removal of proven-exited tiles on restore. Adoption before retirement and task-details navigation address those mechanisms honestly. |
| **Task ownership and review** | T0 fixes the verified missing owner/host persistence. B10 supplies data today’s capped patch and conflated `null` result cannot provide. |
| **Repository rules** | Dedicated rune stores, pure builders, disposed roots, execution-owned render state, provider-owned prompt getters, and bare `flushSync()` fit the named rules. |
| **E2E compatibility** | The plan preserves both remote-readiness checks, permanent `isDesktopExecuting` ownership, idle-indicator visibility, and active-desktop unread behavior; host-navigation migration is explicit. |
| **Phasing** | Lifecycle work precedes consumers, tree semantics arrive with children, and inline approval has its own gate. |

The HTML and supplied renders are useful implementation references. Their acknowledged static shortcuts should remain separate from mounted accessibility, clipboard, reactivity, and busy-app acceptance.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds internal and clock-injected; validate passive reading and tailing before exposing settings.
2. **B11 `/claude`:** Verify real result fields and repeated-overlap behavior before shipping; certainty must return through a proven protocol boundary, not a synthetic count reaching idle.
3. **Reconnect sequencing:** Accept caller-manager-first plus serialized stragglers, with one shared pending operation until both desktops can execute successfully and repeated activation cannot overlap recovery.

*Read-only review of v11, the v2–v11 change records, round-1–10 review bodies, research, mockup HTML and supplied renders, named rules, current sidebar, and supporting source. No files were modified or tests run.*

