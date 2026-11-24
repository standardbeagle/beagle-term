
> plan · gpt-6.1-sol-fast

I’ll check v4 against the earlier must-fixes and the current stores, backend contracts, and E2E selectors, focusing on what this codebase can reliably implement.
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/SPEC.md [offset=500, limit=700]
→ Read test-results/sidebar-design/reviews
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/SPEC.md [offset=1011]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
✱ Glob ".claude/rules/*.md" 0 matches
→ Read .claude/rules
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/single-source-of-truth.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/flush-sync.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/test-multi-desktop.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs
→ Read src/BeagleTerm/App/Handlers/UiPreferencesHandler.cs
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-shared.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/agent-attachment.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/live-shelf.svelte.ts [limit=240]
→ Read test-results/sidebar-design/mockup.html [limit=220]
→ Read src/BeagleTerm.Frontend/src/lib/utils/transcript-restore.ts
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=145, limit=80]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=390]
✱ Grep "endTime\s*[:=]|\.id\s*=|setExecutionProcess|appendExecution" in src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts · 100 matches
✱ Grep "attach|replay|attached|isProcessing" in src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte · 100 matches
→ Read test-results/sidebar-design/mockup.html [offset=221, limit=330]
→ Read src/BeagleTerm.Services/Store/SessionStore.cs [offset=860, limit=70]
→ Read src/BeagleTerm.Frontend/src/lib/stores/rpc.ts [limit=150]
✱ Grep "endTime\s*[:=]|\.id\s*=|appendExecution|retireExecution" in src/BeagleTerm.Frontend/src/lib/stores · 49 matches
✱ Grep "attach|replay|isProcessing" in src/BeagleTerm.Frontend/src/lib/components · 100 matches
V4 addresses several earlier findings directly: it names a single execution-end writer, separates return generations from thread identity, fixes the task diff scope, and defines the modal hand-off. I’ve found remaining gaps in the proposed lifecycle contracts: execution IDs change after creation, Claude has no explicit replay-end marker, and task persistence does not retain the owner the review panel expects.
→ Read test-results/sidebar-design/mockup.html [offset=551, limit=210]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1000, limit=155]
→ Read src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte [offset=240, limit=70]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=300, limit=70]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=550, limit=90]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=1510, limit=145]
→ Read src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte [offset=725, limit=65]
→ Skill "agnt"
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md [limit=100]
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read tests/playwright/tests/sidebar-interactions.spec.ts [offset=220, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-runtime.ts [limit=210]
→ Read src/BeagleTerm.Frontend/src/lib/stores/ai-chat.svelte.ts [offset=375, limit=120]
→ Read tests/playwright/fixtures/index.ts [offset=135, limit=50]
→ Read src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts [limit=130]
✱ Grep "restoreTranscript\(|bindSession\(|taskStore" in src/BeagleTerm.Frontend/src/lib/stores · 6 matches
✱ Grep "replay|attached|AttachAsync" in src/BeagleTerm.SessionServer · 14 matches
→ Skill "dev-standards"
→ Read C:/Users/dev/.agents/manuals/dev-standards/perf-ceiling/SKILL.md [limit=150]
→ Read src/BeagleTerm.SessionServer/ProcessRpcHandler.cs [offset=1030, limit=75]
→ Read src/BeagleTerm.Frontend/src/lib/stores/server-replace-prompt.svelte.ts [limit=135]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=480, limit=55]
→ Read src/BeagleTerm.Frontend/src/lib/utils/focus-trap.ts [limit=150]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=1025, limit=45]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=690, limit=55]
✱ Grep "markBackgrounded" in src/BeagleTerm.Frontend/src · 4 matches
→ Read src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte [offset=1100, limit=48]
✱ Grep "\.endTime\s*=|endTime:" in src/BeagleTerm.Frontend/src/lib/components · 2 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=534, limit=95]
✱ Grep "create.*Execution|restoredPtyExecutionIds|sessionId: r|recorded.sessionId" in src/BeagleTerm.Frontend/src/lib/stores · 14 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=630, limit=75]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=1680, limit=85]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=840, limit=45]
SCORE: 8/10

## 1. Verdict

V4 genuinely resolves much of the earlier feedback: the single end-writer proposal, primitive blocked predicate, observation owner, snooze escalation boundary, modal policy, task/base diff, and phase split are substantive improvements. The component/store boundaries fit this codebase, and the selector compatibility plan is now credible as acceptance work. However, return tracking still depends on incomplete execution-identity, replay-completion, persistence, and task-binding contracts; those gaps can leave permanent Working rows, recreate settled work, or open a review against the wrong host.

