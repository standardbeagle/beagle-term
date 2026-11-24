
> plan · gpt-6.1-sol-fast

I’ll check the v2 design against the round-1 findings and the frontend’s actual data and store contracts, with particular attention to implementation and E2E risks.
→ Read test-results/sidebar-design
✱ Glob "test-results/sidebar-design/reviews/r1-*" 0 matches
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v2.md
✱ Glob ".claude/rules/*.md" 0 matches
→ Read test-results/sidebar-design/research-t3code.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/reviews
→ Read .claude/rules
→ Read test-results/sidebar-design/mockup.html [limit=240]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/ai-chat.svelte.ts
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/test-multi-desktop.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/flush-sync.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read .claude/rules/single-source-of-truth.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/mockup.html [offset=241, limit=400]
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts [limit=420]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=330]
→ Read src/BeagleTerm.Frontend/src/lib/stores/connection.svelte.ts [limit=320]
→ Read src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts [limit=240]
✱ Grep "findDaemonProcessOwner|recordInlinePtySession" in src/BeagleTerm.Frontend/src · 29 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/host-desktops.svelte.ts [limit=280]
→ Read src/BeagleTerm.Frontend/src/lib/stores/environment.svelte.ts [limit=250]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=490, limit=45]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=830, limit=85]
✱ Grep "state-idle|state-executing|state-error|unread-badge|tab-close" in tests/playwright/tests/sidebar-interactions.spec.ts · 18 matches
✱ Grep "setWorker|workerId|exitCode|endTime" in src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte · 41 matches
✱ Grep "HandleConnectionDetach|connection:detach" in src/BeagleTerm/App/Handlers/ConnectionHandler.cs · 5 matches
✱ Grep "pendingPermission|respondPermission|permission|onDestroy" in src/BeagleTerm.Frontend/src/lib/components/AcpChat.svelte · 100 matches
✗ Read src/BeagleTerm.Frontend/src/lib/stores/auth-prompt.svelte.ts failed [limit=180]
Error: File not found: C:\Users\dev\work\beagle-term\src\BeagleTerm.Frontend\src\lib\stores\auth-prompt.svelte.ts
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read src/BeagleTerm.Frontend/src/lib/utils/goto-entries.ts [limit=230]
→ Read src/BeagleTerm.Frontend/src/lib/stores/interruptions.svelte.ts [limit=240]
→ Read src/BeagleTerm.Frontend/src/lib/stores/acp-chat-state.svelte.ts [limit=130]
→ Read tests/playwright/tests/sidebar-interactions.spec.ts [offset=220, limit=55]
✱ Grep "FindGitDirectory|GetEnvironment|gitRepo" in src/BeagleTerm.SessionServer · 11 matches
→ Read src/BeagleTerm/App/Handlers/ConnectionHandler.cs [offset=220, limit=30]
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=205, limit=90]
→ Read src/BeagleTerm.Frontend/src/lib/components/AcpChat.svelte [offset=650, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-overlay.svelte.ts [limit=130]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=105]
✱ Grep "authPromptStore|serverReplacePromptStore" in src/BeagleTerm.Frontend/src/lib/stores · 100 matches
→ Read tests/playwright/fixtures/index.ts [offset=143, limit=37]
→ Read src/BeagleTerm.Frontend/src/lib/stores/server-replace-prompt.svelte.ts [limit=85]
→ Read src/BeagleTerm.Frontend/src/lib/stores/auth-prompts.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=915, limit=30]
✱ Grep "AgentChatSlot|id:.*randomUUID" in src/BeagleTerm.Frontend/src/lib/stores · 16 matches
✱ Grep "auth:required|credential-required|auth:credential|prompt =|requestId" in src/BeagleTerm/App · 0 matches
V2 resolves several round-1 issues in the spec: the disconnect endpoint is correct, the key context is explicit, and Projects now requires authoritative repository data. Some “Done” claims remain incomplete, though: the node model cannot yet supply completed command rows, credentials lack the host key needed for deduplication, and per-desktop derivations alone won’t isolate updates from the current whole-record stores.
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-widths-light.png
SCORE: 7/10

