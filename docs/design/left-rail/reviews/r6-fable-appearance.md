SCORE: 9/10

## 1. Verdict

v6 stays at 9, with one regression that needs fixing: moving the chevron to the front of Projects rows squeezed the gap between tile and text, so tile badges now touch the meta line. Everything else I was asked to check landed, and all seven of my round-5 should-fixes were handled. The terminal result line is now drawn and it is the right weight. I read all twelve PNGs, with widths, states, app and legend sliced or zoomed to full resolution. Motion is still judged from CSS and frozen frames only.

### What I was asked to check

| Item | Status | Evidence |
|---|---|---|
| Terminal result line | **Done, and good** | `mockup-app`, both themes: a tall failed block ends with a ruled line "✗ exit 1 3m 12s", a tall successful one with "✓ 41s", and the short `git status` block has none. It reuses the header badge, has no fill, and the duration is muted. The failed line is no louder than its header. |
| Muted `›` continuation mark | **Done** | The mark opens each continuation line with one extra character of indent (`›internal/hooks/api \`, `›$STAGING_DEPLOY_`, `›TOKEN_2026 \`). It no longer competes with the needs orb. The legend has a "Request wells" entry, and the contrast table has a "Continuation mark in a request" row (6.15:1 dark). |
| Copy command | **Partly** | At 264 and 264/16px the footer reads "Snooze · Copy · Open". At 180 and 208 it is gone from the footer as specified, but no menu trigger is drawn on the card. See should-fix 1. |
| `--force-with-lease \` at 180 | **Done** | It breaks as `--force-with-` / `›lease \`. The backslash is never alone, and at 208 and 264/16px the pair fits on one line. |
| Paths break only after `/` or `.` | **Done in the rule; little to see** | The URL breaks after `.` and `/`. The worktree path that showed the hyphen breaks was removed with the host-unknown figures. |
| Chevrons on project and checkout rows | **Done, with a regression** | Chevrons lead project, checkout and path rows, which separates them from desktop rows at a glance. The tile-to-text gap shrank as a side effect. See must-fix 1. |
| Narrow labels | **Done** | "New session" sits under the text at 180 and 208, "1 unwatched · View" at 180, "1 closed not watched · View" on one line at 208 and 264/16px, and "4 hosts" at 180. Nothing is orphaned. |
| Task-host-unknown figures removed | **Done** | The told-apart figure keeps only the two "fix flaky test" rows and the details panel. Nothing else referred to the removed state. |

Round-5 should-fixes: all seven are resolved (result line drawn; lone `\`; mark colour, legend and contrast row; hyphen path breaks; orphaned "View"; "4 hosts connected"; continuation indent).

Nothing else regressed: orbs are concentric, the separator rhythm is uniform, one shell is bold, the unseen-dot gutter holds, and contrast is 40 pairs with 0 failing in both themes.

## 2. MUST-FIX to stay at 9/10

1. **Tile badges collide with the meta line in Projects (6.3, 7.4, 7.5).** With the chevron in front, a solid tile now sits about 5px from its text; in Sessions the gap is 8px. The badge overhangs the tile corner by about 4px, so it touches the text:
   - the working badge overlaps the "a" of "acme · 3 checkouts";
   - the needs badge abuts the "this PC" host tag;
   - the disconnected badge touches the "prod-db" tag.

   This shows in every Projects render (lens, 180, 208, 264/16px) in both themes. The same slip leaves "docs-site", whose dashed tile kept the 8px gap, starting 4px to the right of the project names above it. Restore the 8px tile-to-text gap on chevron rows and take the chevron's width from the row's left padding. That fixes the collision and the misaligned title together. It is a one-value fix, which is why the score holds, but it should not be built as drawn.

## 3. Should-fix

1. **Copy command has no visible home below 232px (3.6, 7.7).** The spec says it moves to the card's menu, but narrow cards show no "⋯" trigger, only "Snooze" and "Open". Draw the trigger on the narrow card (top right, beside the age), or state that the menu is context-menu and keyboard only and accept the lower discoverability.
2. **The replace dialog's countdown is loud for a hint (3.6).** "keeps the older server in 51s" is bold warn-coloured text wedged between "Decide later" and the "Esc" hint. On the card that weight is right; in the dialog, beside the button it explains, regular weight would read as a consequence, not a second warning.
3. **`›` is close to the app's prompt and chevron glyphs.** It is muted and small, so it works, and the legend explains it. If it is ever confused with a prompt in testing, `↳` is the fallback.
4. **Details panel is cut by the footer in the 180px told-apart figure.** The last line ("working 6m · Claude") runs under the footer border. This looks like a figure-height slip, but confirm that the real panel scrolls the list and never draws under the footer.
5. **Real chrome and live motion remain unverified.** Both are now release gates in 9.3, which is the right place for them.

## 4. What is already strong

- **Result line:** one muted ruled line that reuses the existing badge. It adds a fact to the terminal without adding a second banner.
- **Approval wells:** every character visible, breaks marked quietly, flags and flag-value pairs intact, and a Copy act for checking the command elsewhere.
- **Honest narrow layout:** labels shorten by rule ("1 unwatched · View", "4 hosts", "New session") instead of truncating.
- **Projects menus and the dialog-open card:** each offers exactly the acts that can be taken, with no dead buttons.
- **Carried over:** concentric orbs, greyscale-safe state shapes, the weight hierarchy, quiet healthy rows, the sans-serif specimen, and both themes.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` and the 60s window:** fine as provisional internal constants; an extra quiet row is the cheaper error.
2. **One `sm:reconnect`, then stragglers:** no appearance stake, provided the row stays in one pending state until both sessions are usable, as the 1d test now asserts.
