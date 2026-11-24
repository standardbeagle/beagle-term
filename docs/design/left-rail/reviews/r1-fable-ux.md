SCORE: 6/10

# UX review — left rail v1 (senior UX designer perspective)

## 1. Verdict

The information architecture is right: three lenses over one object model, connection state on the thing it affects, one Parked list, and an Inbox whose items carry their own act. That fixes the "goofy host list" structurally, not cosmetically. It is not shippable as specified. The keyboard model contradicts itself and the app's existing `tree` bindings, the Inbox makes a consequential approval one keystroke away with truncated context, the session-finding flow has no filter and degrades badly past roughly 8 desktops, and at the default 264px the mockup truncates exactly the words that carry the meaning. The reading of "task inbox" is also still a guess. All of these are fixable in the spec; none needs a different concept.

## 2. MUST-FIX to reach 9/10

1. **§2.3 / §4.2 / §7 — `→` has three jobs on the same row.** §2.3 says `→` expands, then moves to the first child. §4.2 says the inline host note's buttons are "reachable with `→` from the parent row". §5.3 implies the hover actions (`⋯`, `×`) are keyboard-reachable too. On a dimmed, collapsed desktop with a note, `→` cannot both expand and enter the note. Change: make the host note a real focusable child (the first `treeitem` under the desktop, named "prod-db reconnecting, attempt 3") whose `Enter` runs the primary act and whose other acts are in its context menu. Row trailing actions are reached only through the menu key and named shortcuts (`Delete`, `F2`). Drop the `aria-describedby`-only exposure: a screen-reader user cannot press a description.

2. **§2.3 — the "reuses the existing `tree` key context" claim is false in three ways.** In `keybindings.svelte.ts` today, `Space` is `tree:activate` (the spec says "toggle expand"), `I` is `tree:info`, and `.` is `tree:menu`. The spec then adds type-ahead and a bare `S` for Snooze. Single-letter commands and type-ahead cannot coexist: typing "infra" would fire `tree:info`, and typing "scratch" in the Inbox would open Snooze. Change: either drop type-ahead in favour of the filter in item 4, or drop every bare-letter command in the rail (Snooze goes to the menu or a modified key, `tree:info` is unbound in this context). Then state the real binding table and define a separate `rail` context if it must differ from the file tree. "Matches the file tree" has to be true or not claimed.

3. **§3.3 / §9.3 — `Enter` = primary act makes approval accidental.** On a Needs-you card the primary act is **Allow**. The list reorders as items are answered, so the next card slides under the focus, and a double `Enter` approves a second command the user never read. The mockup also wraps and clips the command, and §5.1 caps titles at 3 lines, so a long `git push --force …` could be approved without seeing its tail. Changes:
   - `Enter` on a card always navigates (Open). Allow and Deny fire only when the button itself is focused or clicked.
   - Consequential acts are disabled for about 400ms after a card moves under focus or the pointer.
   - A permission card shows the full command (wrapping, monospace, expandable, never ellipsised). If it cannot, Allow is replaced by Open.
   - Deny gets equal weight and position stability with Allow.

4. **§3.1 / §5.4 — no way to find a session in a long rail.** The "find/switch a session" flow is scroll-and-scan only. With 12 desktops (some expanded), Parked falls below the fold, and sticky headers only stick at the top, so nothing shows Parked exists. The app already has the right tool: `Ctrl+Alt+G` "Go to any terminal (filter by state, search)" over `goto-entries.ts`. Changes:
   - Add a filter field to the rail header (`/` or `Ctrl+F` when the rail has focus). It filters the current lens by name, command, host, branch and state, built on `buildGotoEntries`.
   - Add a pinned jump affordance for off-screen sections ("Parked 3 ↓").
   - Specify the overflow behaviour for 20+ desktops and 30+ children. The spec defines none.

5. **§2.1 — the pulse bar advertises a shortcut that does something else.** The bar shows `Ctrl+Alt+J`, but clicking it opens the Inbox while the key jumps straight to a terminal. `goto:blocked` also covers terminals only, whereas "N need you" counts credential prompts, server-replace questions and held sessions that the key can never reach. Change: either the bar's click and the hinted key do the same thing (jump to the next blocked item of any kind), or the hint is removed from the bar. "Most urgent" must also be defined: §3.3 sorts oldest-first, which is not urgency.

