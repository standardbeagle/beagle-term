
> plan · gpt-6.1-sol-fast

I’ll review v5 against the earlier must-fixes and the current app, focusing on navigation, recovery flows, and accessibility.
✱ Glob "test-results/sidebar-design/**/*.md" 0 matches
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read test-results/sidebar-design/SPEC.md
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/SPEC.md [offset=473, limit=430]
→ Read test-results/sidebar-design/SPEC.md [offset=903, limit=450]
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read .claude/rules/tmux-architecture.md
→ Read test-results/sidebar-design/mockup.html [limit=260]
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/no-dom-state.md
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts
→ Read test-results/sidebar-design/mockup.html [offset=261, limit=290]
→ Read test-results/sidebar-design/mockup.html [offset=551, limit=260]
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=145, limit=95]
→ Read src/BeagleTerm.Frontend/src/lib/stores/live-shelf.svelte.ts [limit=100]
→ Read src/BeagleTerm.Frontend/src/lib/components/ExecutionBlock.svelte [offset=185, limit=90]
→ Read src/BeagleTerm.Frontend/src/lib/components/ConfirmReplaceServerDialog.svelte [limit=140]
→ Read src/BeagleTerm.Frontend/src/lib/utils/focus-trap.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=560, limit=45]
✱ Grep "ParseDiffOutput|truncated|Truncated|Max.*Diff|Max.*Output|DiffSinceBase" in src/BeagleTerm.Services/Git · 19 matches
V5 addresses both round-4 UX blockers in the design: tasks now have an explicit owner/host binding and legacy recovery flow, and “watched” requires readable completion evidence. I found two remaining gaps: keyboard users cannot launch an empty pinned project under the stated tree rules, and task review describes a truncated diff without a way to reach the omitted files.
→ Read .claude/rules/single-source-of-truth.md
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=310, limit=65]
→ Read src/BeagleTerm.SessionServer/Capabilities/GitRpcHandler.cs [offset=240, limit=55]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=135]
SCORE: 8/10

## 1. Verdict

V5 resolves the two round-4 UX blockers at the design-contract level: task ownership now has a durable host binding and an explicit legacy recovery flow, and “watched” requires readable completion evidence rather than a fragment of an intersecting block. The three lenses are coherent, the host inventory has a sensible home, and the restrained visual polish answers the original brief. Two remaining gaps keep this below a proud-to-ship 9: an empty pinned project has no keyboard-accessible launch action under the specified tree rules, and task review promises partial/error handling that its proposed data source cannot currently support truthfully.

*Reviewed the full v5 spec and HTML, all twelve renders, all four review rounds, changelogs, research, current sidebar, relevant rules, and supporting source. No files were modified; keyboard and screen-reader behavior remains specified acceptance work, not verified behavior.*

## 2. MUST-FIX to reach 9/10

1. **Make empty pinned projects launchable by keyboard and screen reader. — §§5.1, 5.3, 6.3**

   The parent-row table explicitly says that a pinned project without sessions does **nothing** on row activation, its visible **New session** control starts work, and its menu offers only **Unpin**. However, §5.3 makes tree-row controls non-focusable, `aria-hidden` spans. Consequently, the action that makes pinning useful is available to pointer users but absent from the keyboard and accessibility model.

   **Change:** make `Enter` on an empty pinned project start **New session here**, and expose the same named action in its row menu. Its accessible name should identify the project, host, and path and explain the activation. Keep the visible pointer control as an equivalent shortcut.

   **Acceptance:** pin a project → close its last session → navigate to it using only the keyboard → start a session on the recorded host/path; repeat with the host unavailable and verify an accessible recovery action.