I read the v4 spec, HTML and supplied renders, all round-1–3 reviews, changelogs, research, current sidebar, named rules, and supporting source. No files were modified or tests run.

## 2. MUST-FIX to reach 9/10

1. **Finish the execution lifecycle contract beyond centralising `endTime`. — §§2.3, 2.5, 3.7, 8**

   The fourteen-site inventory is real, but it is not a complete lifecycle inventory:

   - `appendExecution` receives a **pending** execution. `execution-actions.svelte.ts:1058–1060` subsequently replaces its ID with the server execution ID and resets its start time. The proposed index has no rename/start-confirmation operation. Following the spec literally leaves the pending ID indexed and sends `ended` for a different ID.
   - `sm:exec:routed` removes the pending execution and substitutes a PTY block (`execution-actions.svelte.ts:1111–1132`) without an ordinary ending.
   - `markBackgrounded` writes `endTime` (`execution-actions.svelte.ts:487–499`), but that is not evidence that the underlying work finished.
   - Already-ended system messages pass through `appendExecution`. Calling `turnIndex.started` unconditionally there would index them after `endedExecution` already ran.
   - The repository now has `onRetireExecution` / `onRetireProcess` hooks in `process-runtime.ts`. The index should join that retirement mechanism rather than require each removal path to remember another cleanup.

   **Change:** distinguish pending, confirmed-started, rebound/replaced, finished, and retired operations. Specify which `endExecution` reasons emit a return, make ending idempotent, and exclude non-work/system executions. Add tests for pending → server ID → completion, pending → PTY routing, backgrounding, already-ended insertion, and clear/process retirement.

   **Also fix durable inline-PTY identity:** `createPtyExecutionForProcess` mints a fresh `pty-<uuid>` after reload (`execution-actions.svelte.ts:666–667`), while recorded PTY attachments retain the daemon process ID, not that execution ID. Consequently, `term:<executionId>` cannot reconnect an old working mark—or a task’s persisted worker ID—to the restored block. Persist the original execution identity or define a durable daemon-process/attachment-key mapping and rekey operation. The previous index/identity findings are only partially resolved until these paths are covered.

2. **Make B8 enforce the persistence semantics the spec promises. — §§3.4, 3.7, 11–12**

   Per-record preferences fix different-record whole-blob overwrite. They do **not** implement last-writer-wins by `updatedAt`: `SessionStore.SetUiPreference` unconditionally overwrites the row (`SessionStore.cs:884–899`), and B8 currently adds acknowledgements, deletion, and prefix listing—not revision comparison.

   For example, window A settles a record with a newer timestamp; window B later retries its older snapshot. The database now contains B’s older value. Client-side merge on focus cannot recover A’s value after both windows reload. Physical deletion also needs a rule preventing another window’s stale pending write from resurrecting a pruned or rekeyed record.

   There is a separate single-window failure: the thread mark and return record are different writes. If clearing `workingAt` is acknowledged before the return record is saved, reload sees neither an outstanding working mark nor a return to reconcile. The spec’s “finish → reload at once” recovery promise then fails.

   **Change:**
   - Define and enforce record revisions at the backend write boundary, including deterministic ties and stale retries.
   - Define deletion/rekey conflict semantics.
   - Save and acknowledge a return before clearing its recovery mark, or provide an atomic mutation covering both.
   - Make prefix listing correlated too: today `HandleList` discards the request payload and sends an uncorrelated result.
   - Replace “the working mark was acknowledged when the turn started” with a guarantee consistent with its 500ms debounce.

   Ordinary preference rows can remain the storage format. This does not require adopting daemon-owned live synchronization now. Acceptance needs same-record out-of-order retries, reload between the two ending writes, and stale writes after delete/rekey—not only two windows settling different rows.

3. **Name real restoration barriers; returning from `restoreDesktops` is not one. — §§2.5, 3.7, 8, 11–12**

   Hydrate-versus-transition is the right correction, but the reconciliation table assumes completion signals that are not consistently available:

   - `restoreDesktops` launches asynchronous connects. `restoreTranscript` later starts a callback-based history request (`desktop-restore.ts:1538–1609`). Reconciliation “at the end of `restoreDesktops`” can therefore run before command history and live bindings exist.
   - Claude explicitly has **no end-of-replay marker**. `ClaudeChat.svelte:252–261` uses a 1.5-second quiet heuristic; `ProcessRpcHandler.cs:1048–1090` replies before replaying. Neither the attach reply nor a silence interval proves the complete retained transcript has arrived.
   - Failed history retrieval must not be interpreted as an idle thread that finished while away.

   **Change:** provide a per-process restoration result that distinguishes successful history hydration, verified live work, and unresolved restoration. Reconcile only after that result and marks hydration are available. For Claude, add an ordered replay-complete signal/watermark through the daemon and GUI, or explicitly narrow the recovery promise; if adding it, include the backend work and phase dependency.

   Test delayed history, failed history, a replay pause longer than the current quiet window, and a completion arriving during restoration. The new generation model is sound, but it cannot compensate for reconciling incomplete input.