6. **§2.1 / mockup — the default width truncates the load-bearing words.** At 264px the renders show:
   - pulse bar: "3 need you · Claude w…";
   - agent rows: "Claude · fix the…", in both lenses;
   - Parked: "2 processes still running · d" (the detach age is lost);
   - Parked unreachable row: "its desktops are not listed, not" (the reassurance "not gone" is cut);
   - Projects: "task/perf-spar…", "task/fix-login-re…";
   - Inbox: the "where" line and the "2 sessions paused · data-migration" line are clipped.

   Changes:
   - Order every string so the distinguishing word comes first.
   - Drop the `task/` prefix (the glyph already says worktree).
   - Put state text on a second line or collapse it to the orb when the title would fall below about 14ch.
   - Shorten the unreachable copy to "staging unreachable — list unknown".
   - Make the pulse bar two lines or count-only.
   - Add to §5.4 a rule that no string may truncate before its distinguishing token, and add a 264px fixture test for it.

7. **§3.1 / §5.1 — Parked row actions and the close-to-Parked hand-off.** Two problems:
   - Reattach and Shut down are unlabelled 22px icon neighbours. The destructive one sits beside the primary, appears only on local rows, and the row click duplicates Reattach. Change: Reattach is the row click plus one labelled button; Shut down moves to the menu (or is separated and revealed on hover/focus with a text label).
   - "Parked" is a new word for what the app calls Detached everywhere else, and it merges two different relations: "I closed this" and "this lives on devbox and was never open here". Change: when a tab is closed, show a transient "Moved to Parked · Undo" with a reveal, and keep the sub-labels explicit ("Closed here" / "On devbox"). Without that, the first close reads as data loss whenever Parked is collapsed or off-screen.

8. **§7 — the tree and row semantics will not pass the axe run the spec promises.**
   - `role="group"` holding level-1 treeitems is not a valid tree structure (a group belongs to a parent treeitem). Make Open and Parked two separately labelled trees, or make Parked a `list`.
   - Buttons inside a `treeitem` (`⋯`, `×`, Parked actions, note buttons) are `nested-interactive`. `DesktopCard.svelte` already documents hitting this with `role="tab"` and resolved it with an `aria-hidden` close button plus the Delete key. The spec must say which pattern it uses.
   - The live region "debounced to one message / 2s" must coalesce ("2 items need you: …"), never drop. A dropped needs-input announcement is the one a blind user most needs.

9. **§3.3 / §10 Q1 — confirm what "task inbox" means before building Phase 3.** The app has first-class tasks (`taskStore`, `TaskPanel`). In this design they appear only as children in Projects and as one "ready for review" Finished item. If the user meant "an inbox for my tasks", this misses the brief. Minimum change regardless of the answer: give tasks a visible home in the Inbox — a Tasks section or filter chip showing each task as working / blocked / ready for review, cross-desktop — so the word in the brief has an obvious referent. Then ask the user.

10. **§3.3 — define cross-section dedup and the modal overlap.**
    - A host that is reconnecting and needs a credential, or one with a pending replace-server question, produces both a Broken and a Needs-you item for one cause. Rule needed: one host, one card; the blocking act wins and the card carries the connection state.
    - `AuthDialog` is already `aria-modal` with a focus trap. An Inbox card "Enter credentials" for a prompt that is simultaneously a modal is a duplicate the user cannot reach. Specify whether prompts become non-modal (Inbox-first), or the card exists only for prompts on a non-active desktop.

11. **§4 / §5.7 — one act, one name.** Bringing a host back is called "Retry now" (Inbox), "Retry" (note), and "Reconnect" (popover and menu). Recovery is the flow where users are most anxious, so the same word must appear everywhere: use "Reconnect now" while reconnecting and "Reconnect" when down. The desktop menu in the mockup also shows "Reconnect devbox" and "Disconnect devbox" together on a healthy host; show only the one that applies. "Doctor" is jargon; use "Diagnose…".

## 3. Should-fix

