SCORE: 8/10

# UX review, round 2 — left rail v2 (senior UX designer perspective)

## 1. Verdict

v2 genuinely resolves all eleven of my round-1 must-fixes; I checked each against the spec, the renders and the source, not just CHANGES-v2.md. The keyboard model is now coherent, approval is safe, the host story is honest, and the renders at 180/208/264/420 show the words that matter. What keeps it from 9 is new, and it comes from the T3-style Inbox: as specified it will fill with rows the user already watched finish, it has a blind spot for work on closed desktops, one snooze option can hide a block forever, and the empty/error states that v1 specified have been dropped. All five must-fixes below are spec changes, not a redesign.

## Round-1 must-fix audit

| # | Round-1 must-fix | Resolved? | What I checked |
|---|---|---|---|
| 1 | `→` had three jobs | Yes | §5.1/§5.3: host note is a level-2 tree item, `→` only expands or enters, row actions via menu key. |
| 2 | False "reuses tree context"; letters vs type-ahead | Yes | New `rail` context; no bare letters, no type-ahead. `Ctrl+Shift+B`, `Ctrl+PageUp/Down`, `Ctrl+Shift+↑/↓`, `Ctrl+Z`, `Ctrl+F` are unbound in `keybindings.svelte.ts` today. |
| 3 | Enter approved | Yes | §3.4: Enter opens; buttons only; 400ms inert; request shown whole (states render shows a 10-line command unclipped, focus on the button); stale-request check by `requestId`. |
| 4 | No find path, off-screen sections, overflow | Yes | Filter field (§5.2, render), "Not open here 3 ↓" pill (render), "+ n more". |
| 5 | Pulse hint did something else | Yes | §3.8: click and `Ctrl+Alt+J` do the same thing, in Inbox order; the order is defined. |
| 6 | Truncation at 264 | Yes | At 264 every title and state word is whole. At 180 command titles elide ("dotnet watch r…"), which the spec states openly. |
| 7 | Parked actions and naming | Yes | "Not open here" with "Closed here" / "On devbox", one labelled button, Shut down in the menu, close toast with Undo. |
| 8 | Tree semantics, nested interactive, live region | Mostly | Announcer and roles are fine. `role=group` under `tree` is valid ARIA 1.2; my round-1 objection was stricter than the spec. One inaccuracy remains: see must-fix 5. |
| 9 | Tasks need a home in the Inbox | Yes | §3.7: tasks are threads with derived states and an Open → TaskPanel reveal. |
| 10 | Cross-section dedup, AuthDialog overlap | Yes | One host, one card; "Dialog open" while the modal is up. |
| 11 | One act, one name | Yes | "Reconnect now" / "Reconnect" / "Diagnose…"; the menu shows only "Disconnect devbox…" on a healthy host. |

## 2. MUST-FIX to reach 9/10

1. **§3.1 / §3.3 — the Inbox is not emptiable in a terminal.** Every command of 5 seconds or more gets a row, and a row the user watched finish is only marked seen: "It stays until settled". Someone who runs thirty foreground builds a day gets thirty rows to settle by hand, or waits seven days for auto-settle. T3's threads are agent tasks; a terminal's commands are not. Changes:
   - A terminal command or agent turn that ends while its pane is visible and the window is focused never enters Came back (or is auto-settled at once).
   - Only work that ended unwatched, or failed unwatched, gets a row.
   - "Inbox zero" and the Came back count are defined over unsettled rows that were not watched at return.
   - Add an E2E case: run a 6s command in the foreground; the Inbox stays empty.

2. **§3.2 / §7.4 — Settle is hover-only in the renders.** The states render shows Settle appearing on a hovered Came-back row; unhovered rows show nothing, and the keyboard path is an unadvertised `Delete`. The whole model depends on users learning this one act. Changes:
   - At 232px and wider, show a compact check button at the right of every Came-back row at rest.
   - Show it on the focused row at any width.
   - Make the first-run hint name the act ("Settle what you're done with"), and move that hint from phase 5 into phase 2 with the Inbox.

3. **§2.3 / §4.3 — closed desktops are a triage blind spot, and v2 makes closing frictionless.** Close now has no confirm, the toast says "still running", and §2.3 states the Inbox cannot contain a detached desktop's threads. An agent on a closed desktop that asks for approval is therefore invisible everywhere: no count, no pulse, no card. That breaks the Inbox's stated promise for exactly the work the user chose to keep running. Changes:
   - When the desktop being closed has a working or blocked agent or task, the toast says so ("2 agents keep working — you won't be told if they need you").
   - The "Closed here" row shows the last known state at close time ("1 agent was working").
   - Add a backend item to §11: the daemon's agent journals report blocked sessions for detached desktops, so they can appear in Needs you. Until it lands, the limitation is stated in the Inbox footer, not only on the row.

