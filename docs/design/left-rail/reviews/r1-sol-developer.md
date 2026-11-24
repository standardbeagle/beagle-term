I’ll check the proposal against the current stores, sidebar behavior, and frontend rules, then give a frontend-focused ship-readiness review.
The store split is a good starting point, but the spec overstates a few existing contracts. Inbox dedup lacks a shared source identity, repository detection misses Git worktrees, and the moved host controls will require E2E changes despite the promised selector compatibility.
SCORE: 6/10

## 1. Verdict

The direction is implementable and substantially better organized than the current sidebar, but the implementation plan is not yet reliable enough to ship. After reading the spec, mockup HTML, both renders, the sidebar, and the relevant stores and rules, I found material gaps in source identity, inline-terminal coverage, project membership, and connection semantics. The proposed component split is sound; the claim that most behavior can be assembled from existing data with only small additive gaps is too optimistic.

## 2. MUST-FIX to reach 9/10

1. **Include inline terminals in the canonical node model — §§3.1, 9.2.**  
   `Desktop.processes` does **not** enumerate every live terminal. Inline PTYs live in executions and runtime bindings; `desktop.svelte.ts:510–519` explicitly searches those separately when resolving a daemon process. The proposed `buildDesktopNodes` inputs omit this data, so the mockup’s `dotnet watch run` child and task workers cannot reliably appear or activate. Define a discriminated node identity covering desktop processes, inline executions, chats, tasks, and casualties, with explicit owner, host, activation, and lifecycle references. Supply a narrow snapshot API rather than adding another history scan to every renderer.

2. **Make Inbox identity and lifecycle real contracts — §§3.3, 9.2, 9.3.**  
   The proposed dedup join is not available today:
   - `attention.svelte.ts`’s pending entries retain neither `since` nor `origin`.
   - `logged` prevents an extra notification; it is not a stored dedup marker.
   - `AiChat.svelte.ts:220` creates a component-lifetime random attention source, and its request at lines 261–265 supplies no chat origin.
   
   Introduce a stable source identity plus a distinct prompt/event generation, retained timestamp, and origin. Carry that identity into related notifications so answering a prompt cannot leave its unread `Blocked` notification masquerading as a current block. Make action registration survive the relevant component lifecycle, validate that the prompt is still current when invoked, and handle async pending/error states. Bump the reactive version on **every** pending mutation, including visit-based removal in `clearDesktop`, not just the three methods listed in G1.

3. **Separate host disconnection from session destruction — §§3.3, 4, 5.7, 9.4.**  
   `sessionManagerStore.disconnect(id)` sends `sm:disconnect`; `SmHandler.cs:407–440` forwards `sm.disconnect` and unregisters the manager. This is teardown, not a safe implementation of “Disconnected · sessions kept.” Specify host actions through the by-connection-key control path and define authoritative user-disconnect/cancel reasons. Also use `connectionStore`: it already holds attempt counts, bootstrap stages, failure reasons, and older-server notices. G3 should distinguish genuinely missing next-retry timing from data already present.

4. **Make authoritative project membership a Phase 2 requirement — §§3.2, 9.4.**  
   G2 is more than returning a discarded parent path. `PsRpcHandler.FindGitDirectory` only recognizes a `.git` **directory**, so it misses ordinary linked worktrees—the central case for this app’s tasks. Require daemon-owned repository discovery that handles worktrees, returns an unambiguous root identity, and distinguishes unknown metadata from “not a repository.” G4 cannot remain optional: `environmentStore.setCwd()` preserves old Git fields while changing cwd, and refreshes are tied to connect/activation paths rather than a guaranteed background cwd update. Use strictly scoped `getSessionInfo`, not `getInfo`’s global fallback, and define freshness/invalidation before grouping sessions.

5. **Specify project membership for independently bound work — §3.2.**  
   An agent or inline worker must not move projects simply because its owning PowerShell session subsequently runs `cd`. Tasks already carry a pinned target and worktree; the rail needs the corresponding launch/binding metadata for other independently running objects, or an explicit unknown classification. Define how task worktrees map to their main project, how worker rows avoid duplication, and how tasks/panels keep a project visible. “Closing the last session removes its row” currently contradicts tasks and panels establishing membership.

6. **Replace inferred task completion and nonexistent action APIs with an explicit task integration — §§3.2–3.3, 9.2.**  
   The store exports `start` and `startFromCwd`, not `taskStore.create`. More importantly, `Terminal.svelte.ts`’s component counterpart, `Terminal.svelte:754–759`, stores an **execution id** in `workerId`, not a daemon process or chat id. `tasks.svelte.ts` provides no worker-exit subscription, review-ready timestamp, or dismissed-review generation; `TaskPanel` has no task-selection contract. Define execution-to-worker resolution, status refresh on completion, a targeted Review navigation request, and acknowledgement semantics. Do not equate absence of a live worker with successful completion.

7. **Correct the selector compatibility promise — §§9.5–9.7.**  
   Keeping the listed classes is insufficient. Existing tests use `nav.sidebar`, `.card.active`, `.tab-name`, `.tab-rename-input`, `.collapse-btn`, `.resize-handle`, `.state-indicator`, `.unread-badge`, `.host-item`, and `host-status`. `host-desktops.spec.ts:42–46` explicitly clicks “New desktop on…” **inside the host section**; moving that action necessarily changes the test. `sidebar-interactions.spec.ts:156–167` also pins the old 200px width. Inventory selector **and interaction** contracts, preserve stable hooks where appropriate, and explicitly migrate tests for intentional changes. Replace “all existing specs unchanged” with a precise parity matrix.

