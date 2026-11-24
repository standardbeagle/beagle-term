SCORE: 9/10

## 1. Verdict

v5 holds the 9: nothing regressed, and nine of my eleven round-4 should-fixes are fixed in the renders; the other two were declined with reasons I accept. I read all twelve PNGs, with widths (now 8300px tall) and states sliced to full resolution. The approval well is the real improvement this round: wrapping with a continuation mark is more honest than v4's sideways scroll for a command the user is about to approve. One addition is specified but never drawn: the terminal result line. It is not a rail defect, so it does not lower the score, but it must be drawn before phase 2b-iii is built. Motion is still judged from CSS and frozen frames only.

### What I was asked to check

| Item | Status | Evidence |
|---|---|---|
| Wells wrap, never scroll | **Done** | At 180, 208 and 264/16px the long request shows every character; no bar, no clipping. `https://deploy.↵ internal/hooks/api` and `$STAGING_DEPLOY_↵ TOKEN_2026` break at `. / _` with a mark at each break. |
| Short flag stays with its value | **Done** | `-H X-Deploy-Token:↵`, `-d ref=feat/auth` and `-d env=staging` are each on one line at every width. |
| Terminal result line and end-of-block sentinel | **Not drawn** | Specified in SPEC 3.1 only. The app render's terminal is unchanged from v4 and no view shows the line. See should-fix 1. |
| "Task host unknown" | **Done** | "?" orb, warn-coloured state phrase, and a details panel with "Saved without its host", the worktree, **Choose host…** and a quiet "Dismiss task", at 180 and 264. It reads as a question, not an error. |
| Replace card status state | **Done** | Deferred: facts, "Keeps the older server in 38s", one **Show dialog** button. While a dialog is up: status text only ("Dialog open · waiting behind the password dialog"), no dead buttons. |
| Separator rhythm | **Done** | "failed · exit 1 · 2m", "devbox · feat/checkout" and "this PC · main" now share one spacing in every render. |
| Meta phrases dropped whole at 180 | **Done** | Projects at 180 shows "working" and "working · Claude"; no phrase is cut mid-word. |
| Bold only on the focused shell | **Done** | One bold `pwsh` per rail; the storefront `pwsh` is regular weight. |
| Fixed-row stacking | **Done** | In "Inbox in use" the Undo toast takes the scope line's place above the footer. Inbox zero no longer repeats the scope sentence in the footer. |
| Fixture consistency | **Mostly** | Footers read "prod-db · reconnecting" (or "prod-db" when narrow) across the main fixture. The second fixture says "4 hosts · connected"; see should-fix 6. |

My other round-4 should-fixes:
- **Resolved:** the stranded "devbox" on the To-review where-line, and the unseen dot's clearance from the focus outline (12px gutter).
- **Resolved by a rule:** path rows under "No repository" may elide at the end at any width (7.7).
- **Declined, accepted:** the four-line needs-you leaf at 180 (the agent name tells two prompts apart), and real app chrome (needs a build; now in phase 1b's acceptance).

Contrast is unchanged: 39 pairs, 0 failing in both legend tables.

## 2. MUST-FIX to reach 9/10

None.

## 3. Should-fix

1. **Draw the terminal result line (SPEC 3.1, open question 3).** "✗ exit 1 · 3m 12s" at the end of a tall block is the only change to the terminal surface, and it exists only as a sentence. Render one tall failed block and one tall successful block in the app view, in both themes, showing the line with the existing header badge styles. Decide its weight there: it should be a muted one-line footer that reuses the header badge, not a second coloured banner. Until it is drawn I cannot say it fits.
2. **A lone `\` gets its own line at 180 (3.6, 7.4).** In the long request, `--force-with-lease` fills the line and its trailing backslash drops to the next line alone. v4's rule that a trailing `\` stays with its word is gone from 7.4. Restore it: if the backslash does not fit, move the token and the backslash together, or let the backslash hang in the well's right padding.
3. **The continuation mark uses the attention colour (3.6, mockup `.cont`).** `↵` is drawn in `--tx-needs` at weight 700. A long request shows five or six orange marks, competing with the needs orb and the age, which are the card's real signals. Use `--text-muted`; shape and position already make it readable. Add the mark to the legend and to the contrast table, since it carries meaning and neither lists it.
4. **Worktree path breaks at hyphens in the host-unknown panel (3.8, 7.4).** At 180 it reads "…/beagle-" / "term.task-perf-" / "spare-host", and at 264 "…/beagle-term.task-" / "perf-spare-host". 7.4 says names never break at a hyphen. Break after `/` or `.` only, with the same continuation mark as the well.
5. **"View" is orphaned at 264/16px (4.3).** The scope line there is three lines, with the link alone on the last. Use the short form ("1 closed not watched · View") whenever the long form would wrap, not only below 232px.
6. **"4 hosts · connected" (footer, second fixture).** The separator makes one fact read as two phrases. Write "4 hosts connected", as v4 did.
7. **Wrapped-token continuation lines look like new arguments.** `internal/hooks/api \` has the same indent as a real continuation such as `--base main \`. The mark on the line above disambiguates, but one extra character of indent for a token continuation would make it readable without looking for the mark.

## 4. What is already strong

- **Approval wells:** every character visible, flags and flag-value pairs intact, breaks marked. I would trust this card with a destructive command.
- **Honest states:** "task host unknown", "can't reach it · desktops unknown, not gone" and the status-only replace card all say what is known without inventing certainty or offering a dead button.
- **Sans-serif specimen:** the layout survives a proportional UI font with request text staying monospace, so the design does not depend on the monospace grid.
- **Told-apart figure:** two identical "fix flaky test" rows are distinguished by host at 180, with full identity in the details panel.
- **Carried over from v4:** concentric orbs, shape-coded state in greyscale, the type-weight hierarchy, quiet healthy rows and the plain scope line, in both themes.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` and the 60s window:** fine as provisional constants. Erring toward an extra row costs one quiet unseen dot, which is the right direction.
2. **One `sm:reconnect`, then stragglers:** no appearance stake, provided the row shows one pending state and one outcome regardless of path.
3. **Result line at the end of a tall block:** I favour it over "tall blocks always return a row", but only as a muted one-line footer reusing the header badge. It needs a render before it is accepted (should-fix 1).
4. **B10 file status:** worth doing. Paths and counts are legible, but a status letter column is what makes the review list scannable; until then, do not draw placeholder letters.
