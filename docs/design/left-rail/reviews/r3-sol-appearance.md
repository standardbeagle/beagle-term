
> plan · gpt-6.1-sol-fast

I’ll review the version 3 spec, mockup, and renders against the earlier must-fixes, focusing on visual quality and fit with BeagleTerm.
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
✱ Glob "test-results/sidebar-design/**/*" 0 matches
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/SPEC.md [offset=647]
→ Read test-results/sidebar-design/mockup.html [limit=240]
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read .claude/rules
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup.html [offset=241, limit=470]
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read src/BeagleTerm.Frontend/src/styles/global.css [limit=155]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopCard.svelte [offset=300, limit=250]
→ Read src/BeagleTerm.Frontend/src/lib/components/StateRing.svelte [limit=215]
→ Read src/BeagleTerm.Frontend/src/lib/theme/themes/dark.ts [limit=125]
→ Read src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts [limit=125]
Most earlier appearance fixes are visible in v3: the glyphs render correctly, parent attention framing is quieter, enlarged-font headers switch to icons, and toasts have their own space. The main remaining issue is the narrow Inbox: its request-text CSS can still split flags, and the cards become very tall. The permanent scope notice also looks more like a warning box than quiet footer context.
→ Read test-results/sidebar-design/mockup.html [offset=694, limit=40]
SCORE: 8/10

## 1. Verdict

V3 is close: the monogram tiles, quiet healthy rows, restrained surfaces, and host identity attached to work give the rail a coherent visual language that fits BeagleTerm. Most previous appearance must-fixes are genuinely resolved in the HTML and renders, including the failed glyph’s cross, shape-coded badges and pips, enlarged-font header adaptation, stable decision-button grids, and separate selection, attention, and focus treatments. Two finishing defects remain below a proud-to-ship 9: the animated working orb is visibly misregistered, and narrow approval cards still break the request-text wrapping contract.

*Reviewed the v3 artifacts, all twelve supplied renders, both earlier review rounds, change records, research, current sidebar, and supporting styling. Motion findings below come from the rendered frames and CSS/JS inspection.*

## 2. MUST-FIX to reach 9/10

1. **Keep the working arc concentric throughout its animation. — §§7.5–7.6**

   In both `mockup-legend-dark.png` and `mockup-legend-light.png`, **Working, output flowing** appears as two offset rings; **Working, steady** remains concentric. This makes the animated symbol look like a different state rather than the moving version of the same glyph.

   The claimed round-2 fix is incomplete: §7.5 describes an animated wrapping `<g>`, but `ORB.working` still places `transform="rotate(-60 6 6)"` on the same `.arc` circle whose transform the CSS animation controls.

   **Change:** animate an outer `<g>` around the arc, leaving its initial angle on the inner circle. Verify that the track and arc share one centre throughout a complete revolution, including actual-size, reduced-motion, and dormant examples. The failed cross and attention foreground are fixed; this remaining part of the earlier glyph/motion must-fix is not.

2. **Finish narrow approval-card composition without breaking flags. — §§3.6, 7.4, 7.7**

   The 180px Inbox still squeezes the request well into the space remaining after the glyph column and card padding. The supplied `--force-with-lease` token exceeds that well’s usable width, and `.tk { overflow-wrap:anywhere }` allows it to split internally. That directly contradicts “never inside a flag”; adding word wrappers has not fully resolved the earlier request-wrapping must-fix.

   The same geometry produces extremely tall narrow cards, with substantial horizontal space reserved for a glyph beside content that needs it more.

   **Change:** below 232px, let the request well span the card’s full content width, independently of the title’s glyph column. Keep flags intact; specify a deliberate treatment for tokens longer than even that width, such as horizontal scrolling confined to the code well. Preserve the stable decision grid. Demonstrate the short and long approval requests at 180px, 208px, and 264px/16px, with no internally broken flags or detached continuation characters.

## 3. Should-fix

- **Make the permanent scope notice quieter. — §§4.3, 7.1**  
  The dashed `.scope` box looks like an unresolved warning or drop target in both themes. Its contrast is appropriate, but its framing gives routine scope information disproportionate prominence. Use an unboxed footer note, with “1 closed desktop isn’t watched · View” as the meaningful second line. Keep the limitation visible.

- **Make the type hierarchy match the specification. — §§7.1, 7.3**  
  The spec promises 600/700 title weights, while `.row.par .t` uses 500 for ordinary desktop and project headings. Settle on one explicit hierarchy: stronger parent titles, regular child titles, subdued metadata, and bold reserved for active/unseen emphasis. Avoid making more rows bold merely to compensate for density.

- **Complete the claimed narrow-width proof. — §7.7**  
  Projects is rendered at 208px and 264px/16px, but not at 180px. The narrow Inbox figures also do not visibly demonstrate a focused row with its Settle control. Add those cases before describing the entire responsive contract as demonstrated.

- **Show the rail against representative existing app chrome. — §7 visual evidence**  
  The app renders now include the bottom status bar, resolving the previous cropping objection. The terminal and right dock remain schematic, however, so balance with the actual app is still only provisionally established. A composition using representative terminal output and real dock styling would close that earlier review item.

- **Tighten the Inbox-zero animation timing. — §7.6**  
  The specified flourish is 600ms; the outer ripple currently lasts 900ms plus its delay. Use one timing definition. The reward should feel quick and precise.

## 4. What is already strong

- **Parent identity and hierarchy:** monograms connect expanded and collapsed navigation; folder tiles appropriately replace path monograms.
- **Attention restraint:** parent edges are gone, Inbox orbs are static, and healthy rows leave visual space for exceptions.
- **Both themes:** the copied surface and text tokens match the inspected theme files; light mode feels intentional rather than inverted.
- **State silhouettes:** the failed cross, attention mark, larger tile badges, and neutral shape-coded pips materially improve still-frame and greyscale recognition.
- **Responsive header:** moving Filter out of the header and measuring label fit resolves the previous cramped enlarged-font treatment.
- **Useful polish:** the sliding lens thumb, dedicated toast space, docked jump bar, equal-weight decisions, and visible Settle controls add character through interaction rather than decoration.

## 5. Answers to SPEC.md’s open questions

1. **B6 timing:** Prefer before 2b; a recurring “closed desktops aren’t watched” disclaimer weakens the otherwise confident visual promise of Inbox zero.
2. **Reconnect fallback:** No appearance objection to the fallback, provided every path produces the same pending, success, and failure presentation.
3. **Watched failures:** Keep v3’s exclusion; retain the red failure treatment at its source without adding another visual obligation to the Inbox.
4. **Daemon-owned marks:** Yes, once two windows are common; contradictory unseen dots and settled rows would undermine visual trust.

