
> plan · gpt-6.1-sol-fast

→ Read test-results/sidebar-design
→ Read C:/Users/dev/.agents/skills/ux-design/SKILL.md
→ Read C:/Users/dev/.agents/manuals/ux-design/ux-audit/SKILL.md
✱ Glob "test-results/sidebar-design/reviews/r1-*.md" 0 matches
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/reviews
→ Read .claude/rules
→ Read test-results/sidebar-design/mockup.html [limit=1800]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/mockup.html [offset=536, limit=350]
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read C:/Users/dev/.agents/manuals/ux-design/ux-heuristics/SKILL.md
→ Read .claude/rules/tmux-architecture.md
→ Read .claude/rules/single-source-of-truth.md
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md [limit=180]
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=300]
→ Read src/BeagleTerm.Frontend/src/lib/stores/host-desktops.svelte.ts [limit=220]
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts [limit=340]
✱ Grep "PageUp|PageDown|context|Ctrl\+Shift\+B" in src/BeagleTerm.Frontend/src/lib/stores/keybindings.svelte.ts · 100 matches
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-app-dark.png
SCORE: 8/10

## 1. Verdict

Version 2 is a substantial improvement: the three lenses answer clear questions, connection state now belongs beside affected work, and the quieter rows feel more polished and recognisably BeagleTerm. Several round-1 problems are genuinely resolved in the proposal and renders—especially navigation versus approval, readable recovery messages, explicit settle semantics, pinned projects, and preserving stored widths. However, “resolved” is overstated for task review, navigation stability, and accessibility; the Inbox also has unresolved coverage and retention rules that could make “nothing needs you” misleading. I would advance this design, but these gaps keep it below a proud-to-ship 9.

## 2. MUST-FIX to reach 9/10

1. **Complete the task-review journey—the existing Diff button does not display a diff.**  
   **Sections: §3.7, §12; CHANGES-v2 task-flow resolution.**  
   `TaskPanel.svelte:32–38` calls `taskStore.diff()` but only displays “n file(s) differ from base.” It provides neither a changed-file view nor patches, and the proposed reveal API only brings that incomplete destination into view. Consequently, Inbox → task → Diff → informed decision is still broken. Specify a concrete destination for inspecting changed files and actual patches, plus a way to reach worker output and continue the task. Reusing existing surfaces is fine; a new review screen is unnecessary. Keep **Settle**, **continue work**, and **Finish—remove the worktree** visibly distinct.

2. **Make the Inbox’s coverage limitation visible where users trust its count and empty state.**  
   **Sections: §2.3, §3.1, §3.8, §4.3.**  
   The limitation is honestly documented, but “everywhere,” “3 need you,” and especially “Nothing needs you” imply broader coverage than the design supplies: detached desktops’ agents and tasks are absent. Closing a desktop keeps its work running while removing its threads from this triage view. “Reattach to see its agents” on a buried desktop row is insufficient. Add persistent scope copy such as **“Across desktops open here”**, and, when applicable, **“3 closed desktops aren’t monitored · View”** beside the empty state or footer. Do not present unknown coverage as Inbox zero across all work.

3. **Define durable Inbox entries separately from live navigation nodes.**  
   **Sections: §2.3, §3.1–3.3, §3.6.**  
   The snapshot supplies *live* inline terminals, but Came back must retain completed executions until settled. The specification does not establish what retains those entries after they leave the live scan, or how their return generation survives reload: marks persist, while `returnedAt` is derived from transitions and the marks are “pruned when keys disappear.” This risks completed work disappearing, settled work returning, or a temporary disconnect erasing snooze/read state. Specify retained entry identity, completion generation, reload reconstruction, and pruning only after verified retirement. Include journeys for **finish → reload**, **settle → reload**, and **disconnect → reconnect** with the same visible outcome.

4. **Finish the keyboard and screen-reader pattern instead of declaring it complete.**  
   **Sections: §3.4, §5.1–5.3, §7.7.**  
   There are still conflicting or missing interactions:
   - §3.4 says Space opens a card; §5.1 says it expands request text.
   - “No bare-letter commands” conflicts with `/` opening the filter.
   - The lens tablist lacks its own arrow-key and focus-entry behavior.
   - The tree contract does not show the checkout level used by Projects, and repeats the round-1 concern about labelled top-level groups without resolving their ownership structure.
   - Inbox arrow navigation over ordinary list items needs an explicit focus model and a clear boundary where native button keys take over.

   Publish one consistent interaction contract, including expanded text, checkout groups, collapsed-rail activation, and focus restoration after opening a destination. Preserve the planned NVDA script, but demonstrate these interactions in the prototype; its current roles and handlers do not substantiate the accessibility completion claim.

