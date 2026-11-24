SCORE: 8/10

Perspective: senior visual/appearance designer, round 2. Read: SPEC.md v2, CHANGES-v2.md, mockup.html CSS, and all twelve renders (lenses, app, widths, states, legend, motion, in dark and light). Contrast was re-derived by hand from the theme hex values for the pairs I flagged in round 1 and for pairs the in-page table does not list. Motion was judged from the CSS/JS and the filmstrip; I did not run the page.

## 1. Verdict

v2 is a real step up. Quiet rows are blank, the open desktop is a card on the pane's own surface, monogram tiles give desktops an identity, the host tags are neutral, the icon set is drawn for its size, and every text pair I re-checked now clears 4.5:1 in both themes. It finally looks designed, and the Inbox cards and the open-desktop treatment carry genuine polish. What stops it at 8 is finish, not structure: text wraps badly (dangling separators, tokens broken mid-word, orphaned ages), the header is cramped at the default width, two captions claim "nothing is ellipsised" where the render shows ellipses, and the aggregate badge and pips are still colour-only. The "pizzazz" is restrained and competent, not yet memorable.

## Round-1 must-fixes: resolved or not

| # | Round-1 must-fix | Status | What I saw |
|---|---|---|---|
| 1 | Truncation; renders at real widths | Partly | Titles and state words are whole at 264. New wrapping defects replace the old truncation (must-fix 1 below), and at 180 the state word "paused" is cut to "pa…", against §7.7's own rule. |
| 2 | Small coloured text under 4.5:1 | Resolved | State text is now mixed toward `--text-primary`; no opacity dimming on text. My hand checks agree with the table. Two non-text pairs are not in the table (must-fix 4). |
| 3 | Healthy states too loud | Resolved | No green rings, neutral pips, static footer, arc static when steady. The Inbox lens still loops three halos at once (should-fix). |
| 4 | Neutral connected chip | Resolved | Neutral tag with a 6px profile mark; dashed amber/red only when not connected. |
| 5 | Monogram tiles; no active+attention gradient | Resolved | 24px tiles with corner badge; selection, attention and focus are separate and compose cleanly in the states render. |
| 6 | 12px icon set, real cog | Resolved | The cog reads as a cog; the 3× strip shows one consistent set. |
| 7 | Orbs distinguishable in a still frame | Resolved for leaf orbs | The greyscale strip holds up. The tile badge and the pips were not put through the same test and do not pass it (must-fix 4). |
| 8 | Dark card depth; three frames on the selected card | Resolved | Cards sit on `--surface-overlay` with a top highlight; the selected card has one outline. |
| 9 | Prototype the motion | Resolved | Thumb transition, count roll, pulse flash and settle collapse exist in the page; the filmstrip shows the thumb mid-slide with labels still readable. |

## 2. MUST-FIX to reach 9/10

1. **Wrapping is unmanaged (§7.7, §7.4, §3.4).** The same defects recur in every render:
   - Separators dangle at line ends: "failed · exit 1 · api-server ·" then "2m" alone; "task · worker ended ·" then "4 changed · 31m"; "needs approval ·" then "Claude" at 180 and 208.
   - Tokens break mid-word: "beagle-" / "term" in the Inbox where-line at 264; "prod-" / "db" in the host note at 208; "try" / "3 of 5" at 264.
   - The approval command breaks as "--" / "force-with-lease". Splitting a flag from its dashes in the one text the user must read exactly is the worst instance.
   - In Projects at 264 the blocked row runs to three lines with "api-server" orphaned on the third and the age "4m" floating between lines two and three.

   Changes: make each meta segment (separator plus its phrase) a no-wrap unit so a line never ends on "·"; stop breaking at hyphens in names, hosts and flags (break at spaces first, anywhere only as a last resort for one over-long token); keep "try 3 of 5" together; pin the age to line 1; cap a tree row at two lines by dropping the lowest-value segment (the desktop breadcrumb goes to the tooltip).

2. **The header is cramped at the default width (§7.3, §7.7).** At 264 the three labels, count badge, filter button and New button leave about 2px between labels and segment walls; the thumb barely contains "Sessions". In the "264px at 16px font" render the labels touch each other ("Inbox ③Sessions"). It only breathes at 420. Changes: switch tabs to icons when the labels do not fit with at least 8px side padding (measure overflow, not a fixed 232px breakpoint, so a larger font triggers it too), or move the filter button out of the header row so the switcher gets the width.