4. **§3.3 — "Until it asks again" on a blocked item hides it forever.** A pending approval keeps its request id until answered, so that snooze never wakes: the agent stays stuck and the count never shows it again. Change: Needs-you items offer timed snoozes only (30 min, 2 hours). "Until it asks again" is offered only on Came back and Working items. A snoozed Needs-you item keeps its orb on the row in Sessions and Projects, and the Snoozed header shows "1 waiting on you".

5. **§5.3 / §12 — two specification gaps that will surface in phase 1.**
   - **Empty and error states are gone.** v1 had a table; v2 has only Projects-empty and Inbox-zero, and defers "empty states" to phase 5. Missing: Sessions loading and bootstrap-failed with Retry (today's `data-testid="sidebar-desktops-empty"`, which is also absent from the §9.1 parity table), filter with no matches, Not-open listing loading, failed reattach/attach, failed settle or marks save, and Came back empty while Needs you is not. Restore the table and put it in phase 1b.
   - **The "no focusable descendants" pattern is misdescribed.** §5.3 says close and "more" are `aria-hidden`, `tabindex=-1`. `DesktopCard.svelte` uses a `<span>` with `onmousedown` precisely because axe counts `tabindex="-1"` as focusable. The visible "Reattach", "Attach", "Reconnect now" and "Cancel" buttons inside tree rows need the same treatment, and each row's accessible name must say what Enter does ("scratch, closed 2 hours ago, Enter to reattach"). As written, the axe acceptance in 1d fails.

## 3. Should-fix

- **"Came back" is the wrong label for half its contents.** An unreachable host, a lost session and an older-server notice have not come back. "To review" or "Finished or failed" reads true for all of them.
- **Approval options (§3.4).** ACP permission requests carry an option list (`AcpPermissionOption[]`), not a fixed Allow/Deny, and the mockup already says "Allow once" where the spec says "Allow". State that the card renders the reporter's options, capped at three, else falls back to Open.
- **Question and input cards.** §3.4 defines approval cards only. Say what a question card offers (the question in full, Open; no answering in the rail).
- **`Ctrl+Alt+J` with the rail collapsed.** A credential or decision item "opens the Inbox on its card"; say whether the rail expands or the card opens in a peek.
- **Undo timing.** The toast lasts 5s. State that `Ctrl+Z` works until the next rail action, and that the toast is announced and its Undo is reachable by keyboard. The "Settled today" list is the durable recovery path; say so in the toast's accessible text.
- **"+ n more" ordering (§4.1).** "First 10 by aggregate rank" reorders children by state, which contradicts "never reorders by state". Keep position order and guarantee only that a blocked child is among the shown rows.
- **Lens tabs at 264.** In the lenses render the three labels touch with no padding ("Sessions Projects" reads as one phrase). Give the segments 6px inner padding or let the count sit as a superscript.
- **Icon-only lens tabs under 232px** need visible tooltips, not only accessible names.
- **Not-open rows at 208.** "nightly-bu…" elides because the button shares its line. Stack the button whenever the name would elide, not only under 200px.
- **`Delete` means Close in Sessions and Settle in the Inbox.** Both are undoable, so this is tolerable, but the Close toast must name the desktop and the key ("Closed "web" · Undo Ctrl+Z").
- **Enter on a host note acts; Enter everywhere else opens.** Acceptable because Reconnect is harmless, but say so in the row's accessible name.

## 4. What is already strong

- Seen, settled and answered are three different things, and looking never removes a block.
- Stable ordering: immutable order keys, a "2 new ↑" pill, no auto-expand, no reordering of desktops by state.
- Approval cards: full request text, equal-weight buttons, request-id binding, inert window, where-line with host and repository.
- Hosts: tag on the work, a real child row when something is wrong, one footer strip. Stale listings are kept and "unknown, not gone" is said in words.
- One `isBlocked` predicate shared by the Inbox, the pulse, `Ctrl+Alt+J` and the go-to overlay.
- Quiet rows are blank; colour and motion appear only where something is asked or broken.
- Honest limits are written down (180px elision, detached agents, per-window marks) instead of hidden.
- Phasing: 1a is a pure refactor with zero visual change, and each phase ships alone.

## 5. Answers to the open questions

1. **Daemon-owned marks (B5)** — Per-window is enough for v1; this is a few-client desktop app. Do it when must-fix 3's backend work lands, since both need daemon-side inbox state.
2. **Default snooze** — 30 minutes. "Until it asks again" must not be offered on a blocked item at all (must-fix 4).
3. **5s threshold** — Neither alone. Keep 5s as a floor, and add the condition that the user was not watching when it ended (must-fix 1). Watching is the test that matters.
4. **Forks and manual "group with…"** — No. Same-named projects sort adjacent and the host tag and origin tell them apart; manual grouping is a second hand-maintained model for a rare case.
