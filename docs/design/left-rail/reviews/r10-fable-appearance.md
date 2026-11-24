SCORE: 9/10

# Round 10 appearance review (v10)

## 1. Verdict

v10 holds at 9. Both r8 should-fixes I was asked to re-check are resolved in the renders, the new "can't verify" Open row and the count-less Settled today read cleanly, and I found no regression in any of the twelve PNGs. There is no must-fix; what separates this from a 10 is unchanged from r8: one two-line header in the terminal specimen, and the fact that real chrome, live motion and the 1s copy confirmation have only ever been judged from static renders.

Coverage this round: all twelve PNGs were opened. Lenses and motion were viewed whole in both themes. Widths, states, app and legend were viewed in slices, with every region seen in at least one theme and the changed regions (the 180px long well, the contrast table, the "Inbox in use" rail) in both. Not viewed in the second theme: the top of app (light), the top of legend (dark), states slices 0 and 3 (light), states slice 2 (dark).

### Items the coordinator asked me to check

| Item | Result | Evidence |
|---|---|---|
| Muted hung backslash at 180 | Resolved | 4x zoom of the long well, both themes: the backslash after `--force-with-lease` is visibly lighter than the token and sits in the right padding. CSS line 132 gives it `--text-muted`, weight 400, the same as `.cont` on line 133 |
| Copy-check contrast row | Resolved | Legend table, both themes: "Copy confirmed (check)" 8.04:1 dark, 7.41:1 light, target 3; "Hung backslash in a request" 6.15:1 and 6.19:1, target 4.5. No row below target in either theme |
| "Can't verify" row with Open | Present and correct | States, "Inbox in use", both themes: header "WORKING 5 — 2 can't verify"; `npm run e2e` with Retry, `release notes` with Open ↗. Neither subtitle clips at 264 |
| Settled today without a count | Present | No count at 180, 208, 264/16px, the sans-serif fixture, the lens render, or the unfolded header |
| "Commands: this window only" | Present | Last line of the unfolded Settled list, muted, under "3 more · Show all", both themes |
| Regressions | None found | Projects tile badges clear the meta line at 180, 208 and 264/16; chevron gaps intact; "failed · exit 1" everywhere; result-line variants `✗ 1 · 3m 12s`, `✓ · 41s`, `(cancelled) · 2m 04s`, `exit unknown · 6m 40s`, `Abandoned · 12m` unchanged |
| v10 visual change | Heading only | Confirmed: every page title reads "v10"; nothing else differs from what CHANGES-v9 describes |

## 2. MUST-FIX to reach 9/10

None. The design is at 9.

## 3. Should-fix

1. **SPEC 3.6 / mockup line 132 — only the hung backslash is muted.** At 180 the `\` after `--force-with-lease` is muted, while the in-flow backslashes three lines below it (`--base main \`, `--auto --squash \`) keep full text colour, as do all of them at 208 and 264. In one well the same character is drawn two ways depending on where the line happened to break. Either mute every line-continuation backslash or state in 3.6 that the muted one marks the hang. I would mute them all: they are syntax, not content, and the well gets calmer.
2. **SPEC 3.6 — the hung backslash still has almost no air on its right.** Muting fixed the r8 complaint that it read as part of the token. It still sits about 1px from the well's inner border in the 4x zoom. One more pixel of right padding at 180 would finish it.
3. **Mockup, "Inbox in use" — the two can't-verify rows give different amounts of context.** The Retry row reads "can't verify · web"; the Open row reads only "can't verify". Add the desktop to the Open row as well (it fits: "can't verify · web" is the same length), so the two rows differ only by their button.
4. **SPEC result-line section / app render — the Abandoned header still wraps to two lines** ("Abandoned — did not stop when cancelled; later commands / queue behind it until it ends or the session is stopped"). Carried from r8. The footer already cuts at the dash and the caption says the sentence lives in the tooltip; the header should do the same.
5. **Release gates, carried from r7 and r8.** The rail inside the real window chrome, live motion (thumb slide, count roll, inbox-zero ripple, working arc), and the 1s copy-check timing have not been seen running. These are for the implementation review, not this spec.
6. **CHANGES-v10 §10 says the author viewed states and widths only at the top 1200px, dark.** Nothing was wrong in the parts I viewed, but a round that re-renders all twelve should view all twelve.

## 4. What is already strong

- The three lenses keep one row grammar, so switching lens changes the grouping and nothing else.
- State is carried by shape first and colour second; the greyscale legend rows remain fully readable.
- The approval well at 180px shows a nine-line command with nothing hidden, no flag split from its value, and no backslash on a line of its own.
- The contrast table is computed from the tokens on the page, covers 42 pairs in both themes, and now includes every mark added since r6.
- Narrow widths degrade by rule (icons for labels, stacked buttons, whole phrases dropped) and the 180px renders look designed, not squeezed.
- The "can't verify" split is honest: Retry where a retry can help, Open where only looking can.

## 5. Answers to the open questions in SPEC §13

1. **`USER_PRESENT_MS` (2 min) and the 60s "present again" window:** keep both as provisional constants and tune them from use; nothing in the appearance depends on the values.
2. **B11 for `/claude` (turn start marked by the chat, end from the CLI `result` line; unverified field names and the lock held across the stdin write):** accept for the design; visually the only requirement is that an unknown outcome draws as "exit unknown" or "can't verify" and never as finished, which the renders already do.
3. **One `sm:reconnect` for the caller's manager, then stragglers:** fine; the rail shows one reconnecting state per host either way, so the user sees no difference.
