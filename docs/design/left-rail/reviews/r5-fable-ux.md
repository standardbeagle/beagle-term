SCORE: 9/10

# UX review, round 5 — left rail v5 (senior UX designer perspective)

Read this round: `review-prompt.txt` (v5), `CHANGES-v5.md` in full, the v5 spec sections that changed for users (§3.1–3.6, §3.8, §3.9, §4.1, §4.3, §5.1's consumed-key rule, §6.3, §13) and the phase table entries for T0; I did not re-read §2.5, §3.7, §8–§11 line by line, which are the developers' ground. All six `r4-*.md` reviews: verdicts, must-fixes, should-fixes and answers. Renders: `lenses-dark`, `app-light`, `motion-dark`, `legend-light` whole; `states-light` in three full-resolution slices and `states-dark` middle slice; `widths-light` slices 0–5 and `widths-dark` slices 3 and 4. Not opened this round: `lenses-light`, `app-dark`, `motion-light`, `legend-dark`, `states-dark` first and last slices, `widths-dark` slices 0–2 and 5. Source checked read-only: `tasks.svelte.ts` (`persist`, `bindSession`, `dismiss`). Nothing was built or run.

## 1. Verdict

v5 keeps the 9. Nothing I scored in round 4 regressed, all nine of my r4 should-fixes were taken, and the two sol UX must-fixes were real defects that v5 fixes at the root: a task now knows its host instead of borrowing the first session, and "watched" now means the result could be read, not that one pixel of the block was on screen. The replace-server flow is simpler and safer than v4's (one place to answer, `Esc` no longer refuses), and the approval well shows every character. The remaining items are refinements to the three new pieces of UI v5 introduced (the result line, the host chooser, the put-off replace card); none blocks shipping the design.

## Round-4 must-fix audit (UX-relevant)

| Source | Must-fix | Resolved? | Evidence |
|---|---|---|---|
| sol UX 1, sol dev 4 | Task review must return to the same host after reload | Yes | §3.8: owner process, `hostKey`, `hostLabel`, `workerKey` written at creation; three resolution cases and no positional fallback; phase T0 ahead of all rail work with a reversed-connect-order E2E. I confirmed the defect: `tasks.svelte.ts:141` persists `ownerProcessId: undefined` and `bindSession` (366) is exported and unused. The review heading now names the host ("on this PC" in the `states` render) |
| sol UX 2 | "Watched" must mean readable completion | Yes | §3.1: outcome target and end target, each wholly in view; five named not-watched cases; evaluated after layout. Unknown still means not watched |
| sol dev 1–3, Fable dev 1–4 | Lifecycle operations, persistence at the write boundary, restore barriers, reconnect from the caller's manager | Yes, as far as a user sees | `unresolved` creates nothing and deletes nothing (no invented rows after a reload); the banner's Reconnect acts on its own desktop's session. Mechanics not re-audited by me |

## What v5 changed for users

| Change | Judgement |
|---|---|
| **T0 task-host binding; "Task host unknown · Choose host…"** | Right, and correctly put first. Refusing a wrong host with the reason ("devbox has no worktree at …") is the honest recovery. `widths` shows the row with a "?" orb, "task host unknown", the worktree path, Choose host… and Dismiss task at 180 and 264. Two refinements: should-fix 1 and 2 |
| **Result line on the terminal surface** | Welcome. It fixes a real problem independent of the Inbox: a failure at the bottom of a long block shows its ✗ only at the top today. Its rule for when it appears needs tightening, and it is not drawn anywhere: should-fix 3 and 4 |
| **Replace-server: Decide later / Esc, status, then "Replace now"** | Better than v4. One answer surface, no dead button (`states` shows both cards as status only while a dialog is up; `lenses` shows the put-off card with the time left and Show dialog). `Esc` matching Decide later removes the trap I raised. One wording point: should-fix 5 |
| **Approval wells wrap with continuation marks** | Resolves my r4 should-fix 1 the way I preferred. `widths` approval strip at 180 / 208 / 264@16, both themes: every character of `$STAGING_DEPLOY_TOKEN_2026` is on screen, `-H` stays with its value, `--force-with-lease` is whole, Allow needs no scrolling. One point about the mark: should-fix 6 |

## My round-4 should-fixes

| # | Item | Handled? |
|---|---|---|
| 1 | Approving with part of the request scrolled away | Yes. §3.6 "Never approve something partly hidden"; the well no longer scrolls |
| 2 | `Esc` on the replace dialog | Yes. `Esc` = Decide later; refusing is the Keep older button |
| 3 | Dead "Show dialog" button | Yes. Status only while a dialog is up; Show dialog only when it is put off |
| 4 | Two-minute presence filing a chore | Yes. "Present again": input within 60s with the result still readable settles the row, no toast (§3.1, §3.3) |
| 5 | Where task review opens, focus, keys | Yes. §3.8 four steps, plus seven distinct states |
| 6 | Fixed rows stacking | Yes. Two slots, toast replaces the scope line (§4.1); seen in `states` Inbox in use |
| 7 | Inbox zero said its scope twice | Yes. Footer line absent in the Inbox-zero render |
| 8 | Silent consumed key | Yes. §5.1, announced once per key per session |
| 9 | Fixture drift | Yes. Motion and approval-strip Inboxes now carry the scope line; footers agree |

## 2. MUST-FIX to reach 9/10

None. The score is 9.

## 3. Should-fix

1. **§3.8 — probe before asking.** For a legacy task the app already knows the proof it will accept (`git:worktree:list` shows this worktree on this branch). Run that check on the desktop's connected hosts itself; if exactly one matches, bind it and say so once ("perf-spare-host is on devbox"). Show "Task host unknown · Choose host…" only when none or more than one matches, or when a host is not connected. As written, every pre-fix task becomes a chore the app could have done.
2. **§3.8 / §5.3 — say how the unknown-host row is used from the keyboard, and what Dismiss leaves behind.** The `widths` render puts Choose host… and Dismiss task as buttons under a tree row, but §5.3 says tree rows hold no focusable descendants. State it: `Enter` on the row opens the chooser, Dismiss is in the row menu, and the chooser is a short list with the refusal reason shown in place. "Dismiss task" forgets the attachment only (`tasks.svelte.ts:324–330`), so the worktree and branch stay on a host the app could not name; the confirmation or the row should say "the worktree and branch are left where they are".
3. **§3.1 — make the result line a property of the block, not of where the user was scrolled.** It appears only if the header badge was out of view at the instant the command ended, and it is not persisted, so the same long block has a result line or not depending on scroll position, and loses it on reload. Simpler and more predictable: a block taller than its pane when it ends always gets the result line, and keeps it after restore (it is derivable from exit code and duration). This also answers open question 3 in favour of keeping it.
4. **§3.1 — draw the result line.** It is the one change to the terminal surface and no render shows it; the `app` view's blocks are all three lines tall. Add one tall failed block with "✗ exit 1 · 3m 12s" at its end, in both themes, so the terminal's owners can judge it.
5. **§3.6 — "Decide later" should say how much later.** The question still expires in under a minute and then keeps the older server. The card says "Keeps the older server in 38s"; the dialog button does not. Put the same line beside the button in the dialog, so nobody presses Decide later expecting an open-ended deferral. After expiry the To-review notice with Replace now is the right way back.
6. **§3.6 — the `↵` continuation mark reads as a newline in a shell command.** In a request that already uses `\` for real line continuations, `↵` inside `X-Deploy-Token:↵ $STAGING_DEPLOY_↵ TOKEN_2026` can be taken for a line break inside the token. Use a mark with no shell meaning (a hanging `›` on the continuation line, or a dotted underline joining the pieces), keep it out of the copied text, and give the well a "Copy command" act so the exact string can be checked elsewhere.
7. **§6.3 — one sentence in the UI for the Sessions/Projects click difference.** Clicking a desktop row activates and never toggles; clicking a project or checkout row only toggles. The reason is sound (a repository is not a place), but the rows look alike. Give project and checkout rows a visibly different affordance (the chevron leading the row, no hover "open" cursor) so the difference is seen before it is felt.
8. **§3.1 — "present again" settles silently.** Correct that it has no toast, but the row should be findable: it is in Settled today with the reason "watched", so a user who wonders where it went can see why.

## 4. What is already strong

- **Every lens answers its question and the flows are complete**: triage from the pulse, switch by desktop, navigate by repository down to a checkout, recover a host from the row that is affected.
- **The design refuses to guess.** Task host unknown, can't verify, `unresolved` after restore, "desktops unknown, not gone", the scope line: in each case the app says what it does not know and offers the act that would find out.
- **Consequential acts are single-surface and fully visible**: one dialog answers a replace or credential question, `Enter` never approves, and an approval shows the whole command at 180px.
- **The Inbox stays emptiable**: readable-result watching, present-again, settle with undo, and no second copy of anything.
- **Keyboard rules are few and tested by name**, and the consumed-key hint closes the last silent case.
- **The mockup is disciplined evidence**: the page measures its own hidden wells, split flag pairs and broken flags, and the renders agree with the spec in every place I checked.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` and the 60s window as provisional constants?** Yes; keep both internal, and review them against real use before considering a setting.
2. **One `sm:reconnect` for the caller's manager, then stragglers?** Yes; the user should see one "Reconnecting…" state per host until every row on it is back.
3. **The result line on the terminal surface?** Keep it, and make it unconditional for blocks taller than the pane (should-fix 3); the alternative of always filing a row for long commands would undo the emptiable Inbox.
4. **B10, a file status in the diff reply?** Worth doing soon after 2b-iv: "added / deleted / renamed" is the first thing a reviewer scans for, but paths and counts are enough to ship.
