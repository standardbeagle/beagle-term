
> plan · gpt-6.1-sol-fast

I’ll check v8 against the earlier reviews and the current sidebar, focusing on navigation, recovery flows, discoverability, and accessibility. I’ll keep this read-only.
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v8.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/SPEC.md [offset=406, limit=270]
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/SPEC.md [offset=676, limit=310]
→ Read .claude/rules
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/CHANGES-v7.md
→ Read test-results/sidebar-design/SPEC.md [offset=986, limit=340]
→ Skill "ux-developer"
→ Read C:/Users/dev/.agents/manuals/ux-developer/ux-review/SKILL.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/SPEC.md [offset=1326, limit=310]
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r7-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md
→ Read test-results/sidebar-design/reviews/r6-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r6-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r7-sol-ux.md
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
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md
→ Read test-results/sidebar-design/reviews/r6-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r6-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r6-fable-developer.md
→ Read test-results/sidebar-design/reviews/r6-sol-developer.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/tmux-architecture.md
→ Read .claude/rules/no-dom-state.md
→ Read test-results/sidebar-design/reviews/r7-sol-appearance.md
→ Read .claude/rules/single-source-of-truth.md
→ Skill "agnt"
→ Read test-results/sidebar-design/reviews/r7-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r7-sol-developer.md
→ Read test-results/sidebar-design/reviews/r7-fable-developer.md
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md [limit=110]
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup.html [limit=230]
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup.html [offset=231, limit=300]
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup.html [offset=531, limit=320]
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [limit=125]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=395]
The earlier UX blockers are addressed in v8’s design contracts: task review preserves host context and compares against the base, empty pinned projects have a keyboard launch path, and host recovery stays pending until sessions are usable. The remaining concerns are refinements—especially combined scope messaging in intermediate releases and proving the keyboard/screen-reader flows in the real app.
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=155, limit=40]
→ Read src/BeagleTerm/App/Handlers/SmHandler.cs [offset=35, limit=30]
→ Read src/BeagleTerm/App/Handlers/ProcessHandler.cs [offset=250, limit=40]
→ Read test-results/sidebar-design/mockup.html [offset=836, limit=10]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1230, limit=80]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=115]
→ Read src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte [offset=625, limit=55]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=2055, limit=36]
SCORE: 9/10

## 1. Verdict

V8 is a coherent, polished design direction I would ship, subject to its stated implementation acceptance gates. Inbox, Sessions, and Projects now support distinct, understandable workflows, and moving host inventory into the connection popover directly resolves the original sidebar complaint. The earlier UX blockers are substantively addressed in the specification; the supplied artifacts establish the design, while real keyboard routing, screen-reader behavior, clipboard handling, and busy-app composition remain unverified.

## 2. MUST-FIX to reach 9/10

None from the senior UX-design perspective.

The important earlier findings are resolved at the **design-contract level**, rather than merely marked complete in the changelogs:

| Earlier finding | V8 assessment |
|---|---|
| Backgrounded commands never return | **Resolved, §§2.5, 9.3.** Source confirms ordinary completion arrives through `sm:complete`; v8 places tracking completion before the missing-route hold and preserves the real outcome. |
| Task review can use the wrong host or omit committed work | **Resolved, §3.8.** T0 explicitly replaces today’s missing owner persistence and first-session fallback. Review compares against the base, with required inventory and per-file patch APIs. |
| Ended workers promise a destination restore deletes | **Resolved, §3.8.** Source confirms proven-exited tiles are removed on restore. The task remains the destination; unavailable worker output is explained, and empty/no-history review states now offer **Back to task**. |
| Empty pinned projects cannot launch by keyboard | **Resolved, §6.3.** Enter, menu action, accessible name, visible Enter hint, connection progress, and Retry form one complete flow. |
| “Watched” means an unreadable fragment was visible | **Resolved, §3.1.** Outcome and end targets must be readable, with appropriate clip roots and measurement after terminal follow-scroll. Unknown evidence creates a return. |
| Agent replay can falsely report completion | **Addressed by the new §3.7 contract.** Daemon-reported turn state replaces the existing page spinner/replayed-result inference. The critical reload-during-turn journey is explicitly required. |
| Copy is undiscoverable or precedes decisions unexpectedly | **Resolved in the artifacts, §3.6.** Copy has a consistent visible home; HTML now places it after Allow/Deny, extends its target, and depicts fixed-size confirmation. Actual clipboard behavior remains acceptance work. |
| Settled-command recovery overpromises durability | **Resolved, §3.4.** The window-session limit is now explicit instead of calling all Settled-today recovery durable. |

