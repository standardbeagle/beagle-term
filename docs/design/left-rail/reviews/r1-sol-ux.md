SCORE: 7/10

## 1. Verdict

The redesign is a substantial improvement: Inbox, Sessions, and Projects answer useful, distinct questions, and moving connection state onto affected work fixes the current sidebar’s weakest structural choice. I reviewed the spec, HTML, both renders, current sidebar, and supporting task, attention, notification, navigation, and host-listing code. However, the proposal is more resolved visually than behaviorally: task review lacks a complete flow, project navigation lacks stable destinations, and the keyboard model contains conflicts and consequential-action traps. I would advance this direction, but would not yet ship it.

## 2. MUST-FIX to reach 9/10

1. **Define a complete task-triage flow, rather than treating changed files as readiness.**  
   **Sections: §3.2, §3.3, §9.4, Q1.**  
   “Worker exited + dirty/untracked/unpushed” does not establish “ready for review”: it can mean failure, interruption, or unfinished work; conversely, committed and pushed work may still need review. Existing `TaskStatus` describes repository condition, not a review lifecycle, and `TaskPanel.svelte` currently offers Diff and Finish rather than a complete review destination. Define distinct task states and the journey from Inbox → named task → diff/output → next decision. Specify task-row activation, creation entry point, and what returns an item to the Inbox after dismissal. Resolve whether queued/unassigned work belongs in scope before approving the IA.

2. **Separate navigating an Inbox item from executing its decision.**  
   **Sections: §2.3, §3.3, §9.3.**  
   Enter on a card currently invokes its primary action—which could be Allow, Replace, or Take over—while clicking the card navigates. That is an unnecessarily hazardous inconsistency in a navigation sidebar. Make Enter on the card open its source or details; require explicit focus/click on a named decision button to execute it. Show the full request and relevant host/repository context before approval, with pending, success, and failure feedback. A three-line-clipped command is insufficient context for an Allow button.

3. **Make the Inbox’s resolution rules internally consistent and source-driven.**  
   **Sections: §3.3, §9.2.**  
   The table lets Blocked/Decide notifications leave when read and offers Dismiss, but the rules say Needs you cannot be dismissed and remains until answered. Existing `notificationStore.focusSource()` marks a notification read when navigating; using that directly would make “I looked” erase “I still owe an answer.” Define one explicit lifecycle per item type: actionable blocks clear on source resolution; historical notifications acknowledge separately; notification-only items without a known resolution signal must be identified accordingly. Also specify focus placement after an item resolves and how snoozed items reappear without stealing focus.

4. **Make Projects a dependable destination with truthful membership and branch information.**  
   **Sections: §3.2, §5.5, §9.4, Q3.**  
   Projects currently disappear when their last session closes, can move automatically with cwd, and may be misclassified until background environment data refreshes. That is a live grouping, but it is insufficient as the primary way to return to a project. Add a small explicit pinned/recent-project affordance with “Open session here”; require verified repository roots and freshness for launch, and distinguish “repository unknown” from “not in a repository.” Define how task workers in sibling worktrees group under their parent project. Show branch information per checkout/session, or “multiple branches”; the foreground-most session’s branch must not appear to describe the entire project.

5. **Preserve remembered remote work during host failure and clarify what Parked means.**  
   **Sections: §3.1, §4.2–4.3, §5.1.**  
   A single “Could not ask staging” row should supplement remembered desktops, not replace them. `host-desktops.svelte.ts` retains a previous listing after a failed request, but `refreshConnected()` removes listings for hosts no longer connected; the redesign needs an explicit retention rule to deliver its “rows stay” promise. Keep last-known desktop rows, label their status as unverified, and offer host recovery. Explain Parked as “desktops not open in this window,” distinguish detached from open elsewhere, and replace “processes still running” with “recorded processes” unless liveness was actually verified.

6. **Finish the keyboard and screen-reader interaction contract.**  
   **Sections: §2.3, §4.2, §7.**  
   Right Arrow cannot simultaneously enter a tree’s children and enter its inline connection-note buttons without a defined mode. Likewise, roving focus on ordinary list cards with “Right Arrow for actions” is a custom interaction users will not discover automatically. Choose a documented pattern: standard tree navigation plus an explicit action-menu entry, and ordinary Tab navigation through Inbox actions, or a properly specified composite alternative. Define focus versus current selection, named tab panels, keyboard-operable section collapse and resize, and return focus after removal/reordering. Resolve conflicts with existing tree bindings: Space currently activates, while `I` and `.` already perform actions and would compete with unrestricted type-ahead. Verify with keyboard-only use and a screen reader; axe alone cannot validate this.

