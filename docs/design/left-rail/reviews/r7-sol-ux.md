
> plan · gpt-6.1-sol-fast

→ Read test-results/sidebar-design
→ Read C:/Users/dev/.agents/skills/ux-design/SKILL.md
→ Read test-results/sidebar-design/reviews
→ Read C:/Users/dev/.agents/manuals/ux-design/ux-audit/SKILL.md
→ Read test-results/sidebar-design/SPEC.md
→ Read C:/Users/dev/.agents/manuals/ux-design/ux-heuristics/SKILL.md
→ Read test-results/sidebar-design/SPEC.md [offset=434, limit=450]
→ Read test-results/sidebar-design/CHANGES-v7.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/SPEC.md [offset=807, limit=380]
→ Read test-results/sidebar-design/reviews/r6-sol-ux.md
→ Read test-results/sidebar-design/reviews/r6-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r6-fable-developer.md
→ Read test-results/sidebar-design/reviews/r6-sol-developer.md
→ Read test-results/sidebar-design/reviews/r6-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r6-fable-ux.md
→ Read test-results/sidebar-design/SPEC.md [offset=1187, limit=400]
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/tmux-architecture.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/single-source-of-truth.md
→ Read test-results/sidebar-design/mockup.html [limit=260]
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup.html [offset=261, limit=290]
→ Read src/BeagleTerm/App/Handlers/SmHandler.cs [offset=150, limit=45]
→ Read test-results/sidebar-design/mockup.html [offset=551, limit=300]
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts [limit=390]
→ Read src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1160, limit=145]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=2050, limit=65]
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=150, limit=65]
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [limit=130]
→ Read src/BeagleTerm/App/Handlers/SmHandler.cs [offset=35, limit=30]
→ Read src/BeagleTerm.Frontend/src/lib/components/TaskPanel.svelte [limit=160]
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=485, limit=70]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=560, limit=35]
SCORE: 9/10

## 1. Verdict

V7 closes the remaining round-6 UX blocker: backgrounded commands now finish through the actual `sm:complete` path, with an explicit route back to their outcome. The three lenses now support coherent triage, session switching, project navigation, and host recovery, while the visual hierarchy adds character without overwhelming terminal work. I would ship this design direction; the remaining issues are bounded refinements and implementation acceptance checks.

Reviewed the full spec, HTML, all twelve supplied renders, all six review rounds, changelogs, research, current sidebar, relevant frontend rules, and supporting source. Keyboard/NVDA behavior, clipboard behavior, and live motion remain specified acceptance work.

## 2. MUST-FIX to reach 9/10

None from the UX-design perspective.

The important earlier findings are substantively resolved in the proposed contracts:

| Earlier finding | V7 assessment |
|---|---|
| Backgrounded commands can remain Working forever | **Resolved in §§2.5, 9.3.** Source confirms ordinary completion is `sm:complete`, while `sm:exec:complete` handles clear commands. V7 now finishes tracking before route lookup, uses the removed turn’s owner to update the backgrounded block, and tests success, failure, early completion, and reload. |
| Docked worker navigation promises a tile that restore deletes | **Resolved in §§2.5, 3.8.** Source confirms restore removes proven-exited tiles. V7 gives the task an honest destination—its details and Review changes—and offers Open worker only while a presentation exists. |
| Task review can show the wrong host or omit committed work | **Resolved as a design requirement.** T0 captures durable ownership instead of the current first-session fallback; review explicitly compares against the base and requires the new inventory API. Neither is misrepresented as existing functionality. |
| Empty pinned projects cannot launch by keyboard | **Resolved in §6.3.** Enter, the menu, accessible naming, connection progress, failure, and Retry form one complete interaction. The focused-row Enter hint is also drawn. |
| “Watched” can mean an unreadable fragment | **Resolved in §3.1.** Outcome and end targets must be readable, chat chrome and messages have appropriate separate roots, and terminal measurement follows its own scrolling adjustment. Unknown evidence creates a return. |
| Approval text and Copy become hard to inspect at narrow widths | **Resolved in the design and visual specimens.** Copy has a visible home at every width; fitting flags remain whole; oversized tokens continue visibly. Exact clipboard output is correctly treated as unverified until tested. |
| Closed desktops disappear from the Inbox’s promise | **Explicitly bounded.** Scope copy, state-at-close, and the close toast disclose the gap; B6b remains the gate before calling the Inbox complete. |
| Keyboard navigation can approve or close unrelated work | **Resolved in §5.** Enter navigates, decisions require their buttons, destructive keys target the focused object’s type, and text fields retain editing behavior. |

