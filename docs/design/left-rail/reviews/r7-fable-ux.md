SCORE: 9/10

## 1. Verdict

v7 holds the 9 and I would ship it. All seven of my round-6 should-fixes landed, each in both the spec and a render. sol UX's must-fix is resolved at the place it was actually broken: a backgrounded command now finishes on `sm:complete`, returns one row, and its block shows the real exit. I found no regression in the lenses, the host model, the Inbox semantics or the keyboard contract. What is left is small wording and feedback polish.

**What I opened this round.**

- **Spec:** `CHANGES-v7.md` in full; `SPEC.md` v7 by targeted search for the changed parts (2.5 completion handler, 3.1 result line, 3.2 Working row, 3.6 well rules and copy glyph, 4.3 scope line, 6.3 focused pinned row, 9.3 E2E rows, 12 phase 1c-i, 13). I did not re-read the full document.
- **Reviews:** all five other r6 files by heading and item title; none in full.
- **Renders viewed:** `app` dark slice 0 and light slice 1; `states` light slices 0, 1 and 3 and dark slice 2; `widths` light slice 4 and dark slice 2.
- **Renders not opened:** `lenses`, `legend` and `motion` in either theme, the other eight `widths` slices, and four `states` slices. The coordinator asked for every render; I did not do that. I looked at the figures where this round's changes are drawn, and my no-regression statement for the three lenses rests on the change log and the spec, not on the v7 lens renders.
- Nothing was run. Keyboard routing, screen-reader output, clipboard behaviour and motion remain acceptance work.

## 2. MUST-FIX to reach 9/10

None.

### sol UX's round-6 must-fix

| Item | Status in v7 |
|---|---|
| Backgrounded work must return when it finishes | **Resolved.** 2.5 now names the right message: `sm:complete` is every real command's ending, and `sm:exec:complete` is only sent for `clear`. `turnIndex.finished` is the first statement of `onSmComplete`, before the route check that used to hold the event for ever. The route falls back to the turn's own process, so the block's header changes from "(backgrounded)" to `✓` or `✗ 3`. The lifecycle table, unit-test row, phase 1c-i and an E2E (`sleep 8`, exit 0 and exit 3, desktop switched, one row, no duplicate after reload) all agree. |

The header change is the right user outcome. A block that says "(backgrounded)" for ever is a small lie today, and the Inbox row and the block now tell the same story.

### My round-6 should-fixes

| # | Item | Status |
|---|---|---|
| 1 | Copy glyph in the well corner | **Done.** A real button, `aria-label="Copy command"`, in the tab order after the decisions, at 180, 208 and 264. Drawn in both themes. The clipboard is proved by reading it in E2E. |
| 2 | `--force-with-lease` whole at 180 | **Done.** The flag is whole; its backslash follows on the next line behind `›`. The two backslash rules that caused the split are deleted. |
| 3 | "1 closed · View" | **Done.** Drawn at 180px. |
| 4 | Result line is a target and `aria-hidden` | **Done** in 3.1: the badge jumps to the header, the line carries the block's menu, and the footer copy is hidden from assistive tech. The specimen now uses the real badge (`✗ 1`, `✓`, `—`, "(cancelled)"). |
| 5 | "Working 4 · 1 can't verify" with Retry | **Done.** Drawn: the section header carries the count, and the row "npm run e2e · can't verify · web" has its Retry. |
| 6 | Settled today with reasons | **Done.** Drawn with three reasons: "by you", "watched", "new turn". |
| 7 | Enter hint on a focused empty pinned row | **Done.** The focused row's button shows the `↵` key glyph. Drawn in "Projects menus". |

## 3. Should-fix

1. **The copy glyph gives no feedback (3.6).** The spec names the button and proves the clipboard, but does not say what the user sees after pressing it. On a card that guards a destructive command, "did that copy?" should not be a question. Swap the glyph for a check for about a second and announce "Copied" once through the live region. Do not use the toast slot; that belongs to Settle and Undo.

2. **The unknown-exit result line is cryptic (3.1).** "— · 6m 40s" is faithful to the header badge, but at the bottom of 288 lines a lone dash reads as a rendering gap. Keep the badge and give it the header's tooltip, or write "exit unknown · 6m 40s" in the footer only.

3. **One outcome, three spellings (3.1, 3.2, 9.3).** The block badge is `✗ 1`, the Inbox row is "failed · exit 1", and the E2E row expects "failed · 3". Pick one form for the Inbox row and use it in the renders and the test text. I would keep "failed · exit 1": the row has no badge glyph to carry the meaning.

4. **Say that agent rows wait for B11 (3.7, 12).** Terminal and command threads ship without the new turn id; agent and task threads need it. The phase table says so, but the user-facing consequence is not stated: until B11 lands, does a finished agent turn create a To-review row or not? State it in 2b-ii so the first build does not look like a bug.

5. **`›\` on its own line at 180px (3.6).** This is the price of keeping the flag whole, and I prefer it to v6. If testing shows people read `›\` as a token, one character less well padding at 180 would fit the pair on the flag's line.

## 4. What is already strong

- **Completion is now honest end to end.** Background a command, walk away, and you get one row with its real outcome, and the block agrees.
- **Uncertainty is visible without being alarming.** "Working 4 · 1 can't verify" with a Retry on the row separates what is known from what is not, in the place a user would look.
- **Settled today explains itself.** "by you", "watched" and "new turn" answer "where did that row go?" in one glance.
- **The request well is trustworthy at every width.** Every character is shown, the dangerous flag is whole, and Copy is one visible button with one home.
- **Task review fails in place.** A failed inventory, a list past its limit, an oversized patch, a file that no longer differs and a failed patch each say what happened and offer the one useful act.
- **Project acts survive a disconnected host.** "Connect prod-db and start a task…" carries the intent through the connect instead of dead-ending in a disabled item.
- **The keyboard path on the empty pinned row is now visible**, not only announced.

## 5. Answers to the open questions

1. **Presence constants (2 minutes, 60 seconds):** keep them internal and clock-injected; both err toward an extra quiet row, and Settled today now shows when the silent rule fired.
2. **B11 for `/claude`:** accept the client-prompted, server-counted turn for now. From the user's side the only requirement is that a stale Undo or Settle never touches a newer turn, which the design guarantees either way; switch to the CLI's own id if its stream carries one.
3. **One `sm:reconnect`, then stragglers:** accept, provided the host shows one pending state until both sessions are usable, as the 1d test asserts.
