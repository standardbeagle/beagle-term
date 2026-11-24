SCORE: 9/10

## 1. Verdict

v8 holds the 9 and I would ship it. All five of my round-7 should-fixes landed, in the spec and, where they are visual, in the renders. Moving agent turn state into the daemon gives the right user outcomes: a reload in the middle of a turn files nothing false, the eventual ending files exactly one row, and when the daemon cannot say, the thread shows "can't verify" instead of a guess. I found no regression in what I scored before. Three small should-fixes remain.

**What I opened this round.**

- **Spec:** `CHANGES-v8.md` in full; `SPEC.md` v8 by targeted search (3.1 result line, 3.6 copy button, 3.7 turn state, race table and reconcile rows, 4.3 scope line, 9.3 E2E text, the phase table in 12, 13).
- **Renders viewed:** `widths` light slice 4 (the approval wells at 180, 208 and 264), and `app` light slice 1 (the result-line stage).
- **Renders not opened:** everything else, including all dark renders, `lenses`, `states`, `legend` and `motion`. My no-regression statement for those views rests on the change log, which lists no change to them beyond the items below, and not on looking at them.
- **Reviews:** none of the other r7 files; the coordinator did not ask for them this round.
- Nothing was run. The 1s timing, the live region, real keyboard order and screen-reader output are acceptance work.

## 2. MUST-FIX to reach 9/10

None.

### My round-7 should-fixes

| # | Item | Status |
|---|---|---|
| 1 | Copy feedback | **Done.** The glyph becomes a check for 1s in the same box, one "Copied" goes to the live region, failure says "Couldn't copy", and no toast is used. The check is drawn at 180px. The target is now 24×24 and Tab reaches Allow and Deny before Copy, which is the right order. |
| 2 | "exit unknown" | **Done.** The footer reads "exit unknown · 6m 40s"; the header keeps `—` with a tooltip. Drawn. A sentence badge is cut to its first word ("Abandoned · 12m"), so the footer is always one line. |
| 3 | One spelling | **Done.** "failed · exit 1" in rows, renders and the E2E text ("failed · exit 3"). The block badge stays `✗ 1`, which is correct: it is the app's own badge. |
| 4 | Agent rows before B11 | **Done.** Section 12 has a per-phase table, and a 2b-ii build without B11 says "Commands and terminals only · agent turns aren't tracked yet" in the scope line. A missing row is now a stated limit. |
| 5 | No `›\` line at 180px | **Done.** The backslash hangs at the end of `--force-with-lease`; there is no continuation line for it. See should-fix 1 for the one cost. |

### Daemon-owned agent turn state: the user-visible outcomes

| Case | What the user sees | Sound? |
|---|---|---|
| Turn 1 done, turn 2 running, reload | No return is filed for turn 1; the thread is in Working at turn 2 | Yes. A newer turn supersedes an older one after a reload exactly as it does live. |
| Turn 2 then ends | Exactly one To-review row (or none if watched) | Yes. This is written as an E2E. |
| A turn began and ended while the page was away | One "finished" row with the daemon's outcome | Yes. |
| The daemon cannot say (process unknown, attach failed, the line assembler gave up) | `unresolved`: the row keeps its working mark and is listed apart as "can't verify" with Retry; nothing is created or deleted | Yes. This is the same rule terminals already follow. |
| Completion arrives before the start reply | The thread is never shown Working for a turn that is over | Yes. |
| A replay with a gap, or one that ends on an old result | No effect; the page never infers a turn from replayed events or `isProcessing` | Yes. This removes the false "finished" I would have worried about. |

## 3. Should-fix

1. **The hung backslash touches its flag and the well edge at 180px (3.6).** It renders as `--force-with-lease\` with no space before the backslash and no clearance after it. Every character is present and this is better than v7's `›\` line. But a backslash glued to a word reads as an escape, and copied text still has the space, so what you see and what you copy differ by one character on the most dangerous line. Give the hung backslash the muted colour of the `›` mark so it reads as line structure, or find the one more pixel of room.

2. **"Can't verify" Retry on an agent whose turn state has stopped (3.2, 3.7).** When the `/claude` line assembler gives up, the daemon reports no turn state until the next `turnStart`. Retry on that row cannot succeed, and the user will press it more than once. For the `no-turn-state` reason, replace Retry with Open and say what resolves it: "can't verify · open the chat to check".

3. **Settled today is shorter after a reload (3.4).** Command rows are listed for the window session only. That is a fair limit, but the count silently drops from 6 to fewer after a reload. Either label the section "Settled this session" for those rows, or leave the count out when the list is known to be partial.

## 4. What is already strong

- **The Inbox no longer has a way to lie about an agent.** Finished means the daemon said finished. Everything else is Working or "can't verify".
- **Limits are stated where they apply.** The scope line says when agent turns are not yet tracked, in the same place it says what the Inbox does not watch.
- **Copy is a complete act.** Visible at every width, behind the decisions in tab order, confirmed in place, and proved against the real clipboard.
- **The result line reads cleanly in every outcome.** `✓`, `✗ 1`, "(cancelled)", "exit unknown" and "Abandoned" are each one muted line; the short block has none.
- **The request well at 180px.** The flag is whole, flag-value pairs hold, long tokens wrap with a quiet mark, and nothing scrolls or clips.
- **Carried over without change:** the three lenses, the host model, Settle semantics, the keyboard rules, and the honest "unknown, not gone" states.

## 5. Answers to the open questions

1. **Presence constants (2 minutes, 60 seconds):** keep them internal and clock-injected; both err toward an extra quiet row.
2. **B11 for `/claude`:** the design is right whichever way the two CLI details fall. If a queued user message gets no result line of its own, the thread stays Working one turn too long, which is the safe direction; never let it resolve to "finished" early.
3. **One `sm:reconnect`, then stragglers:** accept, with the act staying pending past the first acknowledgement, as v8 now states.
