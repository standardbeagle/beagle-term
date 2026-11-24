SCORE: 9/10

## 1. Verdict

v8 holds at 9 with no must-fixes. All four of my round-7 should-fixes that could be drawn were handled, and the copy check state is drawn too. "exit unknown" reads correctly, "failed · exit 1" is spelled one way in every render, and I found no regressions. I viewed all twelve PNGs at full resolution in slices; motion and the 1s copy feedback are still judged from the CSS and still frames only.

### What I was asked to check

| Item | Status | Evidence |
|---|---|---|
| Hanging backslash at 180 | **Fixed, with no clearance** | `--force-with-lease\` is one line; the `›\` line is gone. The backslash sits against the well's inner edge in both themes, as CHANGES-v8 section 4 states. At 208 and 264/16px the pair fits with a space. See should-fix 1. |
| `--base main` kept together | **Fixed** | At 180 the long request reads `&& gh pr create` / `--fill` / `--base main \`. At 208 and 264/16px it is `--fill` on the first line and `--base main \` on the next. |
| Disconnected-checkout menu padding | **Fixed** | The menu is wider; "Connect prod-db and start a session" now has the same right padding as the other menus, in both themes. |
| Copy hit target | **Fixed** | The glyph stays 18×15 and an `::after` inset of 5/3/4/3px makes the target 24×24. The focus ring at 180 is drawn around the glyph and clears the first line of text. |
| Copy check state | **Drawn** | At 180 the first card shows a green check in the glyph's box, with no layout shift. See should-fix 2. |
| "exit unknown" result line | **Done** | The header keeps `—`; the footer reads "exit unknown · 6m 40s", muted, one line. The Abandoned block's footer is cut to "Abandoned · 12m" while the header keeps its sentence. |
| "failed · exit 1" spelling | **Consistent** | Lenses, widths at 180, 208, 264/16px and sans-serif, states and motion all read "failed · exit 1 · 2m". The shell row's "last command failed · exit 1" matches. The terminal badge stays `✗ 1`, which is the app's own badge and correct. |
| Regressions | **None found** | Projects badges still clear the text, orbs are concentric (offset 0.000), separators are uniform, one shell is bold, and contrast is 40 pairs with 0 failing in both themes. |

## 2. MUST-FIX to reach 9/10

None.

## 3. Should-fix

1. **The hung backslash has no air on either side (3.6, 7.7).** At 180px it touches the last letter of `lease` and the well's border. It is legible and far better than the `›\` line, and it only occurs at the minimum width. If one more pixel can be found (for example from the well's border radius side, or by tightening the hung glyph's left bearing), put it between the word and the backslash, so it does not read as part of the token.
2. **The copy check's colour is not in the contrast table (7.3).** The check uses the "finished" green on the well's surface, a pair the table does not list; "finished text" is measured on the rail background. Add the row so the 40-pair claim covers it.
3. **The Abandoned header wraps to two lines in the terminal specimen.** This is the app's existing badge text, as the author notes, and outside the rail. It is worth a separate look when the result line ships, because the two-line header beside a one-line footer is the one place the pair looks unbalanced.
4. **Real chrome, live motion and the 1s copy timing** remain release gates in the spec.

## 4. What is already strong

- **Approval wells at 180px:** every character is visible, no line is debris, flags keep their values, and copy has a visible state and a reachable target.
- **Result line:** five variants now (failed, passed, cancelled, unknown, abandoned), each one line, each derived from the header.
- **One vocabulary:** "failed · exit 1" everywhere in the rail, with the terminal's own badge left alone.
- **Carried over:** Projects rows, Settled reasons, failure states in place, both themes, and a contrast table that still passes.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` and the 60s window:** fine as provisional internal constants; an extra quiet row is the cheaper error.
2. **B11 for `/claude`:** no appearance stake, provided an unknown turn state draws as the existing "can't verify" row and not as Working.
3. **One `sm:reconnect`, then stragglers:** no appearance stake, provided the row stays in one pending state until both sessions are usable.
