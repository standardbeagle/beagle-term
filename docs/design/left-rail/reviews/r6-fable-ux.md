SCORE: 9/10

## 1. Verdict

v6 holds the 9. Both of sol UX's round-5 must-fixes are resolved in the spec and drawn in the renders, six of my eight should-fixes were taken, and the other two are moot because the user deleted the path they belonged to. The result line is now a stable property of a tall block and is drawn in both themes. Nothing I scored in round 5 has regressed. What remains is should-fix level: one narrow-width discoverability gap for Copy command, and a few smaller wording and evidence items.

**What I opened this round.**

- **Spec:** `CHANGES-v6.md` in full; `SPEC.md` v6 for the changed parts only (3.1 targets and result line, 3.2 Working row, 3.6 wells and Copy, 3.8 in full to the review states, 4.3 scope line, 6.3 row contract and the empty pinned project, 7.4/7.7 extracts, 13). I did not re-read the rest of the 1,400 lines.
- **Reviews:** `r5-sol-ux.md` in full; the other four reviewers' r5 files by heading and item title only.
- **Renders viewed:** `app` dark and light; `lenses` dark and light; `legend` light; `motion` dark; `widths` light, all six slices; `widths` dark slice 4 (the approval wells); `states` dark slices 0 and 2; `states` light slices 1 and 2.
- **Renders not opened:** `legend` dark, `motion` light, `widths` dark slices 0–3 and 5, `states` dark slice 1, `states` light slice 0. Each has a counterpart in the other theme that I did view.
- Nothing was run. Keyboard routing, screen-reader output and motion remain acceptance work, as the spec says.

## 2. MUST-FIX to reach 9/10

None.

### Round-5 must-fixes from other reviewers

| From | Item | Status in v6 |
|---|---|---|
| sol UX 1 | Empty pinned project unreachable by keyboard | **Resolved.** 6.3: `Enter` starts New session here; the accessible name gives project, host, path and the act; the menu names it; with the host unreachable the row says so and `Enter` and the menu become Retry. A keyboard-only test covers both cases. The menus are drawn in `mockup-states`. |
| sol UX 2 | Task review totals and errors had no source | **Resolved.** 3.8 and B10: a paged path inventory supplies the totals and status letters, the patch is fetched per path with `partial`, and `ok` / `no-merge-base` / `git-failed` are typed. Each state has its own text and focus target; `git-failed` gets Retry and never the "no shared history" sentence. The review figure shows status letters, the untracked row and the summary. |
| sol dev 1–5, Fable dev 1–2 | Lifecycle, DOM observation, B8, B9, phases | Outside my lens. The user-visible results are sound: a backgrounded or docked command now ends once, and "watched" is one geometry check at the ending. I did not audit the mechanisms. |

### My round-5 should-fixes

| # | Item | Status |
|---|---|---|
| 1 | Probe hosts before asking "Choose host…" | Moot. The chooser is deleted by user direction. |
| 2 | Unknown-host row by keyboard; say what Dismiss leaves | Row deleted. Dismiss now says "The worktree and branch are left in place." |
| 3 | Result line as a property of the block | **Done.** Taller than its pane when it ends; one comparison; re-derived after a reload. |
| 4 | Draw the result line | **Done.** `mockup-app`, failed and successful, both themes. |
| 5 | Say how much later "Decide later" is | **Done.** "keeps the older server in 51s" sits beside the button, matching the card. |
| 6 | Replace `↵`; keep it out of copied text; add Copy command | **Done**, with the limit in should-fix 1 below. |
| 7 | Project rows should look different from desktop rows | **Done.** Leading chevron, no active surface, default pointer. Visible in the Projects lens. |
| 8 | Present-again rows findable | **Done** in the spec (Settled today, reason "watched"). Not drawn. |

## 3. Should-fix

1. **Copy command has no visible entry below 232px (3.6, 7.7).** At 180 and 208 the card footer shows only Snooze and Open, and the card has no "…" button. Copy is reachable only by right-click or `Shift+F10`. The narrowest rail is where the request is hardest to read, so it is where checking the command elsewhere matters most. Either put a small copy glyph in the well's top-right corner at every width, or replace the "Open ↗" text with its icon below 232px to make room.

2. **Don't break `--force-with-lease` at 180px (3.6 rule 6).** It renders as `--force-with-` / `›lease \`. Every character is there, but this is the flag a reader scans for on a destructive push. The flag alone fits the line; only its backslash does not. Prefer letting the backslash wrap alone with the `›` mark, or tighten the well padding by the one character needed, over splitting the flag. The "no lone backslash" rule is costing more here than it buys.

3. **"1 unwatched · View" drops the noun (4.3).** At 180px "unwatched" could mean a row, a thread or a host. The tooltip and accessible name carry the full sentence, which is enough for a 9. "1 closed · View" is the same length and keeps the word that says where View will take you.

4. **The result line should be a target, not only a label (3.1).** After reading "✗ exit 1 · 3m 12s" at the bottom of 1,200 lines, the next act is usually to go to the top of the block or re-run it. Make the line's badge jump to the block header on click, and give the line the block's existing context menu. This is not needed for the Inbox contract.

5. **Say what a tall block's result line reads as to a screen reader (3.1, 5.3).** The header badge already announces the outcome. The footer repeats the same badge component, so a linear reader hears the exit twice. Mark the footer copy `aria-hidden`, or give it a role that is skipped in reading order.

6. **Draw the two text-only states (3.2, 3.1).** "Working 4 · 1 can't verify" with its Retry row, and a Settled-today entry with the reason "watched", are specified and not drawn. Both are small, but the first is the only place an unverified restore is visible, and its Retry needs a place at 180px.

7. **Empty pinned row: show the key on the row, not only in the menu (6.3).** The menu shows "New session here · Enter", which is good. A sighted keyboard user arrowing onto the row sees a button they cannot focus. Showing the `Enter` hint on the focused row, as the Inbox does for Settle on the focused row, closes that.

## 4. What is already strong

- **The result line is restrained and correct.** One muted line, the header's own badge, the duration, no fill. The short `git status` block below it has none, which shows the rule at a glance.
- **Wells read as commands again.** The muted `›` no longer competes with the orange age and orb, real `\` continuations stay distinct from wrapped tokens, and paths break only after `/` or `.`.
- **The replace-server dialog is now self-explaining.** "Decide later · keeps the older server in 51s · Esc" says what waiting costs and that Esc is not a refusal. The card behind it is status only.
- **Projects rows declare their behaviour.** A leading chevron for things that expand and a trailing one for places you go removes the surprise I flagged last round.
- **Narrow labels hold.** "New session" fits beside the project name at 264 and drops under it at 180 without truncating the name. "4 hosts connected" is one phrase, and "4 hosts" at 180 is enough.
- **Task review is truthful.** Totals come only from the inventory, failures are named as failures, and an untracked file is listed as "not in the diff" instead of silently missing.
- **Deleting the legacy paths made the design simpler.** There is no host-unknown state, no chooser and no quiet timer, and nothing that concerns live work was removed with them: a failed reattach still deletes nothing.

## 5. Answers to the open questions

1. **Presence constants (2 minutes, 60 seconds):** keep them internal and clock-injected. Both err toward an extra quiet row, and the "watched" reason in Settled today now makes the silent case checkable, so no setting is needed yet.
2. **One `sm:reconnect`, then stragglers:** accept, provided the user sees one Reconnecting state per host that stays pending until both sessions are usable, as the 1d test now asserts.
