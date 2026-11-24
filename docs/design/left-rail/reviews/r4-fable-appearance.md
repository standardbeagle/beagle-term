SCORE: 9/10

## 1. Verdict

v4 clears the bar: all three of my round-3 must-fixes and both of sol's are fixed in the renders, not only in CHANGES-v4. I checked all twelve PNGs, with the tall ones (widths, states) cropped to full resolution. The rail now has a clear type hierarchy, quiet healthy rows, shape-coded state and narrow layouts that degrade in a deliberate order, and it fits BeagleTerm's monospace language in both themes. What is left is finishing work, listed under should-fix; none of it would stop me shipping. Motion is still judged from CSS and frozen frames only, because the page was never run.

### Round-3 must-fixes, checked against the renders

| Must-fix | Status | Evidence |
|---|---|---|
| Mine 1: working orb off-centre | **Resolved** | `.orb .spin{transform-box:fill-box;transform-origin:center}` on the outer group. The legend's ten frames (0° to 315°, 1× and 4×) are concentric in both themes, as is every flowing orb in lenses, widths, states and app. |
| Mine 2: age beats the title | **Resolved** | Sessions at 264: "fix the login redirect" whole with "4m" on line 1. At 208: the title wraps whole and the meta reads "needs approval · 4m". At 264/16px: one-line title, "needs approval · 4m · Claude". Projects at 264/16px behaves the same. |
| Mine 3: unseen dot clipped | **Resolved** | The dot is whole in its own column in every Inbox render, and seen rows keep the same orb alignment. |
| sol 1: concentric arc | **Resolved** | Same evidence as mine 1. |
| sol 2: narrow approval cards | **Resolved** | At 180 and 208 the well, where-line and buttons span the card, and decisions stack. `--force-with-lease`, `--fill`, `--squash` and `--auto` are never split. `X-Deploy-Token:$STAGING_…` is clipped by the well with a thin scroll bar under it, at 180, 208 and 264/16px. |

The new renders hold up:
- **Projects at 180:** the two `storefront-w…` projects are still told apart by "acme" and "jdoe (fork)", and the two checkouts by path.
- **Focused Settle at 208:** the focus outline, unseen dot and Settle button coexist without collision.
- **Scope line:** now plain muted text in the fixed footer, the right weight for standing information.
- **Type weights:** the page matches the 7.3 table (parent 600, open 700, child 400, unseen and card titles 700), and the hierarchy reads at a glance in the Sessions lens.
- **Contrast:** 39 pairs, 0 failing in both legend tables. The thinnest margins are light "row meta (rest)" at 4.60 and light "orb: stalled" at 3.28 against a target of 3.

## 2. MUST-FIX to reach 9/10

None. The should-fix items below need to be closed during implementation for the result to stay at 9; items 1 and 2 are places where the mockup contradicts its own spec.

## 3. Should-fix

1. **Two separator rhythms in one meta line (7.4).** Phrase separators are tight ("12m · Copilot", "lost · 1h"), but separators typed inside a phrase are a full character cell wider ("failed  ·  exit 1 · 2m", "this PC  ·  main", "devbox  ·  feat/checkout"). The first To-review row of every Inbox render shows both on one line. Make "exit 1" its own phrase, or give literal separators the same metrics.
2. **A meta phrase is cut mid-word at 180 (7.4, 7.7).** Projects at 180 shows "opencode worki…". 7.4 says a phrase that does not fit is dropped whole, and 7.7 says state words are never cut. Drop "opencode" and keep "working", as the row above does with "Claude working". At the same width the `/var/lib/pos…` path row elides; at 208 it is `/var/lib/postgre…`, which conflicts with "no project name elides at ≥ 208" if path rows count as project names. Say which rule applies.
3. **The scrolled-token cue is too far from the clipped text (3.6, 7.4).** In the long request the only sign that `$STAGING_…` continues is a thin bar at the bottom of a 13-line well, several lines below the clipped line. Add a short fade or a "›" at the right edge of the clipped line. This is a security-relevant request the user is approving, so it should be obvious that there is more to read.
4. **`-H` is stranded from its value (admitted in CHANGES-v4 section 7).** Keep a short flag and its argument together when the pair fits on the next line; otherwise indent the value as a continuation, which the well already does.
5. **Inbox zero states the scope twice (4.3).** The fuller sentence in the body and the one-line footer both appear, each with its own "View" link, about 150px apart. Hide the footer line while the fuller sentence is on screen.
6. **Two bold `pwsh` rows in the Projects lens (7.3).** Bold is reserved for "open / current", yet both the beagle-term and storefront `pwsh` rows are 700. Only the focused pane's shell should be.
7. **To-review rows are still three lines when the where-line wraps (7.4).** At 264, "Refactor auth middleware" wraps "devbox" alone onto a third line. Drop the lowest-priority where-phrase rather than wrapping a single word.
8. **Needs-you leaf at 180 is four lines.** The meta breaks as "needs approval" then "4m · Claude". This is acceptable at the minimum width, but dropping the agent name there would save a line.
9. **Fixture drift in the footer.** The approval strip and motion view show "4 hosts c…" and "4 hosts conne…", where 7.7 says the footer shows the host name only below 232. Use one fixture so the rule is demonstrated.
10. **Unseen dot at the focus outline.** In the focused row at 208 the dot sits about 2px inside the outline. Add 2px to the gutter, or inset the outline.
11. **Real chrome is still schematic (sol's item, declined).** The reason given (no builds this round) is fair. Balance against the real terminal and right dock should be the first visual check once phase 1a mounts.

## 4. What is already strong

- **State vocabulary:** nine shapes that survive greyscale and 12px, one orb grammar shared by leaves, tile badges and pips, and a solid accent dot that now means "unseen" everywhere.
- **Restraint:** quiet rows are blank, the orange edge sits on the actionable leaf only, and there are no drop shadows or boxed notices.
- **Wrapping contract:** titles outrank ages and breadcrumbs, the needs-you leaf is never elided, and flags stay whole. The page measures most of this itself (centre offset 0.000, broken flags 0).
- **Both themes:** light reads as designed, not inverted. Cards lift correctly in each theme.
- **Pizzazz without gimmicks:** the sliding lens thumb, count roll, one-shot pulse, 600ms Inbox-zero flourish and the toast's own row and progress line.
- **Collapsed rail:** 48px with full-size badges and a peek that repeats the row's own anatomy.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` (2 minutes):** a sensible default. Keep it a constant for now; it only decides whether an unseen dot appears, and a setting adds a control nobody will find.
2. **One `sm:reconnect`, then stragglers:** no appearance stake, provided every path shows the same pending card ("try 3 of 5"), then success or failure, with no second spinner per manager.
3. **Preference row per mark versus a table:** revisit with B5. Visually it only matters that two windows never disagree about an unseen dot.
4. **"Decide later" on the credential dialog:** agree with no. The card's single "Show dialog" act is cleaner than a second deferred state.
