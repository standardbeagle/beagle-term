
> plan · gpt-6.1-sol-fast

I’ll review the proposal against the current sidebar and the earlier must-fixes, focusing on navigation, task flows, and accessibility.
→ Read test-results/sidebar-design
→ Read C:/Users/dev/.agents/skills/ux-developer/SKILL.md
→ Read test-results/sidebar-design/reviews
→ Read C:/Users/dev/.agents/manuals/ux-developer/ux-review/SKILL.md
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/SPEC.md [offset=647]
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read .claude/rules
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup.html [limit=1000]
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/tmux-architecture.md
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup.html [offset=548, limit=500]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=230]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=300]
→ Read src/BeagleTerm.Frontend/src/lib/components/widgets/GitStatusWidget.svelte [limit=260]
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-motion-light.png
Most of the earlier UX fixes are now present in the spec and renders. Two gaps remain: “Review changes” opens a Git status view that does not show the task’s full diff against its base, and the Inbox’s scope warning scrolls away with the list.
→ Read .claude/rules/single-source-of-truth.md
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts [limit=280]
→ Read src/BeagleTerm.Frontend/src/lib/stores/interruptions.svelte.ts [limit=100]
→ Read src/BeagleTerm.Frontend/src/lib/components/AuthDialog.svelte [limit=190]
✱ Grep "Ctrl\+W|desktop:close|globalKeyDown|PageUp|INPUT|isContentEditable" in src/BeagleTerm.Frontend/src/lib/stores/keybindings.svelte.ts · 10 matches
✱ Grep "untracked|No changes|diffSinceBase|baseRef|commitDetail|git:show" in src/BeagleTerm.Frontend/src/lib/components/widgets/GitStatusWidget.svelte · 98 matches
✱ Grep "<AuthDialog|authPromptStore\.pending|authPromptStore\.current|authPromptStore\.prompt" in src/BeagleTerm.Frontend/src · 1 match
→ Read src/BeagleTerm.Frontend/src/App.svelte [offset=872, limit=52]
SCORE: 8/10

## 1. Verdict

V3 is substantially stronger: the three lenses have clear purposes, hosts belong beside affected work, and the renders now show a polished, recognisably BeagleTerm navigation system. Most earlier UX must-fixes are genuinely addressed in the proposal—watched completions, discoverable Settle, timed snoozes, stable ordering, uncertainty states, and empty/error copy—but task review and origin disambiguation remain incomplete, and the modal interaction fix has regressed. I would approve the direction, but the remaining gaps affect whether users can trust the Inbox and complete its recovery flows.

This reviews the supplied **v3** spec, HTML, all twelve renders, both rounds of reviews, research, current sidebar, and relevant source. Accessibility behavior remains a design assessment, not a completed keyboard/NVDA verification.

## 2. MUST-FIX to reach 9/10

1. **Make “Review changes” show the task’s changes against its base.**  
   **Sections: §3.8, §9.3, §12.**

   The replacement destination improves on `TaskPanel`’s file-count sentence, but it still does not complete task review. `tasks.svelte.ts:241–249` defines the task diff as everything since `baseRef`, committed or not. By contrast, `GitStatusWidget.svelte:132–151` requests staged/unstaged file diffs without a base; selecting an untracked file returns without displaying its contents. A worker can commit its changes and leave the proposed default review tab empty.

   **Change:** give the reused panel an explicit task-review mode, visibly labelled **“Changes since <base>”**, backed by the task’s existing diff operation. Include committed changes and an inspection path for new files. Demonstrate **worker commits everything → Review changes → inspect patches → Open worker or Settle**. The round-2 task-review must-fix is only partially resolved.

2. **Resolve the collision between Inbox decisions and automatically opened modal dialogs.**  
   **Sections: §3.6, §5.3, §8, §12.**

   `App.svelte:890–905` automatically mounts both credential and server-replacement dialogs when requests arrive. `AuthDialog.svelte:39` is modal and traps focus. Consequently, an Inbox card that offers “Enter password…” or Replace/Keep older may sit behind a dialog that prevents reaching it. The earlier “Dialog open” resolution recorded in `CHANGES-v2.md` is absent from v3.

   **Change:** specify one presentation policy per request type. For example: credentials remain in one modal, with the Inbox reflecting **“Authentication dialog open”**; replacement decisions use either the Inbox or the modal, with one shared request and answer state. Define queue progression for two hosts, expiry while another dialog is open, and focus return after answer/cancel. Include `App.svelte` in the affected flow and acceptance checks.

3. **Make the coverage warning persistent, and make its release dependency coherent.**  
   **Sections: §4.3, §11 B6, §12.**

   The limitation is now clearly worded, which genuinely resolves much of the earlier concern. However, the mockup puts `SCOPE` inside the scrolling `.body` (`mockup.html:442–456, 518`), rather than in the fixed footer. With several approval cards, users see the count and triage actions while the warning that closed desktops are not watched is below the fold.

   There is also a dependency contradiction: state-at-close is promised in the UI and acceptance tests before B6, but B6 includes recording that state and is deferred to phase 5.

   **Change:** keep a compact **“Open here only · 1 closed desktop not watched”** scope control visible outside the scrolling list, and retain the fuller explanation in Inbox zero. Split state-at-close persistence from B6 and ship it with Close messaging. Explicitly decide whether detached blocked-work coverage precedes 2b; do not let it remain an ambiguous polish dependency.

