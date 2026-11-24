SCORE: 9/10

# UX review, round 3 — left rail v3 (senior UX designer perspective)

## 1. Verdict

v3 resolves all five of my round-2 must-fixes, and each one is visible in the spec and in the renders, not only claimed in CHANGES-v3.md. The Inbox is now emptiable in a terminal (watched endings make no row), Settle is a resting control, the closed-desktop blind spot is disclosed in three places with a named backend item, and the empty and failure states are back and drawn. I would ship this design. The score is for the design: nothing has been built, and the keyboard and screen-reader contract is still acceptance work, which the mockup header says openly.

What I looked at: SPEC.md v3 in full, CHANGES-v3.md, and the dark `lenses`, `states`, `widths`, `app`, `legend` and `motion` renders plus light `lenses`. I did not open the light `states`, `widths`, `legend`, `motion` or `app` renders, and I did not read the other reviewers' round-2 files.

## Round-2 must-fix audit

| # | Round-2 must-fix | Resolved? | What I checked |
|---|---|---|---|
| 1 | Inbox not emptiable: watched endings entered | Yes | §3.1 states the rule (pane visible, desktop active, window focused; evaluated once at the end). 5s is only a floor. §9.3 has the watched-6s E2E and its unwatched twin. §10 records it as a deliberate departure from T3. |
| 2 | Settle was hover-only | Yes | `lenses` render: a resting ✓ on all four To-review rows at 264. `widths`: focused-row only at 180 and 208. `states`: the first-run hint above the first row. The hint moved to phase 2b (§12). |
| 3 | Closed desktops a blind spot | Yes, within what the frontend can know | `states` render shows the toast "Closed "web". 2 agents keep working; 1 is waiting on you and you won't be told here." The Closed-here row reads "1 agent was working" (past tense). The scope line is in the Inbox footer and Inbox zero says "on the desktops open here". B6 is in §11. |
| 4 | "Until it asks again" could hide a block forever | Yes | §3.5: blocked items get 30 min or 2 h only; the replace-server question is not snoozable and shows its expiry; the orb stays on the leaf; the render shows "Snoozed 2 · 1 waiting on you". |
| 5 | Empty/error states dropped; nested-interactive wording | Yes | §4.4 table in phase 1b with `sidebar-desktops-empty` in the parity table. `states` bottom row draws loading, bootstrap failed, no matches, attach failed. §5.3 now describes the real `<span>` + `onmousedown` pattern with no `tabindex`, and gives names that say what Enter does. |

All ten round-2 should-fixes I raised were also taken (rename to "To review", reporter's option lists, question cards, collapsed `Ctrl+Alt+J`, undo lifetime, position-order "+n more", icon-tab tooltips, button under the name, toast naming the desktop, host-note name).

## 2. MUST-FIX to reach 9/10

None. The items below are should-fixes; none of them would stop me shipping.

## 3. Should-fix

- **§2.3 / §3.1 — say how long an ended turn stays in the tree.** §3.1 says a watched failure stays visible because "the tree row shows failed", but the `terminal` node is defined as "inline PTY or a running command turn". Either an ended turn has no row, and that sentence is wrong, or it has one and nothing says when it leaves. Pick one: for example, the owning shell row shows "last command failed" until the next command starts.
- **§3.1 — "watched" trusts window focus.** A focused window with nobody at the keyboard counts as watched. The failed block is on screen when the user returns, so this is tolerable, but a long job is the case people most want reported. Consider: no input in the window for 2 minutes means not watched.
- **§5.2 / §7.7 — the filter button is now a 12px magnifier on the first section line.** It is less findable than it was in the header. State its hit area (24px minimum), that it stays put when the section label is sticky, and where it sits when the first section is absent (Inbox zero, Needs you empty).
- **§12 — the lens-level first-run hint has gone.** v2's phase 5 had "Your desktops live here. Inbox collects what needs you."; v3's phase 5 does not. The Settle hint teaches one act, not the three lenses. Restore it, or put the sentence in the lens tabs' tooltips.
- **§4.3 — scope line copy.** "Desktops open here" on its own line reads as a fragment. "Watching the desktops open here" says what it means. Say where "View" goes (I assume it jumps to Closed here).
- **§4.2 — `nothing-to-reconnect`.** Pressing Reconnect and seeing the button become "New desktop on <host>" needs one inline sentence explaining why, or it reads as a failed click.
- **§5.1 — `Ctrl+W` on a focused desktop row closes that row, not the active desktop.** Defensible, but it is the only global key whose target changes with rail focus. The close toast already names the desktop; keep that non-negotiable.
- **§7.7 — 208px and 16px font.** The agent title still elides there ("fix the login r…"), as CHANGES-v3 admits. Letting a needs-you leaf wrap its title to two lines, as To-review rows may, would fix the one row where the title matters most.
- **§3.6 — until B7 the credential card says "A host is asking for a password".** Acceptable as a stopgap; do not ship phase 2a to users with two remote hosts without B7.

## 4. What is already strong

- The watched rule. It is the right adaptation of an agent-thread inbox to a terminal, and the spec says why.
- Seen, settled, snoozed and answered are four distinct things with one owner (`rail-marks`), and marks survive reload and resume.
- Approval stays safe: Enter opens, options are the reporter's own, an incomplete or over-long request offers Open only, and inline approval is its own late phase (2c) after a read-only Inbox.
- Honesty about limits: the scope line, "was working", "can't verify — may still be running", "desktops unknown, not gone", and a CHANGES file with a "not verified" section.
- Hosts: tag on the work, a child row when something is wrong, one footer strip; Reconnect has one name and one shared implementation with the banner.
- Managed wrapping: whole phrases move, state words lead, ages stay on line one. The 180/208/264 renders hold up.
- Phasing: 1a is now genuinely small, and tree roles arrive with the first child rows.

## 5. Answers to the open questions

1. **B6 before or after 2b?** — After is acceptable, because the toast, the row and the scope line all disclose the gap; but schedule it immediately after 2b, since it is the only thing between the Inbox and its promise.
2. **`sm:reconnect` fallback or B4 first?** — Ship the fallback. The user sees one Reconnect either way; do B4 only if "nothing to reconnect" turns up in real use.
3. **Watched failure as a seen row?** — No. Keep the rule simple: watched endings never enter. Fix the tree-row lifetime instead (first should-fix), so the failure stays visible where it happened.
4. **Daemon-owned marks (B5)?** — Not until two windows are common. Pair it with B6 when that work is done, since both need daemon-side Inbox state.