## 1. Verdict

V2 is a substantial improvement, and several round-1 fixes are genuine: the host-disconnect endpoint is correct, repository discovery is now a prerequisite, keyboard routing has its own context, and the rollout is more coherent. However, `CHANGES-v2.md` marks several contracts “Done” that remain incomplete: completed-command coverage, persistent Inbox generations, snooze integration, credential-to-host identity, and reactive isolation. I would approve the direction, but would require the corrections below before treating this as an implementation-ready design. This review used all six round-1 reviews, the research, spec, HTML, supplied renders, current sidebar, relevant rules, and supporting source; no files were changed or tests run.

## 2. MUST-FIX to reach 9/10

1. **Complete the canonical data model for the items the design actually displays. — §§2.3, 3.1, 3.7, 6.2**

   The new terminal variant addresses round 1’s missing inline PTYs, but its snapshot source enumerates **live** terminals. `desktop.svelte.ts:513–514` explicitly excludes executions with `endTime`, while the Inbox must retain completed PTYs and ordinary PowerShell commands lasting at least five seconds. There is no ordinary command-turn variant or completed-execution input. Similarly, widget panels establish project membership in §6 but have no node variant or snapshot source.

   **Change:** Define a lightweight execution-header projection covering live and ended command turns, with owner, execution identity, launch binding, end time, exit outcome, and activation target. Enumerate panels as project bindings or nodes explicitly. Preserve task-worker deduplication across both live and completed execution projections. Explain how restored tasks whose persisted `workerId` no longer resolves remain **unknown**, rather than becoming successful or disappearing.

2. **Specify persistent return generations and restoration-safe pruning. — §§2.4, 3.1–3.3, 3.6**

   The spec mentions `rail-marks` as the owner of `returnedAt`, but the file/ownership inventory does not define it, and the persisted marks contain no return generation. Chat completion is detected from a frontend `isProcessing` transition; that transition cannot reconstruct a completion that happened while the GUI was absent. Meanwhile, node keys use slot identity in one place and journal-session identity in another; slots are minted with `crypto.randomUUID()` in `desktop-overlay.svelte.ts`.

   “Pruned when keys disappear” is also unsafe during bootstrap, reconnect, and desktop detachment. Those are periods of incomplete observation, not proof that the underlying object was deleted.

   **Change:** Define one canonical thread identity, its pre-bind-to-bound migration, and a return generation used by seen/settled marks. Specify how returns are reconstructed after reload, or explicitly limit that promise. Defer pruning until authoritative restoration completes, distinguish unavailable from deleted, and give the 500-entry cap an eviction policy that does not silently discard active snoozes or acknowledgements. Test settled → reload → restore and detach → reattach.

3. **Finish the snooze contract with the existing attention reporters. — §§3.3, 3.6, 3.8**

   `attentionStore.clear()` removes pending and lit state; it does not install a suppression policy. `AiChat.svelte:220` uses a component-lifetime random attention source, and its effect at lines 239–269 can request attention again. The spec’s thread/request keys currently have no reliable mapping to that source. Conversely, after clearing it, expiry needs to restore escalation even if no provider state changes.

   There is also a contradiction between “Needs you contains `isBlocked` items” and snoozed blocked items moving to Snoozed: the pulse and widened shortcut need an explicit eligibility rule.

   **Change:** Add a reporter-facing, request-generation-aware suppression contract to `attentionStore`, with stable source identity shared by the session and Inbox. Define separate predicates for **blocked** and **currently eligible for triage/escalation**. Specify expiry, new-request wake, failure wake, remount behavior, and pulse/shortcut inclusion. Test tab badge, OS escalation, and expiry with the Inbox unmounted.