4. **Prevent keyboard actions from targeting work other than the focused object.**  
   **Sections: §5.1–5.3.**

   The new rail context fixes the earlier routing problem, but the exception for `Ctrl+W` creates another: on a desktop row it closes that row; on a child, project, or Inbox row it falls through to closing the active desktop. A user inspecting a background agent can therefore close an unrelated desktop. The table also does not explicitly protect native editing from rail `Ctrl+Z`, `Delete`, `/`, and navigation shortcuts.

   **Change:** within rail navigation, make `Ctrl+W` close only an explicitly focused desktop, and otherwise do nothing unless a clearly named action applies. Specify that filter/rename inputs retain native text editing and undo. Define whether opening a destination transfers focus there or preserves rail focus, with a predictable return path. Add these cases to the keyboard/NVDA journey.

5. **Finish origin disambiguation where it matters, including narrow widths.**  
   **Sections: §3.6, §6.3, §7.4–7.7.**

   Same-name repositories are now demonstrably distinguished by owner. The other round-2 requirements remain mostly assertions: the mockup does not exercise two checkouts on the **same host and branch**, a mixed-host desktop, or an approval whose host must be distinguished. Its approval where-line names Claude, desktop, and repository, but no host. At narrow widths, dropping complete metadata phrases can also drop the distinguishing context.

   **Change:** define a minimum retained identity for each consequential card and ambiguous navigation row: host plus the necessary checkout/path or desktop distinction. Provide a keyboard-accessible details action when that cannot fit, rather than relying solely on hover. Add fixtures with identical titles on different hosts and same-host/same-branch checkouts, including 180/208px and enlarged text.

6. **Define returns for terminal work that finishes while the GUI is absent.**  
   **Sections: §3.1, §3.7, §9.3.**

   Durable records now correctly separate completed Inbox work from live navigation nodes. However, the restoration table explicitly reconstructs an agent’s “finished while away” return, while terminal records are created by a frontend end transition and restored executions with `endTime` are described as producing no second record. It does not explain the important first-record case: the GUI was closed when the terminal ended.

   **Change:** specify **start tracked command → close GUI → command ends → reopen**. Reconcile restored execution completion against persisted tracking/acknowledgement state, creating exactly one unseen return when eligible. Distinguish that from importing old history on first use. Add this journey beside finish/reload and settle/reload tests.

## 3. Should-fix

- **The narrow approval render still breaks a flag internally.** The 180px example splits `--force-with-lease`; `.tk` permits `overflow-wrap:anywhere`. This contradicts §3.6/§7.4. Preserve exact tokens through an expanded request presentation when necessary.
- **Make Settle discoverable for existing narrow-width users.** Below 232px, resting checks disappear, and the first-use hint may be below several cards. Show the check on actual keyboard focus and hover—the mockup CSS currently covers its `.focus` demonstration class—and provide a visible narrow-width introduction.
- **Restore an explicit task-creation entry point.** V3 explains review well enough to navigate existing tasks, but the header’s New remains “New desktop.” Specify where a project-oriented user discovers **New task**, its host/repository scope, and its initial destination.
- **Show snooze expiry in details and accessible names.** The underlying needs-you orb should remain, but users also need to discover why it is absent from the pulse and when it will return.
- **Keep “can’t verify” consistently user-facing.** The spec uses that wording, while the legend still says “Unverified.” Prefer the clearer phrase across tooltips, menus, and announcements.

## 4. What is already strong

- **The host IA solves the original complaint:** tags identify work, incident rows explain trouble, and the popover holds inventory.
- **Inbox discipline is much better:** watched endings create no obligation; seen, settled, and answered remain distinct; blocked requests cannot be settled.
- **Snooze is meaningfully repaired:** timed choices for blocked work, retained leaf state, and exclusion from triage cycling.
- **Projects have credible membership rules:** launch-bound agents/PTYs, refreshable repository identity, pins, and explicit unknown states.
- **The visual polish supports comprehension:** quieter healthy rows, parent tiles, distinguishable state shapes, separate focus/selection/attention, and better narrow-width composition.
- **Recovery is more honest:** lost, unreachable, and can’t-verify are distinct; failed attachment retains the row and offers another attempt.

## 5. Answers to the open questions

1. **B6 timing:** Before 2b for a proud-to-ship task Inbox; if deferred, ship the persistent scope warning and state-at-close support with 2b.
2. **Reconnect fallback:** Acceptable if it restores existing sessions without duplication, exposes pending/failure feedback, and passes the WSL/SSH recovery journeys; one backend path is not itself a UX requirement.
3. **Watched failures:** Keep v3’s default—no automatic To-review row—but retain the failure at its source and allow explicit tracking if later needed.
4. **Daemon-owned marks:** Yes, once two windows are common; settle and snooze should agree across windows, while focus and scroll remain window-local.

