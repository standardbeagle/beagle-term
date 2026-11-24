
> plan · gpt-6.1-sol-fast

→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/SPEC.md [offset=467, limit=360]
→ Read test-results/sidebar-design/SPEC.md [offset=827, limit=400]
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read test-results/sidebar-design/SPEC.md [offset=1227]
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Skill "agnt"
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/mockup.html [limit=260]
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read .claude/rules/tmux-architecture.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/single-source-of-truth.md
→ Read test-results/sidebar-design/mockup.html [offset=261, limit=300]
→ Read test-results/sidebar-design/mockup.html [offset=561, limit=300]
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=150, limit=95]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=400]
→ Read src/BeagleTerm.SessionServer/Capabilities/GitRpcHandler.cs [offset=240, limit=60]
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=480, limit=90]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=150]
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [limit=130]
→ Read src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1160, limit=145]
✱ Grep "sm:exec:complete|sm:complete" in src/BeagleTerm/App/Handlers · 5 matches
✱ Grep "sm.complete|sm:exec:complete" in src/BeagleTerm.SessionServer/SmRpcHandler.cs · 13 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=460, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte [offset=1100, limit=55]
→ Read src/BeagleTerm/App/Handlers/SmHandler.cs [offset=35, limit=35]
→ Read src/BeagleTerm/App/Handlers/SmHandler.cs [offset=155, limit=45]
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts [offset=80, limit=115]
→ Read src/BeagleTerm.SessionServer/SmRpcHandler.cs [offset=870, limit=55]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=565, limit=35]
SCORE: 8/10

## 1. Verdict

V6 resolves both round-5 UX blockers in the design: empty pinned projects now have a keyboard-accessible launch action, and task review has a complete path inventory with distinct failure and partial-patch states. The three lenses, contextual host recovery, and restrained polish now answer the original brief convincingly. One claimed fix remains incomplete: backgrounded commands are wired to the wrong completion message, so finished work can remain labelled Working and never return for review.

*Reviewed the full spec, HTML, all five earlier review rounds, changelogs, research, supplied renders, current sidebar, relevant rules, and supporting source. No files were modified. Keyboard/NVDA behavior remains implementation acceptance work.*

## 2. MUST-FIX to reach 9/10

1. **Make backgrounded work actually return when it finishes. — §§2.5, 3.7, 9.3, 12**

   This is a user-facing lifecycle problem: backgrounding a command means “let this continue while I do something else.” The Inbox must subsequently report its real outcome.

   V6 correctly separates backgrounding from completion, but specifies the completion hook on **`sm:exec:complete`**. The source distinguishes two messages:

   - Ordinary commands finish through daemon `sm.complete` (`SmRpcHandler.cs:898–907`), forwarded as **`sm:complete`** (`SmHandler.cs:51`).
   - **`sm:exec:complete`** is the special GUI completion for `clear`/`cls` (`SmHandler.cs:177–184`).
   - `markBackgrounded()` removes the execution route (`execution-actions.svelte.ts:487–499`). The ordinary **`sm:complete`** handler then encounters that missing route and holds the event before reaching its ending logic (`:1239–1250`).

   Consequently, adding the proposed hook only to `sm:exec:complete` does not resolve the earlier finding for a normal backgrounded command. Its retained turn can remain Working, with no failed or finished return.

   **Change:** specify that ordinary `sm:complete` finishes the tracked turn before presentation-route lookup, preserving the actual exit outcome and exactly-once return behavior. Keep the special clear-command path separate. Correct the lifecycle table, allowed completion callers, and phase acceptance accordingly.

   **Acceptance:** start a normal command lasting more than five seconds → background it → switch desktops → let it finish. Working must decrement and exactly one To-review row must appear with the correct outcome. Exercise success and non-zero exit through the real completion message, then reload and verify that neither produces a duplicate.

## 3. Should-fix

1. **Give the overflow summary a useful destination. — §3.7**

   Separately counting failures is an improvement, but “37 more ended unwatched · 4 failed · Open desktop” still does not explain how to locate those four failures. The shell’s `lastOutcome` is overwritten by subsequent commands, so it cannot reliably identify earlier overflowed failures.

   Have activation reveal the relevant transcript range or a filtered results view. At minimum, preserve enough location information to jump to an affected result rather than merely opening the desktop.

2. **Carry task creation through the disconnected-host detour. — §§3.8, 6.3**

   Replacing a disabled item with **Connect devbox to start a task** is the right improvement. However, the specified action connects and leaves the owner row focused; users must then rediscover New task in the menu.

   After connecting, continue into task creation on the chosen checkout, or show an explicit **Connected · New task…** next step. Also draw the multi-checkout chooser and disconnected menu state: the current Projects-menu specimen demonstrates neither.

3. **Make the Copy-command evidence match the claim. — §3.6; `CHANGES-v6.md` §6**

   The muted hanging continuation mark is clearer than `↵`, and exact copying is the right contract. However, the HTML contains no request-well `copy` handler; its `copy-ok` metric checks token text equality, not clipboard behavior. The Copy buttons are also static.

   Describe exact copying as specified but unverified, or demonstrate both native selection-copy and Copy command in the prototype. Keep the production acceptance for original text, real newlines, and exclusion of decorative marks.

4. **Show the remaining uncertainty states before implementation. — §§3.2, 3.7, 3.8**

   “Working 4 · 1 can’t verify” and its Retry action resolve the earlier wording concern, but remain undrawn. Add a compact specimen alongside task-review inventory failure and an oversized partial patch. These are important distinctions between “still working,” “finished,” and “we don’t know.”

5. **Retain the real-app accessibility and density gates. — §§5.3, 7, 9.3**

   The supplied artifacts establish the design direction; they do not establish native keyboard routing, screen-reader usability, or balance beside busy terminal and dock content. The existing keyboard/NVDA journey is appropriately concrete. Include the newly fixed empty pinned-project launch and task-review loading-to-list focus transition in that walkthrough.

## 4. What is already strong

- **The host IA solves the original complaint.** Work carries host identity, affected desktops carry recovery, and connection inventory lives in the footer popover.
- **The round-5 pinned-project fix is substantive.** §6.3 now gives Enter, the menu, accessible naming, connection progress, failure, and Retry one coherent contract.
- **The task-review data fix addresses the actual source limitation.** The current Git service conflates failed operations with missing merge-base and derives its file list from a capped patch. B10 explicitly replaces those limitations with paged inventory, per-path patches, authoritative totals, and typed outcomes.
- **“Watched” is materially better specified.** Separate chat clip roots match the inspected DOM, direct measurement avoids waiting for an observer callback, and long blocks gain a useful outcome footer.
- **Inbox semantics are disciplined.** Seen, settled, snoozed, answered, and shutting down remain distinct. A blocked item cannot be settled.
- **Earlier accessibility corrections hold in the written design.** Navigation never approves, destructive keys cannot target unrelated work, inputs retain editing behavior, and destination focus has a return path.
- **The polish supports comprehension.** Leading project chevrons clarify grouping behavior; neutral host tags, stronger parent names, shape-coded states, and separate focus/current/attention treatments reduce scanning effort.
- **The single-user simplification is appropriate.** Removing legacy task-host recovery respects the owner’s direction while retaining state when a live reattach cannot be verified.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds provisional, internal, and clock-injected; validate passive reading and tailing sessions before adding settings.
2. **Reconnect sequencing:** Accept caller-manager-first followed by serialized stragglers, provided the two-desktop test proves both sessions usable and host-level feedback stays pending until recovery is complete.

