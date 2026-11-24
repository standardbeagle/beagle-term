
> plan · gpt-6.1-sol-fast

→ Read test-results/sidebar-design
→ Read C:/Users/dev/.agents/skills/ux-developer/SKILL.md
→ Read test-results/sidebar-design/reviews
→ Read C:/Users/dev/.agents/manuals/ux-developer/ux-review/SKILL.md
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/SPEC.md [offset=500, limit=1000]
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/SPEC.md [offset=1011, limit=300]
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/tmux-architecture.md
→ Read .claude/rules/single-source-of-truth.md
→ Read test-results/sidebar-design/mockup.html [limit=220]
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup.html [offset=221, limit=330]
→ Read test-results/sidebar-design/mockup.html [offset=551, limit=230]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=390]
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts [limit=300]
→ Read src/BeagleTerm.Frontend/src/lib/stores/live-shelf.svelte.ts [limit=200]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=180]
✱ Grep "taskStore.restore|taskStore.bindSession|observeVisibility" in src/BeagleTerm.Frontend/src · 11 matches
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=550, limit=65]
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=150, limit=55]
SCORE: 8/10

## 1. Verdict

V4 is close: the three lenses now form a coherent navigation system, the host inventory has a sensible home, and the polish supports comprehension rather than competing with terminal work. The previous UX fixes are substantially real—task review now compares against the base, modal presentation has an explicit policy, scope information is outside the scroller, and destructive keys cannot fall through onto unrelated work. Two remaining gaps prevent a proud-to-ship 9: restored tasks can lose their host identity, and “watched” can still mean that an unreadable fragment of a block intersected the viewport.

*Reviewed the full spec, HTML, all twelve supplied renders, all three review rounds, changelogs, research, current sidebar, relevant rules, and supporting source. Keyboard/NVDA behavior remains specified acceptance work, not verified behavior.*

## 2. MUST-FIX to reach 9/10

1. **Make task review return to the same host after reload or reattachment. — §§3.8, 6.2, 8, 9.3**

   The review destination is finally correct, but its binding guarantee rests on an inaccurate source claim. §3.8 says the task store already resolves the persisted owner at restore. In fact:
   - `tasks.svelte.ts:136–149` persists `ownerProcessId: undefined` and no host identity in the task payload.
   - `desktop-restore.ts:579–582` resolves an ownerless task against the desktop’s first process with a session manager.

   On a mixed-host desktop, a task can therefore reopen against another host—or become unavailable despite its actual host being connected. This compromises both **Review changes** and project grouping.

   **Change:** require a durable task-to-owner/host binding, preserved at creation and resolved on restore. Legacy tasks whose host cannot be established must show **“Task host unknown”** with an explicit recovery choice, rather than using whichever session appears first. Extend acceptance to **two tasks on different hosts within one desktop → reload → review each task’s own patches**, plus reattachment and an unavailable original owner. The base-comparison portion of the earlier task-review must-fix is resolved; the restored-host portion is not.

2. **Define “watched” around readable completion evidence, not any intersection of the execution block. — §3.1**

   Naming `paneObservation` and treating unknown as unwatched are important fixes. However, the proposed terminal visibility input comes from `live-shelf.svelte.ts`, whose observer uses `threshold: 0` and records `entry.isIntersecting` (`:32–33`, `:52`). A sliver of a large execution block can intersect while its latest output and completion status remain outside the pane.

   Suppressing the return in that case breaks the promise **“You watched it end”**, particularly for failures. Recent keyboard activity elsewhere in the window does not establish that the result was readable.

   **Change:** specify a completion/status visibility target for terminals and an equivalent current-turn result target for chats. Require that meaningful result evidence be visible in the uncovered pane; otherwise create the return. Avoid a percentage-of-whole-block threshold, which behaves poorly for very tall output. Add cases for **a one-pixel intersection, only the command header visible, and output visible while the completion marker is below the viewport**.

## 3. Should-fix

- **Finish the Projects parent-row interaction contract. — §§3.8, 5.1, 6.3**  
  “Enter opens” does not define what opening a repository or checkout means. Specify click/Enter behavior for project groups, checkout groups, and pinned projects without sessions. Also define how **New task…** chooses its host and checkout when the project spans several; the current wording assumes “the project’s host” is singular.

- **Complete the origin-disambiguation proof promised in the previous review. — §§3.6, 6.3, 7.7**  
  The same-host/same-branch checkout example is now present, and approval cards name a host. The HTML still lacks the specified identical-title agents on different hosts and mixed-host desktop fixture. Add those examples at narrow widths, including the keyboard-accessible details presentation. This earlier fix is resolved in the written rule, but only partly demonstrated.

- **Specify task-review loading and error states. — §§3.8, 4.4**  
  Empty diff, no shared history, untracked files, and disconnected owner are covered. Add an initial loading state, failed diff retrieval with Retry, and a partial/truncated-result indication that remains visible while inspecting files. A failed request must not resemble “No changes since base.”

- **Give overflow summaries a severity-aware recovery path. — §3.7**  
  “37 more ended unwatched” preserves a count but conceals whether any failed. Show failure/loss counts separately and explain how **Open desktop** locates those results. The summary should remain useful for triage, not merely acknowledge that detail was omitted.

- **Treat the two-minute presence threshold as a provisional heuristic. — §3.1**  
  Someone can read output for several minutes without touching the keyboard. Conservative extra returns are preferable to missed results, but avoid presenting inactivity as proof of absence.

## 4. What is already strong

- **The host IA genuinely fixes the original complaint:** tags identify work, incident rows explain trouble, and the footer popover holds connection inventory.
- **The earlier task-review scope error is corrected:** `git:diffSinceBase` does compare the working tree against the merge-base, so committed work remains reviewable.
- **The modal collision is resolved at the design-contract level:** one presentation owner, credential priority, replacement hand-off, expiry, and focus return are explicit.
- **The scope warning is genuinely fixed:** `railEl()` places it outside the scrolling panel, and the renders show an appropriately quiet footer treatment.
- **The keyboard targeting rules are substantially safer:** focused-object actions, protected native editing, destination focus, and a return shortcut.
- **Inbox semantics are disciplined:** seen, settled, snoozed, and answered mean different things; blocked work cannot be settled.
- **The visual refinements are visible:** intact flags, full-width narrow request wells, an unclipped unseen dot, stronger title hierarchy, and separate selection/attention/focus treatments. The supplied working-orb frames also resolve the earlier visible misalignment.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS`:** Keep two minutes as a provisional conservative default; validate it with real reading workflows before adding another setting.
2. **Reconnect sequencing:** Accept one host-level recovery followed by serialized straggler recovery, provided the two-desktops-one-host test proves both sessions usable and repeated clicks remain idempotent.
3. **Preference records versus dedicated table:** B8 is acceptable for the scoped first release; revisit authoritative conflict handling with B5, especially settle-versus-snooze changes to the same work.
4. **Credential “Decide later”:** No—keep credentials in one modal; make Cancel’s consequence clear, and preserve a visible route to retry the connection.