4. **Add the missing credential-to-host contract to the backend work list. — §§3.1, 4.2, 11**

   “One host, one card” cannot currently be implemented reliably for credentials. `CredentialPrompt` in `auth-prompts.svelte.ts:16–19` contains only `requestId` and human-readable `prompt`; its handler retains only those fields. It has no `connectionKey`, unlike replacement questions. The store also holds only one credential, so simultaneous host requests overwrite one another.

   **Change:** Carry authoritative connection identity with credential requests and retain requests in a request-keyed queue. Include that work in §11 and Phase 2. Do not infer a host by parsing prompt text. Define the listing’s connection-key/URI/host-label association too: `hostDesktopsStore` currently operates by URI, and its attach/create APIs still require that URI after listings become keyed by connection key. Add a two-host credential/dedup test.

5. **Make the approval adapter preserve provider capabilities and actual request context. — §§2.4, 3.4, 9.3**

   Request-id validation and “Enter opens” are real improvements. But a shared `{text, detail}` prompt plus fixed Allow/Deny buttons does not yet describe what the providers can supply or how responses succeed.

   ACP currently retains `requestId`, `title`, and provider-defined `options` (`acp-chat-state.svelte.ts:27–33`). `AcpChat.svelte:660–690` discards other tool-call detail. A title is not necessarily the full command. Its response path is component-owned and uses provider `optionId`s, with later errors able to restore the prompt. The generic session currently has no equivalent durable action interface.

   **Change:** Define a typed prompt/action adapter that preserves provider option IDs, exposes only supported decisions, and supplies full context when available. When full context is unavailable, specify **Open**, rather than presenting a generic approval as fully informed. Name the session-lifetime owner of response execution, acknowledgement/error handling, and cleanup. Test replacement, remount, duplicate click, and late response failure for each supported provider.

6. **Turn the reactivity budget into a workable invalidation design. — §§2.3–2.5, 8, 9.3**

   Removing `now` from structural derivation resolves an important round-1 problem. A keyed `$derived` per desktop does **not**, by itself, resolve whole-store invalidation: `processActivity.apply()` replaces the entire `byProcess` record on every update (`process-activity.svelte.ts:80–91`), and other relevant stores replace whole maps/records too. Rebuilding all node objects within one desktop can also update every child’s `n` prop despite keyed `{#each}` blocks.

   The promised “headers only” scan is not the existing scan: `findDaemonProcessOwner` searches `e.outputs.some(...)`. Simply exposing that scan introduces output-array dependencies.

   **Change:** Specify per-ID reactive cells or identity-preserving selectors, stable unchanged node objects, and an indexed execution/daemon-process join. Give the overlay registry an explicit reactive membership mechanism and disposer; registering a getter over a plain map does not make map membership reactive. Test **derivation counts and scanned work**, as well as DOM updates, under activity updates and output streaming. Include the ordinary command-executing state, which cannot depend solely on the optional PTY classifier.

7. **Preserve uncertainty and daemon-wide notices in interruption nodes. — §§2.3–2.4, 3.1**

   V2 explicitly calls `unverified` “lost, unverified.” Source says the opposite: `interruptions.svelte.ts:28–31` states that the session may still be running, and `describeLostSession()` deliberately distinguishes unverified from lost. Moving it out of Needs you is a policy choice; declaring it lost is a false lifecycle assertion.

   Also, the casualty variant requires `sessionId`, but `daemon-stopped` is intentionally a daemon-wide notice with no session IDs.

   **Change:** Represent unverified as an unknown/disconnected state with Retry, retain its record, and reserve Lost for proven casualties. Add a daemon/host-notice representation for empty-session shutdown notices. Deduplicate interruption projections against their affected terminal/chat rows so one session does not become two independent Inbox items.

8. **Finish repository freshness and membership contracts. — §§6.1–6.3, 11**

   Making B1 mandatory and using `getSessionInfo()` are correct round-1 resolutions. However, caching `RepoIdentity` once by `(hostKey, path)` also caches mutable `branch`, `originUrl`, and repository existence. A branch switch, changed remote, removed worktree, or repository initialized at that path then leaves stale grouping.

   Strict lookup alone does not prevent contamination either: `environmentStore.setCwd()` currently copies existing Git fields, including from `latestInfo` when no session entry exists (`environment.svelte.ts:85–94`).

   **Change:** Separate immutable launch-location binding from refreshable repository metadata. Define invalidation, request-generation ordering, bounded cache lifetime, and atomic cwd/identity updates that clear stale identity on none/unknown. Specify URL normalization and host filesystem path comparison centrally. Test branch changes, linked worktrees, out-of-order replies, background `cd`, and identical paths on different hosts.