- **Vocabulary drift (§5.3).** The go-to overlay says "Needs input / Idle / Exited"; the rail says "needs you / ready / exit 0"; the rows say "waiting 4m" and "paused". Pick one user-facing label per `ActivityState` and use it in both.
- **Numeric badges are ambiguous (§5.1).** In one screenshot "③" is blocked items, "②" on a desktop is unread, "5" on a project is "unread/attention", and section headers carry counts too. Use the attention colour only for needs-you. Render unread as a dot or drop it. Never show two differently-meant numbers in one row.
- **Lens switching loses your place (§2.2).** Specify that the current node stays selected and scrolled into view across lenses. Add "Show in Sessions / Show in Projects" to row menus. Remember scroll per lens.
- **Auto-expand on needs-input (§3.1)** shifts rows under the pointer. Do it only when the rail is not hovered or focused; otherwise rely on the pip and orb.
- **Dimming (§4.2).** The mockup dims meta text too ("2 proc · paused" is visibly below 4.5:1 in dark), which contradicts §7. Keep meta at full `--text-subtle` and let the orb, chip and "paused" carry the state.
- **Text size (§6.3).** 10px and 10.5px monospace for the text that carries state is small. Set a floor of 11px for anything that is not a section label.
- **Inline note links (§4.2).** "Retry Cancel" are adjacent 10.5px text targets, under the 24px target-size minimum. Make them small buttons with spacing.
- **Collapsed rail (§2.4).**
  - Monograms collide ("data-migration" and "dashboards" are both DA).
  - Peek on hover needs a delay and must be dismissable (WCAG 1.4.13).
  - Parked and the host note are unreachable; at least show a Parked count and make host dots open the popover.
- **Snooze (§3.3).** "Until it changes" is unclear; say "Until it asks again". A snoozed blocked row must keep its needs-input orb in Sessions and Projects. Announce the "Snoozed n" row count.
- **Clear all on Finished** needs Undo; there is no history by design.
- **Projects (§3.2).**
  - "by host" in the mockup reads as a caption, not a toggle. Make it a labelled toggle or a sort/group menu.
  - The pre-G2 prefix fallback makes membership look random; do not ship Phase 2 without G2.
  - G4 (stale cwd on background sessions) is a correctness issue for this lens. A session that visibly sits in the wrong project destroys trust in it.
- **Pulse bar redundancy.** It sits directly under an Inbox badge showing the same number. Consider merging it into the header as the badge's expanded state.
- **First-run learnability.** Nothing teaches that Inbox, Sessions and Projects are views of the same things. Add a one-time hint or tooltips on the lens tabs (required anyway when labels collapse to icons under 232px).
- **`Delete` on an Inbox Broken item** dismisses a host-down card. Specify where the user finds it again (the note and the strip remain; say so in the card's dismissal).

## 4. What is already strong

- One derivation, three regroupings, identical rows everywhere. Low learning cost and no second model.
- Removing per-host sections in favour of chip + inline note + footer strip is the correct fix for the brief's main complaint. The strip popover is a good home for "new desktop on host".
- "Could not ask" is never shown as "has none", nothing is deleted on failure, and rows dim but stay openable. This is honest and consistent with the app's restore rules.
- The reporter-supplied acts keep the Inbox protocol-ignorant, and the count is restricted to Needs-you. Broken and Finished never inflate it, and the rail never switches lens on its own.
- The state orb encodes state by shape and colour, loops are limited to states that mean something, and the reduced-motion plan is complete.
- The Inbox-zero state says what is still in flight.
- Explicit handling of loading, bootstrap-failed, unreachable and unsupported; retained E2E hooks; pure derivations with a real test plan.

## 5. Answers to the open questions

1. **Task inbox** — Unresolved, and the largest risk. Ask the user. Meanwhile give tasks a first-class section or filter in the Inbox, so either reading is served (MUST-FIX 9).
2. **Replace the notification drawer?** — Not in v1. But two places for "what happened" will confuse; cross-link them ("View log" from the Inbox, "Needs you" jump from the drawer) and plan to converge on one.
3. **Pinned projects** — Yes, soon after v1. "Navigate by project" fails when the project disappears with its last session; derived-only is fine for the first ship only.
4. **Key bindings** — Do not use `Ctrl+Alt+digit`. On Windows that is AltGr+digit, which types `@ # { [ ] }` on many layouts and is essential in a terminal. It also reads as a variant of the existing `Ctrl+1..9` desktop switch. Prefer one "focus rail" key plus arrow keys on the tablist, or `Ctrl+Alt` letters consistent with the existing tier (the existing G/J/L/S/K/P are taken).
5. **`--on-attention`** — A real theme slot. A derived value cannot guarantee contrast for custom themes, and this is the one colour pair that must never fail.
6. **Snooze persistence** — Acceptable for v1 only if the timed options survive a reload. A reload that silently un-snoozes and re-flashes is a small betrayal; if it is cheap, persist.
7. **Width** — 264 default is fine and the design needs it. Keep the old 180 minimum with the icon-only fallbacks rather than silently widening a rail a user sized on purpose, and do not change a stored width on upgrade.
