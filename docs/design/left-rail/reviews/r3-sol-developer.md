
> plan · gpt-6.1-sol-fast

I’ll review v3 against the earlier must-fixes and the current frontend stores, backend data, and E2E selectors.
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v2.md
✱ Glob ".claude/rules/*.md" 0 matches
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/SPEC.md [offset=647, limit=500]
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read .claude/rules
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/single-source-of-truth.md
→ Read .claude/rules/flush-sync.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/test-multi-desktop.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts
→ Read test-results/sidebar-design/mockup.html [limit=240]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/ui-prefs.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=330]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-overlay.svelte.ts [limit=260]
→ Read test-results/sidebar-design/mockup.html [offset=241, limit=470]
→ Read src/BeagleTerm/App/Handlers/ConnectionHandler.cs [offset=120, limit=150]
→ Read src/BeagleTerm.Frontend/src/lib/stores/rpc.ts [limit=260]
→ Read src/BeagleTerm.Frontend/src/lib/stores/session-manager.svelte.ts [limit=150]
✱ Grep "ui:pref:set|function reconnect\(|sm:complete|diffSinceBase|git:diff" in src/BeagleTerm.Frontend/src/lib · 65 matches
→ Read test-results/sidebar-design/mockup.html [offset=694, limit=25]
→ Read src/BeagleTerm.Frontend/src/lib/stores/environment.svelte.ts [limit=160]
→ Read src/BeagleTerm.Frontend/src/lib/stores/session-manager.svelte.ts [offset=250, limit=40]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1225, limit=90]
✱ Grep "SetUiPreference|HandlePrefSet|ui:pref:value|ui:pref:saved|ui:pref:set" in src · 8 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=400, limit=160]
→ Read src/BeagleTerm.Frontend/src/lib/components/widgets/GitStatusWidget.svelte [offset=90, limit=100]
→ Skill "agnt"
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md [limit=100]
→ Read src/BeagleTerm.Services/Store/SessionStore.cs [offset=863, limit=35]
→ Read src/BeagleTerm/App/Handlers/UiPreferencesHandler.cs
→ Read tests/playwright/tests/sidebar-interactions.spec.ts [offset=222, limit=40]
✱ Grep "diffSinceBase|sm.complete" in src/BeagleTerm.SessionServer · 13 matches
✱ Grep "endTime|createExecution|executionActions|closeDesktop|turn" in src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts · 100 matches
V3 genuinely addresses several earlier blockers: prompt getters, explicit return records, selector parity, and the tree-role phase order. I’m checking the remaining lifecycle details now; persistence, watched-completion detection, and task review still have gaps that the changelog calls resolved.
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read src/BeagleTerm.Frontend/src/lib/stores/ai-chat.svelte.ts [offset=370, limit=150]
→ Read src/BeagleTerm.Frontend/src/lib/stores/host-desktops.svelte.ts [limit=180]
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=210, limit=85]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-overlay.svelte.ts [offset=260, limit=175]
→ Read src/BeagleTerm.SessionServer/SmRpcHandler.cs [offset=870, limit=70]
→ Read src/BeagleTerm.Frontend/src/lib/stores/widget-panels.svelte.ts [offset=20, limit=125]
✱ Grep "HandleReconnect|sm:reconnect" in src/BeagleTerm/App/Handlers · 0 matches
✱ Grep "IntersectionObserver|visibility|visibleExecution" in src/BeagleTerm.Frontend/src/lib/stores · 30 matches
✱ Glob "**/*Sm*Handler*.cs" in src/BeagleTerm · 3 matches
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read src/BeagleTerm.Frontend/src/lib/stores/live-shelf.svelte.ts [limit=180]
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [limit=280]
→ Read src/BeagleTerm.Frontend/src/lib/stores/server-replace-prompt.svelte.ts [limit=115]
→ Read src/BeagleTerm.Frontend/src/lib/stores/auth-prompts.svelte.ts [limit=130]
→ Read src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts [limit=160]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=560, limit=150]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=820, limit=115]
SCORE: 8/10

## 1. Verdict

V3 is a meaningful improvement over v2: the prompt getter/act model, explicit return records, selector corrections, uncertainty handling, and tree-role phase ordering genuinely address earlier findings. The design fits the codebase’s Svelte 5 patterns, but several “resolved” claims still lack a complete implementation contract—particularly durable Inbox state, watched-completion detection, snooze escalation, and task review. I would approve the direction, but not yet treat this as an implementation-ready, independently shippable phase plan.

This review covers v3, both changelogs, all round-1/round-2 reviews, the research, HTML and supplied renders, the named rules, and supporting frontend/backend source. No files were changed or tests run.

## 2. MUST-FIX to reach 9/10