## 3. Should-fix

1. **Make “Settled today” recovery match its retention contract. — §§3.4, 3.7**

   §3.4 calls **Settled today → Un-settle** the durable recovery path. However, §3.7 deletes settled command rows and retains their Settled-today entries only in memory. After reload, that recovery path cannot exist for those commands.

   Either retain a bounded same-day recovery record or explicitly describe this history as available only in the current window session. Keep the promise consistent in help text and acceptance tests.

2. **Give review states a destination when Open worker is unavailable. — §3.8**

   V7 correctly removes Open worker after an exited tile disappears on reload. But the review-state table still sends focus to **Open worker** for both “No changes since base” and “No shared history.”

   Define those states with an ended worker and no surviving presentation: explain that its output is no longer shown, and provide a reachable action such as **Back to task**. Specify that focus target rather than naming a button the same section now makes conditional.

3. **Offer a way to locate files beyond the 2,000-path review limit. — §3.8**

   The limit is now honest, and authoritative totals are a substantial improvement. Nevertheless, “Showing the first 2,000 of 6,412 files” leaves the remaining files inaccessible from this workflow.

   A path filter over the inventory, or a clearly labelled route to inspect the remaining changes elsewhere, would make the limit recoverable. This is an exceptional-scale refinement, not a reason to reintroduce the earlier paging design.

4. **Finish the Copy button’s accessibility details. — §§3.6, 5.3**

   Its visible placement is improved, but the HTML puts Copy before the decision buttons in DOM order while the spec places it after them in keyboard order. The mockup’s hit area is also only 18×15px.

   Use a natural DOM order that matches the intended keyboard journey, and give the glyph at least a 24×24px effective target without obscuring request text. Include its focus appearance in the narrow-width acceptance.

5. **Remove the obsolete backslash assertion. — §7.7**

   §3.6 deliberately permits a fitting token’s trailing backslash to continue on the next line behind `›`. The width-fixture contract still requires that no backslash be alone on a line.

   Replace that assertion with the actual v7 rule: the fitting token stays intact, the continuation is marked, and copying preserves the original text.

6. **Keep the real-app gates decisive. — §§5.3, 9.3, 12**

   The static artifacts establish a strong direction. Before release, complete the specified keyboard/NVDA journeys, especially loading-to-file-list focus, empty pinned-project launch, disconnected-checkout task creation, and return to the originating rail row. Judge density and simultaneous motion beside real busy terminal output and a populated right dock in both themes.

## 4. What is already strong

- **The host IA directly answers the brief.** Identity accompanies work; incidents explain affected desktops; connection inventory lives in the footer popover.
- **The lenses have distinct jobs without creating competing object models.** Sessions remains a familiar default, Inbox prioritizes obligations, and Projects supplies repository context.
- **Task triage is now meaningful.** Worker outcome, reviewing changes, continuing work, settling, and removing a worktree are separate decisions.
- **Uncertainty is expressed honestly.** Lost, unreachable, worker unknown, and can’t verify are not interchangeable.
- **The polish helps scanning.** Parent tiles, quiet healthy rows, leading project chevrons, shape-coded states, and separate current/focus/attention treatments create a clear hierarchy.
- **The design respects terminal workflows.** Watched endings do not become chores, and long output gains completion evidence where the reader reaches its end.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and 60 seconds provisional, internal, and clock-injected; validate passive reading and tailing before introducing settings.
2. **B11 for `/claude`:** Prefer a provider turn identity only if it can identify the same turn across start, completion, and restore; a result-only ID is insufficient by itself—retain the server-counted contract until that continuity is established.
3. **Reconnect sequencing:** Accept caller-manager-first followed by serialized stragglers, provided host-level feedback stays pending until both sessions are usable and repeated activation cannot start overlapping recovery.