2. **Complete the task-review contract for omitted files and genuine read failures. — §§3.8, 9.3, 11–12**

   The committed-work review fix is real: `taskStore.diff()` calls `git:diffSinceBase`, and `GitStatusService.GetDiffSinceBase()` compares the working tree against the merge-base. The new partial/error states are not yet supported as described:

   - **“Showing 40 of 212 files” has no authoritative total.** The service parses a byte-capped patch stream; `Stats.FilesChanged` is the number of file sections actually parsed (`GitStatusService.cs:318–360`).
   - **Loading patches by path cannot recover undiscovered files.** If the stream ended before later file headers, those files are absent from the selectable list. The spec supplies no action to reach them.
   - **`mergeBase: null` does not prove “no shared history.”** `GetDiffSinceBase()` also returns null when Git fails, including failure of the diff operation; `GitRpcHandler.cs:266–272` turns those outcomes into the same null reply. A failed read can therefore receive a definitive but false explanation.

   **Change:** give task review a complete changed-path inventory, with bounded paging if needed, and fetch patches independently for selected paths. Distinguish **no shared history** from **couldn’t read changes**, and distinguish an incomplete patch from an incomplete file inventory. Show totals only when supplied authoritatively; add the required backend work to the phase dependencies.

   **Acceptance:** a task whose patch exceeds the capture cap must still let the user find and inspect a file beyond that cap; an individual oversized patch stays explicitly partial; a failed Git operation offers Retry rather than claiming unrelated history.

## 3. Should-fix

- **Make New task discoverable where project-oriented users arrive. — §§3.8, 6.3**  
  A checkout menu is the correct scope, but the renders do not demonstrate that entry point or the multi-checkout chooser. Show the actual menu and chooser, including host/path identity and the disconnected state. A disabled “connect devbox first” item should offer an adjacent route to connect.

- **Resolve task-review focus wording. — §3.8**  
  “Heading focused for a screen reader” and “keyboard focus on the file list” describe two initial focus destinations. Put focus on the file list, associate it with the heading, and announce the task/base/host context once. Specify where focus lands when loading fails or the list is empty.

- **Keep unresolved restoration visibly separate from active work. — §§2.2, 3.7**  
  Retaining an unresolved working mark is correct. Placing “can’t verify” under the folded **Working** section nevertheless risks suggesting verified activity. Give the section summary an explicit unknown count, such as “Working 4 · 1 can’t verify,” with a direct retry path.

- **Finish the keyboard-table cleanup. — §5.1**  
  The Inbox arrow-key row still describes scrolling an overflowing request well, although v5 expressly removes that behavior. Remove the obsolete instruction so implementers have one contract.

- **Preserve the lower-priority integration checks. — §§7, 12**  
  Both themes are convincingly composed, but the whole-app view remains schematic and the tall width sheets are stronger layout evidence than interaction evidence. Keep the real-terminal/populated-dock check and keyboard/NVDA journey as release gates.

## 4. What is already strong

- **The host IA genuinely solves the original complaint:** identity stays on work, incidents explain affected desktops, and inventory lives in the connection popover.
- **The round-4 task-binding fix is substantive:** T0 removes the first-session fallback, persists owner/host identity, handles owner loss, and provides “Task host unknown” recovery. The inspected source confirms why that fix is necessary.
- **The watched-result correction addresses the actual failure mode:** outcome/end targets, uncovered-pane checks, conservative unknown handling, and the tall-block result line replace the unsuitable `live-shelf` intersection rule.
- **The modal refinements are coherent:** one answer surface, status-only cards behind dialogs, `Esc` meaning Decide later, explicit expiry, and focus return.
- **Inbox semantics remain disciplined:** seen, settled, snoozed, answered, and destructive shutdown are different acts; blocked work cannot be settled.
- **The visual evidence supports the improvements:** long request tokens wrap visibly, same-title agents retain distinguishing hosts, narrow layouts provide details, and selection, attention, and focus remain separate.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds provisional and internal; validate with long reading/tailing sessions before introducing settings.
2. **Reconnect sequencing:** Accept the preferred-manager-first approach if the two-desktop test proves both sessions usable and host-level feedback remains pending until recovery is actually complete.
3. **Tall-block result line:** Yes—ship it; completion belongs where someone tailing output is looking, and it prevents unnecessary Inbox work.
4. **B10 file status:** Worth doing: authoritative added/deleted/renamed/binary labels materially improve task-review scanning, but complete file access and truthful error states take precedence.