1. **Finish return identity, hydration, and generation semantics. — §§2.5, 3.3, 3.7**

   Persisting `returnedAt` fixes the previous missing-field problem, but a thread key is still doing two jobs: identifying a conversation and identifying one return. `ReturnRecord.key` is the thread key, while starting work silently settles its previous return and the next ending creates another record. The spec does not define whether that replaces the old record, which generation Undo targets, or how a late save or delayed two-second grace callback is prevented from changing a newer turn.

   Restore also needs a separate operation. Calling `ended` while reconstructing historical executions cannot simultaneously mean “hydrate existing history” and “a new unwatched ending happened.” An execution having `endTime` does not establish whether a return record was previously written.

   **Change:** define `threadKey` separately from a return generation; make settle, undo, delayed callbacks, and persistence generation-aware. Specify hydration that does not emit returns, plus an explicit reconciliation step after replay completes. Cover finish → immediate reload, two consecutive turns, stale Undo after a new turn, and restore while still working. Rekey only after the replacement session successfully binds: current `desktop-overlay.svelte.ts:355–369` deliberately preserves the old conversation when restart fails.

2. **Make the persistence promise match the actual preference protocol and storage scope. — §§3.4, 3.7, 11**

   `UiPreferencesHandler.cs:51–63` writes the value and sends **uncorrelated** `ui:pref:saved` / validation-error messages. It does not provide the correlated write contract needed to identify which marks write failed and roll back that generation reliably.

   More importantly, `inbox.marks` is one shared database preference, not per-window storage. `SessionStore.SetUiPreference` unconditionally replaces the value. Two windows loading different snapshots can overwrite each other’s records even if live synchronization is deferred. That is lost data, not merely delayed agreement.

   Finally, a debounced WebSocket write initiated on `pagehide` is not an acknowledged durability boundary, and “cap 500” has no defined outcome when all 500 records are protected.

   **Change:** add correlated write acknowledgements and serialized, revision-aware writes; choose an explicit storage scope or merge policy that prevents cross-window overwrite. Define the pending/failed-save state and the supported reload guarantee. Specify protected-record overflow behavior rather than promising both a hard cap and no eviction of protected items. Add these backend requirements to §11.

3. **Specify the observation contract behind “watched,” rather than leaving the decisive input implicit. — §§3.1, 3.3, 3.7, 8**

   `attentionStore.isLookingAt` exists only as a private function (`attention.svelte.ts:106`); it is not currently exposed. It also knows desktop/window focus, not which split pane, execution, or chat is actually visible.

   There is useful existing infrastructure: `live-shelf.svelte.ts` tracks execution intersection. However, it intentionally treats missing observations as unknown and does not detect an overlay covering a block. Reusing `!isHidden(id)` as “watched” would therefore suppress returns without proof the user saw them.

   **Change:** name a store-owned observation API, its component registration/disposal points, and the unknown-state policy. Combine execution intersection with foreground/split ownership and overlay visibility; use the selected chat slot, not merely its desktop. Capture that answer at the end transition, before the two-second grace period. Test an active desktop with a background pane, an obscuring editor/chat, a scrolled-away block, and completion during reveal. These cases matter more than the current active-desktop-versus-other-desktop test alone.

4. **Complete the reactive index without dropping state or retaining unlimited history. — §§2.3–2.5, 8, 9.3**

   The transition-written index is the right answer to the previous output-history scan. Its current contract is nevertheless incomplete:

   - Ordinary command completion is handled in `execution-actions.svelte.ts:1239–1290`, not just the proposed three sites in `desktop.svelte.ts`. Failed starts, cancellation, clear/removal, process retirement, and restore must also keep the index correct.
   - `turn-index` is described as both a running-turn index and a store of “running and ended turns,” without a retention rule. Retaining every ended command creates a second execution-history store beside return records.
   - Activity cells updated only when `state/since` changes would miss `lastOutputAt`, evidence, title, and progress changes. Those fields exist independently in `process-activity.svelte.ts:14–26`.
   - “Output chunk → zero rail rows updated” conflicts with preserved unread counts: `appendOutputToExecution` increments background-desktop unread counts on output (`desktop.svelte.ts:466–473`).

   **Change:** enumerate the actual lifecycle writers and retirement hooks; keep live turns in the index and completed obligations in return records. Separate structural/status dependencies from leaf telemetry dependencies. Preserve the whole activity answer while updating only affected consumers. Restate the budget precisely: output must not rebuild the node graph, while intentional unread or leaf-telemetry changes may update their own indicators. Require mounted browser-conditioned tests and the repo’s mutation-then-`flushSync()` pattern for new bus-driven state.

5. **Complete snooze integration at the escalation boundary and define terminal request generations. — §§2.4, 3.5, 8**

   Separating blocked from eligible is a genuine fix. Checking suppression only inside `attentionStore.request()`, however, does not cover all escalation paths. `relight()` calls `light()` directly (`attention.svelte.ts:142–145`) on tab/window changes. Muting must also remove an already-lit source and settle OS attention when no unsuppressed source remains.

   The request-generation contract is also absent for ordinary terminal input. `ProcessActivity` has state and evidence, but no request id. Stamping `since` alone does not define how repeated classifier reports, answering, remounting, and a genuinely new prompt differ.

   **Change:** enforce suppression in the common escalation path, preserve pending source state, clear existing escalation on mute, and explicitly re-evaluate it on expiry. Define a terminal blocking-episode identity and pass generation identity through reporter calls. Handle attention-source migration when a slot key becomes a journal key. Extend acceptance to snooze → switch away/blur → no relight, expiry without provider output, and two independently blocked sources on one desktop.