8. **Define rune wiring, invalidation boundaries, and UI-state lifetime — §9.2.**  
   Pure builders are useful, but passing `now` through a complete node graph risks rebuilding nodes and project groupings every second. Specify structural derivations separately from time-dependent labels/state, keyed rows, indexed joins, and no traversal of transcript/output contents for routine updates. A plain `Set` mutated with `.add()` is not a reactive expansion store; use replacement assignment or `SvelteSet`. `overlayManager` is context-provided and its map is plain, so explain how the rail adapter observes membership changes and supplies the module-level Inbox store without circular imports. Retain focused node, project expansion, and lens scroll state across lens unmounts, with bounded cleanup for removed objects.

9. **Finish the interaction contract before calling Phase 1 shippable — §§2.3, 7, 9.6–9.7.**  
   The existing tree bindings map both Enter and Space to `tree:activate`, while this spec gives them different meanings. Type-ahead also conflicts with inherited single-letter tree commands such as `I`. Define routing during rename, menus, inline actions, and IME composition; focus recovery when an item disappears or moves; and actual tabpanel ownership. Phase 1 introduces a new tree, so its complete keyboard behavior cannot wait for Phase 4. Add multi-desktop tests for two simultaneous prompts, background completion, wrong-target prevention, switch-away-and-back state retention, and action rejection/expiry—not just one background source.

10. **Resolve the state and retention contradictions — §§3.1, 4.2, 5.2, 9.6.**  
    `resolveActivityState` deliberately gives disconnected precedence over blocked; §5.2 introduces another ordering while claiming the existing vocabulary. A parent may prioritize a **reachable** question on one child over another child’s outage, but a stale prompt on a disconnected child must not become actionable “needs-input.” State that distinction explicitly and share the aggregate policy with other consumers where applicable. Likewise, `hostDesktopsStore` retains listings on failed refresh but `refreshConnected()` prunes hosts no longer connected; replacing unreachable listings with one explanatory row does not preserve known desktop rows. Specify cached-known rows versus never-loaded hosts, their disabled actions, and reconnection behavior.

## 3. Should-fix

- **Snooze needs more than a guard in `light()`.** It must remove already-lit escalation, settle OS attention when appropriate, and re-escalate on expiry even while Inbox is unmounted. Use a store-owned deadline mechanism; a visible-age clock is not a correctness scheduler.
- **Separate pending replacement questions from older-server notices.** The former uses a live `requestId` and deadline; the latter uses `connectionStore.replaceOlderServer(connectionKey)`. They cannot share the same answer/expiry lifecycle.
- **Narrow Phase 1 to coherent parity work, then prioritize basic Inbox.** Shell, tree navigation, Parked, connection controls, and full context-menu parity are already substantial behavioral changes. Put the minimal triage slice before optional project grouping modes and drag sugar.
- **Make the renders exercise the specification.** `mockup.html` uses 276px rather than 264px and `.body { overflow:hidden }`; the Inbox render visibly clips actions. Render actual scrolling, 208px and 264px widths, enlarged UI fonts, and keyboard-focused actions. These are acceptance fixtures, not just presentation variants.
- **Unify the theme implementation.** The spec derives attention from `--accent-orange`, but the mockup uses `--obj-process`; the light mockup also differs from the shipped theme in some copied tokens. Test actual composed colors, including dimmed metadata, active/attention washes, chips, and orb strokes—not only base token pairs.
- **Prefer cohesive modules over an arbitrary 200-line ceiling.** Keep presenters small, but do not split state ownership or action orchestration merely to satisfy a line count.
- **Keep `Ctrl+Alt+J`’s scope explicit.** Today it cycles terminal entries, not agent questions, credentials, and every Inbox kind. A shared predicate cannot make those navigation domains identical without changing the shortcut’s meaning.

## 4. What is already strong

- Sessions as the default preserves the app’s primary navigation model.
- Parked and the closed-by-default connection popover directly address the awkward host inventory.
- Reporter-owned actions, pure derivations, rune-based UI state, and reuse of existing activity helpers fit the codebase.
- The spec correctly emphasizes correlated preference loading, retained failure records, shared clocks, cleanup, and multi-desktop E2E coverage.
- Both renders provide a coherent row vocabulary that can be implemented incrementally.

## 5. Answers to the seven open questions

1. **Task inbox:** Confirm whether this means agent work intake or attention triage before implementation; the current plan supports the latter and lacks the former’s task lifecycle.
2. **Notification drawer:** Keep it as the historical log, with Inbox as a projection sharing identity, navigation, and acknowledgement contracts.
3. **Pinned projects:** Derived-only is appropriate for v1; retain projects supported by task/panel bindings, and add pinning later through durable layout ownership.
4. **Key bindings:** `Ctrl+Alt+0/1/2/3` have no exact collision in the current default table; verify terminal dispatch and AltGr behavior before assigning them globally.
5. **Attention foreground token:** Use a real semantic theme slot, or an established theme-system contrast mechanism; arbitrary custom theme IDs cannot be classified by `data-theme === light/dark`.
6. **Snooze persistence:** Session-only is acceptable for v1 if reload reset is explicit and expiry works independently of mounted lenses.
7. **Width:** A 264px fresh-install default is reasonable; preserve the existing 180px minimum until the actual narrow-width component proves that raising it is necessary.

