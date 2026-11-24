SCORE: 8/10

Perspective: senior visual/appearance designer, round 3. Read: SPEC.md v3 §7 and its open questions, CHANGES-v3.md, the mockup.html CSS, and all twelve renders (lenses, app, widths, states, legend, motion, in dark and light). I did not run the page; motion is judged from the CSS and the stills. Contrast figures are checked against my own round-1 and round-2 hand calculations from the theme hex values.

## 1. Verdict

v3 resolves every round-2 must-fix in substance: wrapping is managed, the header breathes at 264 and switches to icons by measurement, badges and pips read in greyscale, and the contrast table now covers the pairs I flagged. With tinted monogram tiles, raised Inbox cards, the open-desktop card and a restrained Inbox-zero flourish, this now has real polish and enough character to answer the brief. It stays at 8 because the renders still show one broken glyph in most figures (the "output flowing" orb draws off-centre), a clipped unseen dot, and one self-contradiction in the width rules that makes the blocked row the one that loses its title. Those are small and mechanical; fix them and I would call it a 9.

## Round-2 must-fixes: resolved or not

| # | Round-2 must-fix | Status | What I saw |
|---|---|---|---|
| 1 | Unmanaged wrapping | Resolved | No line starts or ends on "·" in any render. "beagle-term", "prod-db" and "--force-with-lease" stay whole; the five-line request breaks at spaces and after `/`. Tree rows are two lines at most; ages sit on line 1. "try 3 of 5" stays together. |
| 2 | Header cramped at 264 and at 16px | Resolved | With the filter button moved to the first section line, the three labels have clear padding at 264. At 264 with a 16px font the tabs are icons. |
| 3 | Narrow-width contradictions | Mostly resolved | "paused" no longer truncates (the word is gone; the dashed tag carries it). "nightly-build" is whole at 180 and 208 with the button stacked below. To-review titles wrap to two lines. The toast has its own row and no key hint. Tree titles still elide; see must-fix 2. |
| 4 | Badge and pips colour-only, too small, low contrast | Resolved | 12px orb-shaped badges and five pip shapes hold up in the greyscale strip. Neutral pip and dashed tile border are now solid `--text-subtle`: 5.44:1 dark, 4.60:1 light, which matches my own numbers for that colour. |

Should-fixes taken and confirmed in the renders: parents carry the badge only; Inbox card orbs are static; the jump bar is docked above the footer and covers nothing; path rows get a folder tile; "· seen" is gone; tiles carry a profile tint; the app render shows the whole window including the footer.

## 2. MUST-FIX to reach 9/10

1. **The "working, output flowing" orb renders off-centre (§7.5).** In the lenses renders ("perf-inbox", "add coupon field"), the states renders (first row of Working) and the legend's 1× row, that orb appears as two stacked shapes, taller than its 12px box, where the steady arc beside it is a clean ring. The arc is rotating about the wrong point. The CSS sets `transform-origin: 6px 6px` on `.orb.flow .arc`, and the animated CSS transform also replaces the element's own start-angle rotation, so the likely fix is `transform-box: fill-box; transform-origin: center` on the wrapping group, with the start angle kept on the inner element as §7.5 already says. CHANGES-v3 lists this glyph as fixed and all renders as inspected; it is visible in eight of the twelve.

2. **The age beats the title on the one row that needs its title (§7.1 vs §7.4, §7.7).** §7.1 says titles keep their characters and secondary phrases give way first. §7.4 pins the age to line 1 and says it never shrinks. The renders show which rule wins: at 208 "dotnet watch run" fits but the blocked agent reads "fix the login r…"; at 264 with a 16px font it reads "fix the login redir…". On a non-quiet row, move the age to the meta line after the state word ("needs approval · 4m") whenever the title would otherwise elide. That keeps the blocked row's name whole at 208 and at 264@16px with no new line.

   On the wider question of elision below 264: at the 180px minimum the user chose, end-elision of long command titles ("dotnet watc…") and a long desktop name ("data-migrati…") is acceptable. A monospace rail at 180 holds about 14 characters after the indent and glyph; state words, ages and host tags stay whole; the full title is in the tooltip. I would not ask for more there.

3. **The unseen dot is clipped at the rail's left edge (§7.4).** In To review the blue dot sits about 2px from the edge; in the motion renders it shows as a cut-off sliver beside the orb. Give it its own gutter inside the row padding so it is a whole 6px dot.

## 3. Should-fix

- **To-review row height at 264:** rows run three to four lines ("Refactor auth / middleware / finished · Copilot · web / devbox"). The age and the Settle button take about 50px of line 1, which is what forces the title to wrap. Putting the age on the meta line here too would return most titles to one line.
- **Two timers on the replace-server card:** "22s" (age) in the corner and "Keeps the older server in 38s" below. Drop the age on a card that has an expiry.
- **Unseen badge vs working badge:** a thick blue ring and a blue arc are close at 1×. To-review rows already use a solid dot for unseen; use the same solid dot on the tile.
- **Scope box:** the dashed box ("1 closed desktop isn't watched") is the loudest thing under Inbox zero and competes with the reward state. A plain muted line with the "View" link would do.
- **208 Inbox buttons:** "Replace" and "Keep older" touch their cell edges; the single-column stack could start at 208, not 200.
- **Breadcrumb inconsistency:** rows in one list differ in whether they show the desktop name (acknowledged in CHANGES). Acceptable, but "dotnet watch run api-server" has only about 6px between title and breadcrumb; give it a minimum 12px gap or drop it.

## 4. What is already strong

- Managed wrapping as a rule set, not hand-tuned strings.
- Header that measures its own labels.
- Tinted monogram tiles with shape-coded 12px badges; the collapsed rail reads at a glance.
- The open desktop as a card on the pane's surface, with selection, attention and focus shown together and not blending.
- Inbox cards: raised, full request text in mono, equal-weight decisions, expiry in the warning colour.
- Inbox-zero flourish: one check and two rings, once, never on load, static under reduced motion.
- Greyscale and motion-off strips for orbs, badges and pips; 39 computed contrast pairs with none failing.
- Light and dark are equally finished.

## 5. Answers to the open questions

1. **B6 before or after 2b:** before, if possible. The dashed scope box is the visual price of shipping without it.
2. **`sm:reconnect` fallback vs B4 first:** no appearance stake; the button label is the same either way.
3. **Watched failure as a seen row:** no. It keeps To review short, which is what makes the list feel emptiable.
4. **Daemon-owned marks:** no appearance stake.