4. **Repair task ownership before relying on it for persistent review panels. — §§3.8, 6.2, 8, 12**

   The switch to `git:diffSinceBase` genuinely resolves the earlier committed-work review problem. The claimed host binding does not yet hold:

   - `Task` retains a transient `GitTarget.sessionManagerId`, but no durable owner.
   - `tasks.svelte.ts:136–149` persists `ownerProcessId: undefined` and no durable host identity.
   - On restore, the null-owner resolver selects the desktop’s first process with a session manager (`desktop-restore.ts:579–583`). On a mixed-host desktop that may be another host.
   - Although `taskStore.bindSession` exists, the restore connect paths currently call `widgetPanelStore.bindSession`, not the task equivalent.

   Thus “the panel persists by `(ownerProcessId, taskId)`” depends on an owner that task creation does not save. This is an existing task-binding defect the proposed feature inherits.

   **Change:** capture and persist the task’s owner and authoritative host binding at creation, retain them in the task model, and rebind through that owner on reconnect. Legacy ownerless tasks should remain explicitly unresolved rather than adopt an arbitrary session. Wire task rebinding into restoration, and use the durable worker mapping from must-fix 1.

   Acceptance must include two tasks on different hosts **within one desktop**, then reload with reversed connection-completion order. Each review must show its own patches and each Open worker action must reach its own worker.

## 3. Should-fix

- **Make the invalidation strategy unambiguous. — §2.5**  
  A global slot-membership version counter would invalidate every desktop’s reader, contrary to the “that desktop only” budget. Specify per-desktop membership cells. Also define whether daemon `title` is leaf telemetry or a structural node title; reading it into `RailNode.title` defeats the stated telemetry boundary. Keep the mounted derivation tests, and include scanned work and resize-observer activity, not just unchanged DOM.

- **Split phase 2b into verifiable units. — §12**  
  It combines persistence/reconciliation, observation, snooze/OS attention, rekeying, undo, and a new task-review panel. Separate those logical units and their gates. The 1c split is a genuine fix; apply the same discipline to this remaining concentration of lifecycle changes.

- **Choose the E2E lens strategy now. — §9.1**  
  “Keep Sessions mounted, or make the fixture select it” remains an implementation fork. Prefer explicit fixture navigation before desktop interaction, so tests exercise visible controls rather than a hidden `.tab-bar`. Preserve the verified idle-indicator and active-desktop unread contracts.

- **Do not infer file creation from all hunks having `OldCount == 0`. — §3.8**  
  That is not a dependable file-status contract, particularly for empty/binary files. Omit status labels until the parser exposes authoritative metadata, or add that small backend field.

- **Correct the `hasConnectedRemotes` diagnosis. — §8**  
  It is a derived function, but its current consumer calls `hasConnectedRemotes()` at `DesktopSidebar.svelte:266`; that use is not simply “always truthy.” Converting it to an idiomatic derived boolean is reasonable, but describe the actual change accurately.

## 4. What is already strong

- The earlier **observation-owner**, **snooze-at-`light()`**, **primitive blocked predicate**, **modal hand-off**, and **B6a/B6b dependency** findings are genuinely addressed in the design.
- Pure projections, rune stores, narrow registration seams with disposers, and mutation-then-bare-`flushSync()` fit the repository rules.
- The task review now uses the correct base-comparison API, which source confirms includes committed and uncommitted changes.
- Host inventory moves out of primary navigation; recovery shares one act with the existing banner.
- Selector preservation is now explicitly a contract to verify, rather than claimed proof.
- The HTML and renders substantiate the narrower request wells, fixed scope footer, dot gutter, and revised orb structure; production accessibility limitations are clearly identified.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS`:** Keep two minutes as an internal constant initially; inject the clock for tests and treat missing presence evidence as unwatched.
2. **One reconnect then stragglers:** Accept provisionally; the source confirms a correlated “attempt started” reply, but sibling recovery still needs the specified two-desktop test.
3. **Preference rows versus dedicated table:** Preference rows are adequate only with enforced revisions and safe multi-record ordering; table choice can wait, those semantics cannot.
4. **Credential “Decide later”:** Keep v4’s decision—one modal, with Cancel as the existing explicit way to stop the pending connect.

