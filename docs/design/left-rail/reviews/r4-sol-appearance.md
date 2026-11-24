
> plan · gpt-6.1-sol-fast

I’ll review the v4 renders and CSS against the spec, earlier must-fixes, and BeagleTerm’s current visual language, then give a visual-design verdict.
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
✱ Glob "test-results/sidebar-design/**/*" 0 matches
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/reviews
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/SPEC.md [offset=500, limit=650]
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/mockup.html [limit=240]
→ Read test-results/sidebar-design/SPEC.md [offset=1011, limit=250]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
⚙ slop-mcp_search_tools {"query":"image crop resize","limit":5}
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/mockup.html [offset=241, limit=220]
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/mockup.html [offset=461, limit=300]
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
The round-3 appearance fixes are visible in v4: the working arcs are concentric, unseen dots have their own gutter, and narrow request wells preserve flags. The hierarchy is also stronger in both themes. I’m checking the remaining typography and motion details against the app’s styles before setting the score.
→ Read .claude/rules/svelte-component-patterns.md
→ Read .claude/rules/no-dom-state.md
→ Read src/BeagleTerm.Frontend/src/lib/components/StateRing.svelte [limit=230]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopCard.svelte [offset=300, limit=250]
→ Read src/BeagleTerm.Frontend/src/styles/global.css [limit=165]
→ Read src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts [limit=120]
→ Read src/BeagleTerm.Frontend/src/lib/theme/themes/dark.ts [limit=120]
SCORE: 9/10

## 1. Verdict

V4 closes the appearance defects that held v3 at 8: the working orb is concentric, unseen dots are intact, ages yield to important titles, and narrow approval cards preserve command tokens. The result feels like a designed BeagleTerm workspace navigator: clear parent identity, quiet routine work, deliberate attention states, and enough character from the tiles, segmented header, and small transitions to satisfy the polish brief. I would ship this visual direction; integration with the real terminal and right dock still deserves a final visual check.

This assessment covers the spec, three change records, all round-1–3 reviews, research, twelve PNGs, mockup HTML/CSS/JS, current sidebar, and supporting theme/component styles. Motion was assessed through code and supplied frames, rather than live playback.

## 2. MUST-FIX to reach 9/10

None from the appearance perspective. The previous appearance must-fixes are substantively resolved:

| Earlier finding | What v4 actually supplies |
|---|---|
| **Off-centre working arc — §7.5** | The animation now targets an outer `<g>`; the inner circle retains its start-angle transform. Both legends show concentric fixed-angle frames through a revolution. |
| **Age taking space from blocked titles — §§7.4, 7.7** | `fitAge()` moves the age into metadata when the title overflows, and the needs-you row gains wrapping room. This addresses the actual narrow-layout problem rather than merely shortening the fixture. |
| **Clipped unseen dot — §7.4** | `.it` has a dedicated 10px gutter containing the 6px dot. The motion render also shows complete dots. |
| **Broken flags and cramped narrow wells — §§3.6, 7.7** | Below 232px, request text and decisions span the card’s content width. Tokens use `white-space:nowrap`; overflow belongs to the request well. Decisions stack below 216px. |
| **Weak type hierarchy — §7.3** | Parent headings now use 600, active headings 700, ordinary children 400, and unseen/card titles 700. The implementation matches the specified hierarchy. |
| **Loud scope box — §4.3** | The notice is plain footer text outside the scroller, with a restrained dividing rule. It no longer resembles an unresolved warning or drop target. |

Earlier fixes also remain intact: visible failed-cross and attention-mark glyphs, neutral host tags, shape-coded badges/pips, measured icon-tab switching, and separate selection, attention, and focus treatments.

## 3. Should-fix

1. **Close the whole-app visual proof — §7; `mockup-app-*`.**  
   The terminal and right dock remain substantially quieter schematic stand-ins. Show the rail beside representative real output, an agent chat, and populated dock cards in both themes. Check that the left rail’s stronger weights and additional surfaces remain balanced when the rest of BeagleTerm is equally busy. This earlier should-fix remains open, as `CHANGES-v4.md` acknowledges.

2. **Keep flag/value pairs together when practical — §§3.6, 7.4.**  
   Individual tokens are correctly preserved, but the long-request example can leave `-H` on one line and its value on the next. Treat short option/value pairs as preferred wrapping units when they fit; allow them to separate when necessary. This is a command-reading refinement, not grounds to reopen the fixed token-breaking issue.

3. **Add a non-monospace interface-font specimen — §§7.2–7.3, 7.7.**  
   The app supports a separate `--font-ui`, but all supplied specimens use the mono default. Show one sans-serif UI example with commands and request text explicitly retaining `--font-mono`. Check title weights, monograms, tab fitting, and metadata baselines—the design should retain its character under the typography preference the app already exposes.

4. **Preserve the distinction between quiet and fine print — §7.3.**  
   The 11.2px essential metadata is workable, but Projects still approaches a fine-print texture in long expanded groups. Keep the stronger parent headings and inter-group breathing room during implementation; do not recover density by shrinking metadata or dimming it further. The light-theme metadata contrast has little spare margin.

5. **Do one live motion-quality check — §§7.5–7.6.**  
   The corrected geometry and reduced-motion rules are credible. Playback should still confirm that the 1.1s flowing arc, leaf halo, and count/arrival transitions feel calm together in a busy rail. The current evidence establishes the mechanics more strongly than their combined peripheral effect.

## 4. What is already strong

- **Hierarchy:** 24px parent tiles, restrained guides, stronger headings, and lighter child rows make the tree easy to parse.
- **Colour discipline:** profile colour is subordinate to semantic state; healthy work no longer forms a competing column of green indicators.
- **Both themes:** light mode has intentional surface separation, while dark mode gives actionable cards appropriate prominence without drop-shadow stacking.
- **State composition:** current selection, keyboard focus, and attention remain distinguishable on the same row.
- **Inbox finish:** ages on metadata lines, intact unseen dots, resting Settle controls, stable decision grids, and dedicated toast space feel carefully composed.
- **Appropriate pizzazz:** identity tiles, the sliding segment, and the brief Inbox-zero reward provide personality through useful interaction rather than decoration.
- **Host presentation:** attaching identity to work and putting inventory in the connection popover directly improves the sidebar’s visual coherence.

## 5. Answers to the open questions

1. **Two-minute presence threshold:** reasonable starting default; avoid adding a setting initially, and keep any resulting returns visually quiet rather than treating inactivity as an alarm.
2. **First-manager reconnect, then stragglers:** no appearance preference on the mechanism; maintain one stable pending treatment and avoid multiple reconnect indicators flashing independently.
3. **Preference records versus a dedicated table:** no appearance preference, provided unseen/settled styling remains consistent and save failures use the specified single footer message.
4. **“Decide later” for credentials:** keep v4’s omission; one clear modal presentation with Cancel is visually cleaner than adding another deferred credential state.