5. **Remove the remaining activity-driven reshuffling and specify focus recovery beyond Inbox.**  
   **Sections: §2.5, §3.5, §4.1, §6.2.**  
   “First 10 by aggregate rank then position” lets a status change reorder children and push the row someone was targeting behind “+n more.” This contradicts the stability improvements claimed for round 1. Use stable child order; attention should change badges, not membership in the visible ten. Also define what happens when a focused shell changes project, a filter result disappears, or a desktop closes: preserve focus on the same object when possible, otherwise move to a predictable neighbour or parent. Pruning its focused key alone is not a focus-recovery policy.

6. **Keep the work’s distinguishing origin available in ambiguous projects and consequential cards.**  
   **Sections: §3.4, §6.3, §7.4, §7.7.**  
   Two checkouts on the same host and branch can both read “devbox · main”; two different repositories can share the same displayed name. Likewise, Came-back rows omit host/repository context, and the approval mockup’s where-line does not exercise the required remote-host case. Specify conditional disambiguation using checkout path and repository owner/namespace, with complete accessible names. Show same-name repositories, same-host/same-branch checkouts, and a mixed-host desktop in the mockup. At narrow widths, retain that distinction through wrapping or an accessible details action rather than relying on adjacency or hover alone.

7. **Specify failure, expiry, and empty states for the new flows before relegating them to “polish.”**  
   **Sections: §3.3–3.4, §4.2–4.3, §5.2, §6.3, §12.**  
   Approval submission has useful pending/error states, but other important paths remain unspecified: expired replace-server questions, failed reattachment, failed pinned-project launch, repository lookup failure, and zero filter matches. Preserve the current sidebar’s explicit **loading desktops / could not load / Retry** distinction. Add corresponding recovery copy and focus behavior for the new paths. A deadline-bound replacement question must not offer a snooze that silently outlives its answer window; show expiry and the resulting available action explicitly.

## 3. Should-fix

- **Make Settle discoverable without hovering.** The normal Came-back rows hide the principal action that makes this an emptiable inbox. Reveal it on keyboard focus too, and provide a short first-use explanation: “Settle removes this from Inbox; work stays available.”
- **Reduce the strongest source of Inbox noise.** A five-second command the user watched finish should not automatically become another obligation. Prefer background returns, with failures and explicit tracking handled separately.
- **Show snooze consistently across lenses.** Keep the underlying needs-input state visible, but add “Snoozed until…” to details/menu labels. Explicitly exclude snoozed requests from the pulse and its cycling order until they wake.
- **Give pinned projects an obvious creation path.** The empty Projects message explains why the list is empty but offers little help getting started. Link to New desktop/connection or explain how to pin a discovered repository.
- **Make the collapsed peek hoverable and persistent while inspected.** Dismissing on “leaving” must mean leaving the trigger *and* peek, not merely crossing between them.
- **Clarify click targets on expanded parent rows.** The chevron should expand; the name should activate. Make that separation evident and consistent across Sessions and Projects.

## 4. What is already strong

- **The host IA is genuinely better:** identity on work, incidents beside affected desktops, inventory in a compact connection popover.
- **Approval handling is much safer:** explicit buttons, full request text, request-bound actions, equal-weight denial, and pending/error feedback.
- **Seen, settled, and answered are now meaningfully different.** That resolves a central round-1 lifecycle problem.
- **Projects have credible foundations:** verified identity, worktree support, launch-bound membership, per-checkout branches, and persistent pins.
- **The renders substantiate important improvements:** real widths, wrapping recovery text, enlarged fonts, short-window composition, quieter healthy states, and distinct focus/selection/attention treatments.

## 5. Answers to the open questions

1. **Inbox marks ownership:** Prefer daemon-owned, per-user marks; two windows on the same work should agree on settle and snooze, while focus and scroll remain window-local.
2. **Default snooze:** Default to 30 minutes; “Until it asks again” can hide the very request preventing the agent from ever asking again.
3. **Command threshold:** Prefer commands that finish while unwatched; use five seconds as an eligibility filter, not the sole reason to create a triage obligation.
4. **Fork grouping:** Offer explicit manual grouping later; keep forks separate by default and retain repository identity within any merged group.

