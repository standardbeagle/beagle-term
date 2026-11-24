
> plan · gpt-6.1-sol-fast

→ Read test-results/sidebar-design
→ Read C:/Users/dev/.agents/skills/agnt/SKILL.md
→ Read test-results/sidebar-design/reviews
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/mockup.html [limit=2000]
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-lenses-light.png
→ Read test-results/sidebar-design/mockup-widths-dark.png
→ Read test-results/sidebar-design/mockup-widths-light.png
→ Read test-results/sidebar-design/mockup.html [offset=536, limit=220]
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte [limit=1100]
✗ Read src/BeagleTerm.Frontend/src/lib/styles/global.css failed [limit=210]
Error: File not found: C:\Users\dev\work\beagle-term\src\BeagleTerm.Frontend\src\lib\styles\global.css
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-legend-light.png
→ Read test-results/sidebar-design/mockup-legend-dark.png
→ Read test-results/sidebar-design/mockup-states-light.png
→ Read test-results/sidebar-design/mockup-app-dark.png
→ Read test-results/sidebar-design/mockup-motion-light.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read test-results/sidebar-design/mockup-motion-dark.png
✱ Glob ".claude/rules/*" 0 matches
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopCard.svelte [offset=300, limit=260]
→ Read .claude/rules
→ Read src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts [limit=140]
→ Read src/BeagleTerm.Frontend/src/lib/theme/themes/dark.ts [limit=120]
✱ Glob "**/global.css" in src/BeagleTerm.Frontend/src · 1 match
→ Read .claude/rules/svelte-component-patterns.md [limit=130]
→ Read .claude/rules/no-dom-state.md [limit=100]
→ Read src/BeagleTerm.Frontend/src/styles/global.css [limit=160]
→ Read src/BeagleTerm.Frontend/src/lib/components/StateRing.svelte [limit=200]
SCORE: 8/10

## 1. Verdict

V2 is a substantial visual improvement: the monogram tiles establish hierarchy, healthy rows are quieter, and both themes now feel recognisably BeagleTerm without inheriting the current sidebar’s clutter. Most round-1 appearance fixes are genuinely present, including neutral host tags, readable state text, separate selection/focus treatments, real-width examples, and a sliding lens thumb. However, several “Done” claims exceed the visual proof: the failed glyph loses its cross, the enlarged-font header is cramped, Projects still sacrifices names to breadcrumbs, and motion/accessibility states are incompletely represented. I would approve this direction, but require the following finishing pass before calling it a proud-to-ship 9.

## 2. MUST-FIX to reach 9/10

1. **Make the state glyphs render as specified. — §§7.2, 7.5; round-1 glyph fixes remain partial**

   In both legend renders, **Failed / lost is a blank filled square**, including at 3× magnification—not the promised square with an ×. The light Needs-you glyph also has a black exclamation mark despite the specified white `--on-attention`.

   The HTML explains the mismatch: `.orb .on` and `.orb .onf` depend on descendant selectors reaching paths instantiated through SVG `<use>`. The same arrangement makes `.orb.flow .arc` an unreliable implementation of the promised rotating arc.

   **Change:** put foreground paint directly on the symbol paths using inherited custom properties, or render the SVG paths inline. Animate an actual rendered element. Re-render the actual-size and greyscale legends with the cross visible and the intended attention foreground; include those internal foreground/background pairs in the contrast proof.

2. **Finish responsive typography across the header and Projects, not just Sessions. — §§7.3, 7.7**

   The default Sessions example is much better, but the remaining stress cases contradict the blanket readability claim:

   - In Projects, `dotnet watch run` crowds directly against its trailing `api-server` breadcrumb. Navigation context consumes space needed by the work’s name.
   - The **264px / 16px-font** example retains three labelled segments in a header whose available width has not grown. The labels and Inbox count feel packed together rather than deliberately spaced.
   - At 208px, `nightly-build` still truncates because Attach keeps its full width; the button-stacking breakpoint only applies below 200px.
   - Projects has no narrow-width or enlarged-font proof, explicitly acknowledged in `CHANGES-v2.md`.

   **Change:** let trailing breadcrumbs move below the title or disappear before names truncate; stack not-open actions according to available content width; make the labelled-tab breakpoint account for font size. Demonstrate all three lenses at 208px and 264px, including 16px UI text. Preserve the coordinator’s 180px minimum, but make its compromises deliberate.