9. **Correct the remaining E2E parity and phase dependencies. — §§5.3, 9.1, 12**

   The selector inventory is much better, and the host-spec rewrite is appropriately explicit. But `.state-indicator` compatibility is still incomplete: `sidebar-interactions.spec.ts:239–252` requires a **visible idle indicator** and `state-idle` / `state-executing` classes. Keeping the class on an aggregate badge that disappears when quiet does not preserve that behavior. The unread test also requires `.unread-badge` to be absent on an active desktop; that differs from the new pane-specific unseen model.

   Phase 1a additionally calls the expanded all-kind node model an extraction, although the current sidebar does not implement that model. Phases 1b/1c use aggregation and state decisions whose shared predicate is deferred to Phase 2.

   **Change:** Explicitly preserve or migrate these behavioral assertions, not just selectors. Scope 1a to genuine extraction; establish shared state/activation contracts before their first consumer. Specify valid parent/child ownership for the grouped trees—the round-1 objection to top-level `role=group` remains unresolved by simply repeating that structure. Require mounted keyboard/axe checks for the actual tree markup and run the existing multi-desktop compatibility suite at each navigation-changing phase.

## 3. Should-fix

- **Task destination:** `TaskPanel.showDiff()` currently displays only a file-count sentence (`TaskPanel.svelte:32–37`), not a diff viewer. The limited reuse decision is reasonable, but describe the actual destination and add a route to worker output or a real diff before claiming a complete review flow.
- **Stable ordering:** §4.1 ranks children by aggregate state, which can reshuffle them on activity changes. Specify stable membership/order while interacting, including what happens when an item crosses the first-ten boundary.
- **Keyboard action targets:** Specify a current thread key for repeated `Ctrl+Alt+J`; the existing `nextNeedingInput()` only has a process cursor and cannot distinguish multiple blocked chats owned by the same process.
- **Prototype evidence:** The HTML demonstrates layout and some motion, not keyboard semantics, approval races, full request expansion, or five-second toast expiry. Its live Undo toast has no expiry timer, and reduced-motion handling does not cover every prototype transition. Label those as acceptance work rather than completed proof.
- **Contrast verification:** A unit test over theme values cannot fully validate composed browser styles. Keep the arithmetic test, but add browser-level assertions against actual mounted components and include custom-theme behavior.
- **Module inventory:** Assign an owner to return tracking and shared undo orchestration explicitly; avoid letting `rail-snapshot` become a new all-purpose state/action service.

## 4. What is already strong

- The component/store split respects `god-objects` and keeps new rail state out of `desktop.svelte.ts`.
- Sessions remains the default; host identity and recovery move closer to affected work.
- `connection:detach` is verified in `ConnectionHandler.cs:224–239`; attempts, stages, and failure reasons already exist in `connectionStore`.
- The plan now distinguishes seen, settled, answered, and destructive shutdown.
- Separate rail bindings, IME handling, store-owned timers, mutation-then-`flushSync()`, and multi-desktop wrong-target tests fit the repository.
- The supplied width/state renders are materially better implementation references than round 1.

## 5. Answers to the open questions

1. **Inbox marks:** Daemon-owned is the stronger destination; a deferred version is acceptable only with explicit scope, restoration-safe pruning, and protection against whole-blob writes from one window erasing another’s marks.
2. **Default snooze:** Use 30 minutes; “Until it asks again” should be explicit because terminals currently lack a reliable distinct-request generation.
3. **Command threshold:** Keep five seconds as a simple eligibility threshold, mark watched completions seen immediately, and avoid a second visibility-dependent rule determining whether an execution exists in the Inbox.
4. **Fork grouping:** Defer manual grouping; first make authoritative repository identity, URL normalization, and checkout-level separation dependable.