6. **Make “Review changes” review the task’s changes, including committed work. — §3.8**

   The replacement destination is real, but it does not resolve the full previous task-review finding. `GitStatusWidget.svelte:132–151` displays staged/unstaged working-tree diffs. A worker that commits its changes can leave that panel clean, even though its task branch differs substantially from the base.

   The existing task API explicitly understands the correct scope: `taskStore.diff()` calls `git:diffSinceBase` with `task.baseRef` and `task.id` (`tasks.svelte.ts:241–249`).

   **Change:** reuse the existing diff renderer with the task’s base-comparison result, or add an explicit task/base mode to the panel. Preserve the task’s host/worktree binding and resolve its current session rather than trusting an obsolete manager id. Acceptance must include a committed-but-unmerged task, an uncommitted task, and two tasks on different desktops/hosts. Opening ordinary git status is useful, but does not by itself fulfill “Review changes.”

7. **Repair the remaining phase dependencies and split B6’s two deliverables. — §§4.3, 8, 11–12**

   The old child-rows-under-tablist hole is fixed. There are still dependencies crossing the promised independently shippable phases:

   - Phase 1c’s canonical nodes include chats, but reactive chat-source registration is scheduled for 2a.
   - Phase 1c introduces an index whose `ended` operation is said to create return records, while their owner arrives in 2b.
   - State-at-close is backend work bundled into B6, potentially deferred to phase 5, yet §4.3 presents it as part of the earlier close flow.
   - Phase 1b claims the entire §4.4 table, although several states belong to Inbox, Projects, and host flows introduced later.

   **Change:** publish an explicit dependency table. Either bring chat observation into 1c or state which child kinds that phase actually supports. Keep the turn index independent of later persistence through a defined transition-consumer seam. Split close-time snapshot persistence from detached-agent monitoring, and schedule each before its first promised UI consumer. Assign each empty/error state to its owning feature phase.

## 3. Should-fix

- **Reconnect is now plausible, but its fallback still reports dispatch rather than acceptance. — §4.2**  
  The initial correlated request is correct. The fallback then calls the existing fire-and-forget `sessionManagerStore.reconnect()`. `SmReconnectHandler.cs:55–68` can explicitly reject an unknown manager, so `via-sessions` must not be presented as proof a reconnect started. Correlate those acknowledgements and define repeated-click/same-host concurrency behavior.

- **Make the source contracts fully typed. — §§2.3, 3.6–3.7**  
  `ActivateRef`, `ProjectRef`, marks’ `workingAt`, and return-record navigation/retry references are referenced without complete definitions. Include provider/host scope where needed so equal-looking ids cannot accidentally identify different objects.

- **Trace B1 through the actual wire. — §§6.1, 11**  
  The concrete completion producer is `SmRpcHandler.SettleAsync`, with the frontend payload in `session-manager.svelte.ts`. Name the GUI forwarding and ingestion changes too. Include Windows path behavior alongside Linux tests, and do not perform repository I/O inside the execution’s completion-report lock.

- **Preserve the corrected selector matrix, but stop calling it demonstrated parity. — §9.1**  
  The idle-indicator and active-desktop unread contracts now match `sidebar-interactions.spec.ts:239–259`. That resolves the earlier specification error; passing unchanged remains implementation acceptance. Also exercise `.tab-bar` fixtures after changing lenses and reloading with a non-Sessions lens selected.

- **Keep prototype limitations explicit. — §§5.3, 7.7**  
  The HTML still renders several tree groups as siblings without the ownership specified for production. Narrow Settle styling also implements focused visibility but not the stated hover rule. These need not invalidate a static mockup, but should not become copied production markup.

## 4. What is already strong

- Pure projections, stable node identity, rune stores, and a component-owned source adapter fit this frontend.
- Prompt getters preserve provider ownership; request-bound acts, provider option ids, and Open-only incomplete prompts resolve important earlier issues.
- `unverified`, proven loss, and daemon-wide notices are now represented honestly.
- The selector inventory and deliberate host-spec migration are substantially more credible.
- Keeping Sessions as default, moving hosts beside affected work, and isolating inline approval into its own phase provide a sound rollout direction.

## 5. Answers to the open questions

1. **B6 timing:** Split it: close-time snapshots must precede the close-state UI; detached-agent monitoring may follow 2b if the scoped Inbox limitation remains explicit.
2. **Reconnect fallback:** Accept the session-manager fallback provisionally, with correlated acceptance and same-host concurrency tests; B4 need not block the rail.
3. **Watched failures:** Keep v3’s no-row policy, provided “watched” requires positive visibility evidence; unknown observation must not suppress a failure.
4. **Daemon-owned marks:** Yes when shared-work windows become common, but prevent shared-preference overwrite now—deferring live synchronization cannot mean accepting lost records.