3. **Give Inbox cards a more economical, stable internal layout. — §§3.4, 7.3–7.4**

   At 264px, the first approval card occupies roughly 200px vertically for a short command. Its where-line breaks `beagle-term` across lines, and the action area becomes two loosely distributed rows. At 208px, “Keep older” drops beneath Replace, while Allow/Deny use a different arrangement. The result is readable but feels like flex wrapping rather than finished composition.

   **Change:** define explicit card zones: title/age, origin, request, decision row, secondary navigation row. Keep Allow/Deny and Replace/Keep older in stable paired positions; give secondary actions a consistent alignment. Wrap origin text at meaningful separators before breaking repository names. Preserve full command text and equal decision-button emphasis.

4. **Remove the remaining duplicated attention framing. — §§7.1, 7.4**

   The colour-gradient problem is resolved, but the closed `web` row still repeats one blocking fact as an orange outer edge, a tile badge, and an orange child pip. The project parent similarly wears an orange edge and tile badge while its expanded child supplies another edge and halo. This contradicts §7.4’s statement that parent-row attention is “the tile badge only.”

   **Change:** reserve the orange edge for the actionable leaf/card. Use the parent badge for aggregate attention and suppress the redundant parent edge. Either omit the matching needs pip or make the pip strip a quieter secondary detail. Show active + attention + keyboard focus together on the **same** desktop row; the current states sheet demonstrates these ingredients largely on different rows.

5. **Complete the motion proof and its static equivalents. — §§7.5–7.6; round-1 motion fix remains partial**

   The thumb slide, count roll, arrival flash, and settle transition now have actual prototype code—good progress. However:

   - The mockup has no `data-dormant` rule, although §7.5 promises one.
   - Reduced motion disables some animations but leaves the inline settle transition and chevron transition.
   - The live prototype’s Undo toast does not expire after five seconds as its caption claims.
   - The failed glyph and arc issues above mean the legend is not yet proof of the complete motion vocabulary.

   **Change:** implement one consistent reduced-motion/dormant treatment covering every listed effect, fix the toast lifecycle, and show the resulting static states. The intended restraint is right; the prototype needs to substantiate it.

## 3. Should-fix

- **Strengthen title hierarchy through weight and space. — §7.3**  
  The three-size scale is cleaner, but many secondary rows still form a uniform fine-print texture. Keep essential metadata at its improved 11.2px floor; distinguish project/desktop headings more through spacing and weight rather than adding more colours or sizes.

- **Keep commands monospace when the user changes the interface font. — §§3.4, 7.3**  
  `.icard pre` currently uses `--font-ui`. The app’s `global.css` explicitly separates UI typography from content that requires `--font-mono`. Preserve that distinction in the mockup.

- **Reduce card elevation to the stated surface system. — §7.3**  
  `.icard` still adds an external drop shadow, despite the spec reserving elevation for popovers/toasts. The light render especially looks more card-stacked than necessary.

- **Provide a more faithful whole-app composition. — §7, visual proof**  
  The app renders are useful schematic compositions, but the terminal and right dock are hand-written approximations, and the supplied PNGs crop the window’s bottom. Show the complete frame with representative existing terminal/dock chrome before claiming the rail’s balance with the actual application is established.

## 4. What is already strong

- **Parent/child hierarchy is materially better.** Monogram tiles give desktops identity and continuity with the collapsed rail.
- **The contrast repair is substantial.** Raw intent-coloured fine print and opacity-dimmed metadata have largely been replaced by readable explicit colours.
- **Healthy work is finally quiet.** Removing green rings everywhere creates room for meaningful exceptions.
- **Hosts now belong to the work.** Neutral tags and the compact connection strip replace the competing inventory.
- **The polish has a coherent direction.** The segmented header, restrained surfaces, inset focus treatment, and settle/Undo interaction provide character without decorative gimmicks.

## 5. Answers to SPEC.md’s open questions

1. **Inbox marks:** Prefer daemon-owned marks eventually; contradictory unread/settled styling across windows undermines visual trust, although per-window marks need not block this design.
2. **Default snooze:** Use “Until it asks again,” with the condition plainly visible in the Snoozed row.
3. **Command threshold:** Prefer background completions; a five-second command watched to completion should not generate fresh visual clutter.
4. **Fork grouping:** Offer explicit “Group with…” later, while retaining distinct checkout/host labels; never merge visually identical names automatically.

