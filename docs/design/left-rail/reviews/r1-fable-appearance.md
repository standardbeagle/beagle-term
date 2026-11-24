SCORE: 6/10

Perspective: senior visual/appearance designer. Based on SPEC.md, mockup.html (CSS read line by line), both PNG renders, and the app's own tokens (`styles/global.css`, `theme/themes/{dark,light}.ts`, `StateRing.svelte`, `DesktopCard.svelte`, `DockCard.svelte`). Contrast figures below are my own calculations from the theme hex values, not measurements of the render.

## 1. Verdict

The structure is right and the tokens are honest: every colour is a real slot, the orb vocabulary maps cleanly onto `activity-state.ts`, and light mode in particular looks clean. But the renders do not yet deliver the brief's "pizzazz and polish". The rail reads as a tidy VS Code tree, and at its own width it truncates the most important words on almost every row ("Claude w…", "not listed, not", "try 3 …"). Hue and motion are over-spent on healthy and steady states (a column of green rings, profile-tinted chips, perpetual spinners, three animations for one reconnect), which flattens the hierarchy the design depends on. Several small text/colour pairs fail the spec's own AA target, and the mockup contradicts the spec in a handful of places.

## 2. MUST-FIX to reach 9/10

1. **Truncation is the dominant visual defect (§2.4, §5.1, §5.4, §6.3).** The mockup rail is 276px, not the specified 264px default, and still shows:
   - Pulse bar: "3 need you · Claude w…". The `Ctrl+Alt+J` hint takes the space the message needs.
   - Child rows: "Claude · fix the…", "task/perf-spar…", "task/fix-login-re…".
   - Host note: "Reconnecting · try 3 …". The countdown is the part that is lost.
   - Parked: "2 processes still running · d", and "its desktops are not listed, not". The reassurance "not gone" is the part cut off.
   - Inbox `.wh` lines are hard-clipped with no ellipsis ("v0.9.2 → v"), and the prod-db chip in the Broken card is clipped away entirely.
   - Paths end-elide ("~/src/storefront-w") although §5.4 promises middle elision.

   Changes:
   - Move the shortcut hint to the tooltip.
   - Shorten the state column: drop the "ready" text (the quiet state should be absent) and show "4m" beside the needs orb instead of "waiting 4m".
   - Drop the `task/` prefix, since the worktree glyph already says it.
   - Let Parked and note copy wrap to two lines, or rewrite it so the key word comes first ("Not gone · staging unreachable").
   - Give `.wh` a real ellipsis and stop the chip from shrinking.
   - Re-render at exactly 208, 264 and 420px and include those renders. No row may lose its meaning-bearing word at 264px.

2. **Small coloured text fails the spec's own 4.5:1 floor (§7, §4.2, §6.3).** All of these are 10–10.5px:
   - `.row.dim .m` applies 62% opacity to `--text-subtle`, which §4.2 forbids: about 3.0:1 dark and 2.4:1 light. This is the faint "Could not ask staging" meta in the light render.
   - Host chip labels: light cyan about 3.5:1, light amber about 4.0:1, dark purple about 4.1:1.
   - `--intent-warning` text ("4 changed") in light: about 3.3:1.
   - `--intent-error` text ("lost", "unreachable · 2 sessions kept") in dark: about 4.1:1.
   - Light "waiting 4m" on the attention wash: about 4.3:1. The spec's 5.1:1 is against white, not `#f3f3f3` plus wash.

   Changes: dim only the title; keep chip label text at `--text-primary`/`--text-muted` and carry the hue in the border and glyph; make state text 11px/600 or mix the intent colour toward `--text-primary` until it passes. Extend the planned contrast test to these exact pairs, including washed backgrounds.