## 3. Should-fix

1. **Combine independent scope limitations rather than replacing one with another. — §§4.3, 12**  
   A pre-B11 build replaces the closed-desktop warning with “Commands and terminals only · agent turns aren’t tracked yet.” Both limitations can apply simultaneously. Preserve a compact closed-desktop **View** entry alongside the agent-tracking limitation, or provide one scope control that exposes both. Users should not have to remember a warning from another release state.

2. **Finish the path-filter journey, not just its entry point. — §3.8**  
   **Filter by path** repairs access beyond the 2,000-path limit, but specify the filtered heading, zero-match state, clearing behavior, and focus after the replacement list arrives. Keep the active prefix visible and distinguish filtered totals from whole-task totals; otherwise “6,412 files” can appear to shrink without explanation.

3. **Keep narrow approval wrapping robust under actual text settings. — §§3.6, 7.7**  
   The hanging backslash is an improvement over a separate `›\` line, but the changelog acknowledges zero spare clearance at 180px. Validate the app’s supported fonts and enlarged text, and reconcile the permitted next-line fallback with the fixture’s absolute “no line holds only a mark and a backslash” assertion. Exact readable text matters more than preserving a particular line shape.

4. **Teach task creation at the point of discovery. — §§3.8, 6.3**  
   Checkout menus are the correct scope for **New task…**, and carrying the action through connection recovery is excellent. Consider a brief first-use cue on a checkout or in Projects help: “Start a task from a checkout’s menu.” The header’s prominent plus still teaches only desktop creation, while task creation remains a secondary-menu feature.

5. **Make the existing real-app gates decisive. — §§5.3, 9.3, 12**  
   Complete the keyboard/NVDA journey through approval inspection, Settle/Undo, pinned-project launch, disconnected-checkout task creation, review loading-to-list focus, and return to the originating rail row. Check density and simultaneous motion beside actual agent conversation, rich terminal output, and populated dock cards in both themes. Static figures cannot establish those results.

## 4. What is already strong

- **Clear information architecture:** three useful questions over shared work, with Sessions preserving the familiar default.
- **Much better host recovery:** identity accompanies work, incidents explain affected desktops, and inventory has an appropriately compact home.
- **Meaningful task triage:** worker outcome, review, continuation, Settle, and Finish are distinct decisions.
- **Honest uncertainty:** lost, unreachable, worker unknown, and can’t verify receive different explanations and recovery actions.
- **Safer interaction:** Enter navigates, approval requires an explicit decision button, destructive keys cannot fall through to unrelated work, and text fields retain native editing.
- **Polish that aids comprehension:** parent tiles, quiet healthy rows, shape-coded states, deliberate disclosure affordances, and separate current/focus/attention treatments.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds provisional, internal, and clock-injected; validate passive reading and tailing before adding settings.
2. **B11 for `/claude`:** The ownership model is sound; verify actual result outcomes and queued-message behavior before claiming reliable completion, and preserve “can’t verify” when the daemon cannot establish it.
3. **Reconnect sequencing:** Accept caller-manager-first followed by serialized stragglers, provided one shared pending state lasts until both sessions are usable and repeated activation cannot overlap recovery.