7. **Prove readability and overflow at the specified widths, not just the presentation width.**  
   **Sections: §2.4, §5.4, §6.3, §7; mockup renders.**  
   The HTML uses a 276px rail rather than the proposed 264px default; even there, agent titles, recovery messages, and task names are heavily truncated. Its `.body { overflow:hidden }` also clips Inbox actions and Finished items, so the renders do not demonstrate the promised scroll behavior. Produce scrollable examples at 208px and 264px, increased font size, and short window height. Preserve meaningful titles and distinguishing host/path information before decorative indicators; allow critical recovery text to wrap. Fix the mockup’s dimming of already-subtle metadata, and measure contrast for actual composited colors—including pale working orbs and profile-tinted chips—not only base theme pairs.

8. **Keep navigation stable as activity changes, and expose a scalable find path.**  
   **Sections: §2.3, §3.1–3.2, §5.4.**  
   Projects reorder when attention or active selection changes, and background desktops auto-expand when blocked. Both can move the target someone is scanning or about to activate. Retain stable ordering during interaction, never displace keyboard focus, and prefer the pulse/count over unsolicited expansion. Specify per-lens focus and scroll restoration. Expose a visible Find affordance linked to the existing Go to search (`Ctrl+Alt+G`), and provide project/task search coverage; prefix type-ahead alone will not scale to dozens of similarly named rows.

9. **Keep host and origin identity available where actions happen.**  
   **Sections: §3.2, §4.1, §5.1–5.4.**  
   A mixed-host desktop showing only its “worst host +1” does not tell me where a particular child runs. In Projects, urgent state text can replace the desktop label precisely when I most need the item’s origin. Put the host on children when their parent does not identify it unambiguously, retain a discoverable desktop breadcrumb, and make host-specific actions name their scope and affected work. Do not make same-named projects depend on adjacency or tooltip-only details for identification; below 232px, replacing every host label with the same SSH glyph removes the critical distinction.

## 3. Should-fix

- **Reduce simultaneous visual signaling.** Halo, rotating arcs, chip sweeps, pips, wash, spine, badge, and pulse compete in a narrow space. Keep animation concentrated on the most actionable event; validate a busy rail rather than only these small examples.
- **Clarify count meanings.** Inbox counts decisions, desktop badges count unread items, and project counts are not sufficiently defined. Use consistent accessible labels and explanatory tooltips; “4 running” must exclude idle, exited, and blocked children.
- **Use user-facing recovery language.** “Doctor” and “Could not ask staging” are less immediately clear than “Diagnose connection” and “Can’t reach staging.”
- **Make New predictable.** The retained behavior changes from immediate creation to opening a picker once profiles exist. Label it “New desktop” and show explicit local/remote choices; keep “New task” discoverable within Projects.
- **Remove misleading close confirmations.** Preserve the useful distinction “Close—keep running” versus “Shut down—end work,” but do not retain the current “running processes—close anyway?” warning unchanged for a non-destructive detach.
- **Refine the empty Projects action.** “Open a folder…” should open a folder-selection flow. If it merely inserts `cd ` into a terminal, name that action accurately.
- **Reconcile shortcut promises.** The pulse displays `Ctrl+Alt+J`, but clicking it opens Inbox while the shortcut navigates to a terminal. Existing `goto-entries.ts` covers desktop processes, not every Inbox source; matching order requires an explicit scope decision.

## 4. What is already strong

- The three lenses have clear purposes, and Sessions is a sensible first-run default.
- Connection state attached to work is a genuine IA improvement over repeated host sections.
- Preserving work during failures, grouping host incidents, and providing local recovery actions are strong foundations.
- Reporter-owned actions respect the app’s existing interaction model.
- Dark and light treatments feel coherent with BeagleTerm, and the restrained active-row styling adds polish.
- A single live announcer, reduced-motion behavior, shape-based state distinctions, and explicit keyboard support are good commitments.

## 5. Answers to the designer’s seven open questions

1. **Task inbox:** Include explicit task-review triage and a visible New task entry; confirm whether queued/unassigned tasks are required rather than assuming an attention inbox satisfies the brief.
2. **Notification drawer:** Keep one full history and one triage projection, with shared acknowledgement semantics and an obvious “View notification history” link.
3. **Pinned projects:** Yes—offer lightweight pinning and recent projects so closing sessions does not erase navigation destinations.
4. **Key bindings:** The proposed number chords appear unassigned in the inspected table, but require terminal/OS/AltGr checks; expose all lens actions in shortcut settings and provide visible navigation.
5. **Attention foreground token:** Use a semantic theme slot or contrast-validated foreground/background pair; dark/light mode alone cannot guarantee custom-theme readability.
6. **Snooze persistence:** Persist expiry and prompt identity across reloads; restore only against the same verified prompt so reload neither breaks a deliberate snooze nor hides a new request.
7. **Width:** A 264px first-run default is reasonable; prefer a usable 208px minimum over an unreadable 180px version, but validate 208px and enlarged text before clamping existing preferences.

