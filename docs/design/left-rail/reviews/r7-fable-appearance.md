SCORE: 9/10

## 1. Verdict

v7 holds at 9 with no must-fixes. The one regression from round 6 (tile badges touching the meta line in Projects) is fixed in every Projects render, and each item on this round's list landed as described. The new figures are quiet and consistent with the rest of the rail. I read all twelve PNGs at full resolution in slices; motion is still judged from the CSS and a still frame only.

### What I was asked to check

| Item | Status | Evidence |
|---|---|---|
| Chevron-row gap and badge collisions | **Fixed** | Lens, 180, 208 and 264/16px, both themes: tile-to-text gap is back to 8px, and the needs, working and disconnected badges each clear the text by about 4px. "docs-site" now lines up with the project names above it. |
| Copy glyph in the well corner | **Done** | A muted glyph sits top right in every approval well at every width; only the first line gives way to it. The footer is back to "Snooze · Open" everywhere, so the below-232px exception is gone. |
| Backslash behind `›`, flag whole at 180 | **Done as specified; reads weakly** | `--force-with-lease` is whole at 180 and the next line is `›\`. At 208 and 264/16px the pair fits on one line. See should-fix 1. |
| Result line reuses the real badge | **Done** | `✗ 1 · 3m 12s`, `✓ · 41s`, `(cancelled) · 2m 04s` and `— · 6m 40s`, each matching its header; the short block has none. Both themes. |
| Muted dialog countdown | **Done** | "keeps the older server in 51s" is regular weight and muted beside "Decide later"; the card keeps the bold warn line. |
| Can't-verify Retry | **Done** | "Working 4 · 1 can't verify", with the row carrying the `?` orb, "can't verify · web" and a Retry button. |
| Settled reasons | **Done** | "by you · 1m", "watched · 14m", "new turn · 1h", right-aligned and muted, then "3 more · Show all". |
| Disconnected-checkout menu | **Done** | "Connect prod-db and start a session" and "…start a task…", then "Copy path". See should-fix 3. |
| Multi-checkout chooser | **Done** | Three rows of host, branch and path; the two same-branch checkouts are told apart by path. |
| Focused pinned row | **Done** | Focus ring on the row, and the "New session" button carries a return-key hint. |
| Review-failure states | **Done** | Inventory failure with Retry, the "showing the first 2,000" line, and the three per-file states (too large, no longer changed, couldn't read), each with its own act. |
| Details panel at 180 | **Fixed** | The whole panel shows, ending well above the footer. |
| Regressions | **None found** | Orbs concentric (offset 0.000), separators uniform, one bold shell, 40 contrast pairs with 0 failing in both themes. |

## 2. MUST-FIX to reach 9/10

None.

## 3. Should-fix

1. **The `›\` line at 180px is the weakest line in the well (7.7).** A line holding only a mark and a backslash looks like debris, and it is the lone backslash I raised in round 5, now with a mark in front. It only occurs at the minimum width, so it does not block. I would let the backslash hang in the well's right padding, taking the room from the padding as the chevron rows now do.
2. **`--base main` splits at 180px (7.7).** The long request breaks as `--fill --base` / `main \`, leaving the value on a line of its own with no mark. The stay-together rule appears to cover only single-dash flags. Extend it to a long flag whose value fits on the same line, or indent the orphaned value one step.
3. **The disconnected-checkout menu has no right padding.** "Connect prod-db and start a session" runs to within about 5px of the menu edge while the other menus keep roughly 10px. Widen the menu or shorten the label ("Connect and start a session").
4. **Copy glyph hit area (7.7).** The CSS gives it 18×15px. Keep the drawn glyph that size but pad the target to at least 24px.
5. **`›` versus `↳`.** The author's reasoning for keeping `›` is fine. It remains a one-character change if testing shows it reads as a prompt.
6. **Real chrome and live motion** remain release gates, as before.

## 4. What is already strong

- **Result line:** it is now literally the header's badge plus a duration, in four variants, with no new vocabulary.
- **Approval wells:** every character is visible, breaks are marked quietly, and one copy affordance sits in the same place at every width.
- **Settled today:** each row says why it settled, which makes an Inbox that hides things trustworthy.
- **Failure states:** each says what happened in place and offers one act; none is an empty panel.
- **Projects rows:** leading chevrons, restored gap and aligned titles; the lens now reads as a different kind of tree from Sessions without crowding.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` and the 60s window:** fine as provisional internal constants; an extra quiet row is the cheaper error.
2. **B11 for `/claude`:** no appearance stake; either source of the turn id draws the same row.
3. **One `sm:reconnect`, then stragglers:** no appearance stake, provided the row stays in one pending state until both sessions are usable.