3. **Renders contradict the spec's and captions' claims at narrow widths (§7.7).**
   - 180: "paused" is cut to "pa…" on the data-migration row. §7.7 says the state word never elides. Drop the word there (the dashed tag already says it) or let the meta wrap.
   - 208 Sessions: "nightly-bu…" loses its title to the Attach button, and "daemon resta…" is cut. Stack the button under the text below 232px, not below 200px.
   - 208 Inbox: the caption says "nothing is ellipsised", but "Refactor auth midd…" is. Came-back titles are single-line; let them wrap to two lines.
   - Undo toast at 264: "Settled "dotnet te… Undo Ctrl+Z". The key hint takes the space the name needs, which is the round-1 pulse-bar mistake again. Move the hint to the tooltip. The toast also sits on top of the "Notification log" link.
   - Extend the 264px fixture test to 180 and 208 for state words, and to toasts.

4. **Tile badge and pips are colour-only, and the badge is too small (§7.4, §7.5).**
   - The badge is about 9px; its "!" is not legible in any render, so "needs" is an orange disc and "working" is a blue disc: identical in greyscale. Pips for quiet, working and needs are all filled circles.
   - This matters most in the collapsed 48px rail, where the badge is the only state signal.
   - The neutral pip is `--text-subtle` at 55%: about 2.6:1 dark and 2.1:1 light by my calculation, and it is not in the contrast table. The "Tile border" row has a target of "≥ 1", which tests nothing; the dashed "not open" tile depends on that 1.7–1.85:1 border.
   - Changes: make the badge 11–12px and reuse the leaf orb shapes (disc with "!", arc, square, slashed ring); give pips shape differences (needs as a ring-with-dot or taller mark); add badges and pips to the greyscale strip; set real targets (3:1) for the neutral pip and the dashed tile border, or state that they are decorative and why.

## 3. Should-fix

- **One signal per fact (§7.1):** a closed blocked desktop ("web") shows an orange inner edge, an orange tile badge and an orange pip. Keep the badge; drop the edge on parents.
- **Halos in the Inbox:** three raised cards each loop a halo. The card already carries the urgency; make the orb static there and keep the loop for tree leaves and the pulse.
- **Jump pill:** "Not open here 3 ↓" floats over the "infra" row and covers its name and host tag. Dock it as a full-width bar above the footer.
- **Monograms for paths:** "/v" and "~" in No repository are noise. Use a folder glyph tile for path-named rows.
- **"· seen" in Came back meta:** the un-bolded title and missing dot already say it; the word is clutter.
- **Inbox zero:** now a plain ring and two lines. It is the one "reward" moment and the place a small flourish is earned (for example the check drawing in once after the last settle).
- **Tile identity:** every non-active tile is the same grey. A faint profile tint on the tile (not the tag) would add character without touching the state palette.
- **App render:** `mockup-app-*.png` is cropped above the footer, so the full-window composition is not actually shown.

## 4. What is already strong

- Open desktop as a card on the terminal's surface with an accent bar and accent tile. In light it visibly ties the rail to the pane.
- Quiet rows: kind glyph, no colour, no motion. The eye goes straight to the orange.
- One consistent meaning for the orange left edge (pulse, card, blocked row).
- Inbox cards: raised, full request in a code well, equal-weight Allow/Deny, age in the state colour.
- Neutral host tags with a small profile mark; dashed border as the second channel.
- Leaf orb set and icon set, verified at 1×, 3× and greyscale.
- Three type sizes as multiples of `--font-size`; the 16px render scales cleanly apart from the header.
- Collapsed rail and peek popover.
- Contrast is computed from tokens over real backgrounds and planned as a unit test.

## 5. Answers to the open questions

1. **Daemon-owned marks:** no appearance stake; per-window is fine for now, as long as the unseen dot is never shown as authoritative across windows.
2. **Default snooze:** "Until it asks again". It is the option that never produces a surprise re-appearance; check the label fits the menu at 180px.
3. **5s threshold:** prefer "the user was not watching when it ended". A time threshold alone will fill Came back with rows nobody needs, and the list's calm is its value.
4. **Forks:** no manual "group with…". Keep them as separate adjacent projects and show the origin owner in the meta line so they can be told apart.