3. **Healthy and steady states are too loud; alarm states get diluted (§6.5, §6.6, §6.7).**
   - Every `ready` row has a 75% green ring and 70% green pips. The Projects render is a column of green circles. `StateRing` deliberately keeps ready at 30% ("a bright ring on the resting state is indistinguishable from decoration"), and §6.6 itself says "no glow on healthy states". Make ready a neutral hairline ring or a 30–35% green, and neutral pips.
   - `working` spins at 1s forever. A `dotnet watch` at "2h 14m" should not rotate for two hours in peripheral vision, and six watchers means six spinners. Spin only while output is actually flowing, or use a slow 2s+ breathe like `ring-working`; a long-lived running PTY gets a static arc.
   - One reconnect animates three things at once: the chip sweep on every row of that host, the footer dot `blink` at 1s (not in the §6.7 table), and the note. One blocked agent shows three halos: desktop orb, child orb, pulse orb. Rule to add: one looping animation per fact. The halo goes on the leaf row (or the pulse bar when the leaf is off-screen), parents get the static disc, and the footer dot does not blink.

4. **Profile-tinted chips compete with the state palette (§4.1).** In Sessions I count cyan, purple, amber and grey chips beside orange, blue and green orbs and a blue badge: seven hues in 276px. Cyan sits next to the working blue, and a user-chosen orange or red profile would read as an alarm. Make the connected chip neutral (border and text from text slots) with the profile colour confined to the 12px glyph or a 6px dot. Reserve filled or tinted chips for non-connected states. State then owns colour and identity owns one small mark.

5. **Desktops have no identity, and the active row has no more presence than an alert (§5.1, §5.3, §6.6).**
   - Desktop, project and child rows all start "chevron · 12px circle" and differ by half a pixel of type.
   - The collapsed rail has the right idea, a monogram tile with the orb on its corner, and the current `DesktopCard` already has `.card-initials`. The expanded row drops it.
   - Put the same 22–24px monogram tile with the corner orb on expanded desktop and project rows. That gives parent/child hierarchy, continuity between collapsed and expanded, and the one piece of character this design is missing.
   - Active (14% accent) and attention (12% orange) washes are equal in weight. Their gradient goes muddy brown in dark and salmon in light, beside a blue bar, an orange orb and a blue badge. Keep the active row as accent wash plus bar, and express attention only through the orb, the state text and a 2px orange inner edge. No gradient.
   - Fix the spec/mockup conflict on the bar: §5.3 says "inner edge", the mockup puts it on the outer left window edge.

6. **Icons do not hold up at 12px (§6.4).** A 16-grid, 1.5px-stroke icon scaled to 12px has roughly a 1.1px stroke and goes soft.
   - `gear` renders as a sunburst/asterisk in both PNGs and reads as brightness or loading, not Settings.
   - `worktree` reads as a "Y".
   - `shell` and `branch` are smudges in child and meta rows.
   - Draw a dedicated 12px set (1.25px stroke, pixel-snapped) for row glyphs and redraw the gear as a recognisable cog.
   - Decide whether child rows need both an orb and a kind glyph. They cost 38px of prefix. One option is the kind glyph alone when ready, with the orb replacing it only in non-ready states.

7. **The orb set is not distinguishable in a still frame (§6.5, reduced motion).**
   - `working` (28% track with one arc) is very faint in the light render and close to `parked` and `off`.
   - `parked` (1.5px dotted on 12px) is nearly invisible in both renders.
   - Since reduced motion freezes everything, the static shapes must carry the state alone. Give working a heavier 270° arc with a visible gap, and parked a clear dashed ring or a pause glyph.
   - Include a reduced-motion or greyscale legend render as proof.
   - The Broken "reconnecting" card pairs a grey slashed orb with an amber spine. Pick one severity signal.

8. **Inbox card depth is inverted in dark, and the selected card has three frames (§6.6 item 5).**
   - Dark: cards are `--surface-base` on a `--surface-raised` rail, so "Needs you" cards are sunken wells in the terminal's own colour while Finished cards are flat. That is the opposite of "urgency has depth". In light they are correctly raised. Use `--surface-overlay` plus the top highlight for needs cards in dark.
   - The selected card stacks an orange spine, an orange border and an offset 2px blue outline. Drop the tinted border when focused, or use an inset ring.

