SCORE: 9/10

## 1. Verdict

v10 holds the 9 and I would ship it. The two rounds changed only the agent-turn contract, and every user-visible outcome I was asked to check is sound: a prompt is never dropped for bookkeeping, a refused prompt is said to be unsent and is handed back, and the Inbox still cannot report an agent finished on a guess after a reload. My three round-8 should-fixes landed and are drawn. One stated cost, the "one result early" case, is acceptable as specified but should correct itself on screen; that and three smaller items are should-fixes.

**What I opened this round.**

- **Change logs:** `CHANGES-v9.md` and `CHANGES-v10.md` in full.
- **Spec:** `SPEC.md` v10 by targeted search in 3.7 (the one-open-turn rule, the refused-input rules, the "never applied" consequence) and the 9.3 E2E rows for refusals. I did not re-read the reconcile table itself; I rely on the change log's statement of it.
- **Renders viewed:** two crops. `states` dark, the "Inbox in use" figure (Working with "2 can't verify", Settled today). `widths` light, the approval wells at 180, 208 and 264.
- **Renders not opened:** all others. The author states that nothing visual changed in v10 and that v9 changed only the three items I checked. My no-regression statement for the other views rests on that.
- **Reviews:** no r8 or r9 reviews from other reviewers.
- Nothing was run. The refused-input line is in the chat, which the mockup does not draw, so that behaviour is judged from the spec text alone.

## 2. MUST-FIX to reach 9/10

None.

### The user-visible outcomes I was asked to check

| Outcome | Verdict |
|---|---|
| A `/claude` prompt is never refused for turn bookkeeping | **Sound, and the right priority.** "Nothing the rail counts may stop a prompt reaching the agent" is the correct rule. v9's refusal was reachable by ordinary use: Stop, wait 5s, type again. Losing that message silently would have been far worse than a miscounted turn. |
| The stated cost: the second message's work can be reported finished one result early | **Acceptable, with should-fix 1.** It needs Stop to be ignored for 5s and then a second prompt, so it is narrow. But it is the one place the Inbox can say "finished" while the agent is still working, and in round 8 I asked that this direction never happen. I accept it because the alternative loses a prompt. It should not stay wrong on screen. |
| An exited-process or foreign-holder refusal is shown in the chat, the prompt returns to the composer, and the spinner is corrected | **Sound.** The four reason lines are plain and start with "Not sent." The prompt goes back to the composer, and if the user has already typed something new the composer is left alone and the unsent message stays above the line. That is the right tiebreak: what someone is typing is never overwritten. The spinner follows the daemon, so a prompt refused during a running turn leaves the chat working, correctly. The held-elsewhere marker and its takeover appear on the pane. A second desktop's chat is asserted unchanged. Fixing the mislabelled "Could not reattach" on a restored chat is a bonus. |
| A turn this page never saw begin, with no stored mark, shows in Working and files no return | **Sound.** It errs toward silence, not toward a false "finished", and it covers only turns started while no page was open to record them. Every turn this user starts from an open page has a mark. See should-fix 3 for the one expectation gap. |
| After reconnecting during a newer turn, no return for the older turn | **Sound.** The mark moves to the newer turn and stays Working; a return is filed only when that turn ends. This matches what happens live. |
| A Copilot error with no idle afterwards stays Working | **Sound as a floor.** It matches the chat's own spinner, and Working is the honest state when nothing has said the turn ended. See should-fix 2. |

### My round-8 should-fixes

| # | Item | Status |
|---|---|---|
| 1 | Hung backslash reads as part of the flag | **Done.** Drawn in the muted `›` colour at 180px, with its own contrast row. It still sits against the well edge; that is now cosmetic. |
| 2 | "Can't verify" Retry that cannot succeed | **Done.** A `no-turn-state` row offers Open; a command row keeps Retry. Both are drawn side by side under "Working 5 · 2 can't verify". The explanation moved to the button's tooltip and accessible name because it clipped at 264px. I accept that. |
| 3 | Settled today shorter after a reload | **Done.** The count is gone everywhere and the unfolded list ends "Commands: this window only". |

## 3. Should-fix

1. **Let an early "finished" correct itself (3.7).** When a `turnStart` is absorbed into an open turn and the first `result` ends it, the row says "finished" while the agent may still be working on the second message. The daemon already knows this happened: it admitted a `turnStart` that began nothing. Have it remember that one fact. If output arrives after the ending while that flag is set, begin the next ordinal then. The To-review row is then superseded by a new turn in the ordinary way ("new turn" in Settled today), and Working shows the thread again. No prompt is refused and no guess is made about which result belongs to which message.

2. **A Copilot turn that errored and never went idle should not look healthy (3.2, 3.7).** The daemon has already recorded the pending failure. Show it: the Working row reads "error reported · still open" in the failed colour, and after the existing 20s of silence it takes the stalled state like any other quiet turn. Otherwise the user has a spinner that will never end and no hint why.

3. **Say that an unseen running turn will not notify (3.7).** A row listed in Working from the daemon's state alone looks the same as one that will file a return. Give it a tooltip and accessible-name suffix, "started before this window opened · won't be listed when it ends", or write the mark at the first live event the page receives for that turn. The first is cheaper and enough.

4. **Draw the refused-input line once (3.7, 9.3).** It is the only new user-facing text in two rounds and it exists only as four sentences. One small figure of a chat with "Not sent. This chat is attached in another window." and the prompt back in the composer would settle its tone and placement before it is built.

## 4. What is already strong

- **The priority is right.** Delivery of the user's words outranks the rail's bookkeeping, and the spec says so in one sentence.
- **Refusals are finally visible, in the place they were typed,** with the text returned and the spinner truthful.
- **One rule for turn state.** A version number replaces the merge, the queue and the case analysis. For the user that means fewer ways for Working and "finished" to disagree with the chat.
- **Uncertainty has two honest forms.** "Can't verify" with Retry where retrying can help, and with Open where it cannot.
- **Settled today no longer implies a total it cannot keep.**
- **Nothing in the rail's visible design moved.** Lenses, host model, wells, result line and keyboard rules are as reviewed.

## 5. Answers to the open questions

1. **Presence constants (2 minutes, 60 seconds):** keep them internal and clock-injected; both err toward an extra quiet row.
2. **One `sm:reconnect`, then stragglers:** accept, with the act staying pending until both sessions are usable.

I did not re-read section 13 this round. If it now holds other open questions, I have not answered them.