9. **Motion is specified but not shown (§6.6 items 1 and 6, §6.7).** The thumb slide, count roll, pulse flash and lens cross-fade carry a third of the "pizzazz" list and none exist in the mockup: the thumb is a background swap. Prototype them in mockup.html so they can be judged. They are the cheapest polish in the spec and the most likely to be cut.

## 3. Should-fix

- **Type scale (§6.3):** five sizes inside 2.5px (10, 10.5, 11, 12, 12.5) give almost no hierarchy by size. Collapse to three steps (about 12 / 11 / 10) and let weight and colour do the rest. State the multipliers of `--font-size` (14px), not px.
- **Unread badge (§5.1):** the blue-grey `intent-info` pill ("2", "5") has no entry in the token or typography tables, and it sits beside an orange count that means something different. Define it or drop it.
- **Copy consistency:** "4 running", "2 proc", "3 processes" and "2 sessions" appear for the same concept.
- **Hover actions (§5.3):** in the mockup's hover variant the actions replace the host chip, not just the badge. That hides connection state at the moment of interaction. Keep the chip.
- **Collapsed rail (§2.4):**
  - Corner orbs at −5px straddle the 3px gap and touch the next tile.
  - `.mono.active.attn` gives an orange border inside a blue glow.
  - The Inbox count floats detached from its icon.
  - The footer shows three dots where the full rail shows four.
- **Context menu:** the highlighted item is solid accent with white text, the heaviest element on screen. Check it against the existing `ContextMenu.svelte` treatment so it does not introduce a second menu style.
- **Host note:** an amber left rule plus wash under an amber dashed chip says the same thing twice in the same colour. A quieter neutral note with coloured links would let the chip carry the hue.
- **Pip strip:** this is the signature element and it is 6px dots at 10.5px meta scale. It could take 7–8px with a 4px gap and still be quiet.
- **Empty state:** the check ring's green radial gradient is the only decorative gradient in the design. Fine, but it is the one "healthy glow" §6.6 says not to have.

## 4. What is already strong

- All colours are existing slots or `color-mix` derivations, and `--accent-orange` is the same alarm colour `StateRing` and the tab flash use.
- Shape-plus-colour orb vocabulary, with chip border style (solid, dashed, dotted) as a second channel.
- Section headers with hairline rules, the guide line for children, the 4px grid and the radius scale are all coherent.
- Light theme: white thumb on a grey track, white cards on `#f3f3f3`, and a legible count badge.
- The connection strip and popover are compact, calm and well proportioned.
- Inbox zero with the ambient box is the most polished screen in the set.
- Reduced-motion intent (hold the loud frame, never remove the signal) matches `StateRing`'s stance.

## 5. Answers to the designer's open questions

1. **Task inbox reading:** fine visually. But tasks currently look identical to processes apart from a "Y" glyph; if tasks matter to the brief, give the task row a real status chip and a legible icon.
2. **Inbox vs notification drawer:** keep both, but build them from one card component so the app does not grow two notification styles.
3. **Pinned projects:** derived-only is right for v1. If pinning comes later, a pinned-but-empty project needs its own quiet row style, not a dimmed live row.
4. **Key bindings:** no appearance objection. Do not print the shortcut inside the pulse bar; put it in the tooltip.
5. **`--on-attention`:** make it a real slot (falling back to a computed black/white pick). The mockup already hand-sets it per theme, and a custom theme with a pale attention colour would produce an unreadable badge.
6. **Snooze persistence:** acceptable, provided the "Snoozed n" row is always visible so nothing looks lost.
7. **Width:** 264px is not enough for the rows as drawn in a monospace UI; even 276px truncates. Either fix density (must-fix 1) or default to about 288px. I cannot endorse the 208px minimum until there is a render at 208px.
