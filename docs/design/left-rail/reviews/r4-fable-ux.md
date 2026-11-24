SCORE: 9/10

# UX review, round 4 — left rail v4 (senior UX designer perspective)

Read this round: `review-prompt.txt` (v4), `SPEC.md` v4 in full (1064 lines), `CHANGES-v4.md`, all six `r3-*.md` reviews (verdicts, must-fixes, should-fixes and answers; I did not re-read the sol transcripts' tool logs), and all twelve renders. The tall ones (`widths`, `states`) I read whole and then in crops at full resolution: `widths-light` Sessions, Inbox/Projects and approval strips; `widths-dark` Inbox/Projects; `states` both themes whole. Not cropped: `widths-dark` Sessions and approval strips, the 264@16 Projects figure. Source checked read-only: `ConfirmReplaceServerDialog.svelte`, `AuthDialog.svelte`, `App.svelte:890–905`, `attention.svelte.ts`, `focus-trap.ts`. Nothing was built or run; keyboard and screen-reader behaviour is judged from the spec, not from a running rail.

## 1. Verdict

v4 holds the 9 I gave v3 and earns it more firmly: every round-3 must-fix that touches the user's experience (task review against the base, one presentation per request, a scope line that cannot scroll away, keys that only act on the focused object, telling two same-named rows apart, work that ends while the GUI is closed) is resolved in the spec text and drawn in the renders, and all nine of my should-fixes were taken. I would ship this design. What remains is a short list of new edges that v4's own fixes created, two of which sit on consequential acts (approving a request part of which is scrolled out of view; `Esc` on the replace-server dialog still meaning "refuse all" beside a new "Decide later") and should be settled in the spec before phases 2a and 2c are built. None of them changes the structure.

## Round-3 must-fix audit (all reviewers, UX-relevant reading)

| Source | Must-fix | Resolved? | Evidence |
|---|---|---|---|
| sol UX 1, sol dev 6 | Review changes must show the task's diff against its base | Yes | §3.8: "Changes since <base>" from `git:diffSinceBase`, untracked listed separately and openable, empty and no-shared-history states worded. `states` render draws the row, the panel, the file list with "new file" and "untracked · not in the diff · open", Open worker and Settle |
| sol UX 2 | Inbox decisions vs modal dialogs | Yes, with two loose ends (should-fix 2, 3) | §3.6 table; `states` "A request that has a dialog" shows the credential card as a mirror with Show dialog and the replace card likewise. I confirmed both dialogs are `aria-modal` with a scrim, and that `Escape` on the replace dialog is `dismissAll` today |
| sol UX 3 | Persistent coverage warning; coherent release dependency | Yes | Scope line in the fixed footer in `lenses` (Inbox), `widths` at 180 / 208 / 264@16, `states` Inbox in use, Inbox zero and the dialog figure. B6a with the close toast in 1c-ii; B6b gated as phase 2d |
| sol UX 4, Fable dev should-fix | Keys must not target other work | Yes | §5.1 rule 1 table: `Ctrl+W` on a child, project, host note or Inbox row is consumed and does nothing; rule 2 keeps native editing in inputs; key-routing tests in 1c-ii |
| sol UX 5 | Origin disambiguation at narrow widths | Yes | §6.3 "keep" phrase; `widths` Projects at 180 shows the two `this PC · main` checkouts told apart by `~/work/storefr…` and `~/review/storefr…`; `Alt+Enter` gives full identity from the keyboard |
| sol UX 6 | Terminal work finishing while the GUI is closed | Yes | §3.7 fifth case and its E2E in §9.3 |
| Fable dev 1–3, sol dev 1–5, 7 | One end writer, observation owner, phase split, generations, storage, snooze at `light()`, dependencies | Yes, as far as the user sees | The user-visible results are stated: unknown means not watched (§3.1), stale Undo says "Newer work replaced that row" (§3.4), an unsaved change says so (§3.7), dependency table (§12). I did not re-verify the line numbers; that is the developers' audit |
| Fable appearance 1, sol appearance 1 | Working arc off-centre | Yes | `legend` both themes: ten frames at 1× and 4× are concentric; no doubled ring in any lens render |
| Fable appearance 2 | Age beats the title | Yes | `widths` Sessions 180 / 208: "fix the login redirect" wraps whole, "needs approval · 4m" below. 264@16 keeps it on one line |
| Fable appearance 3 | Unseen dot clipped | Yes | Whole dot in its own gutter in every Inbox render |
| sol appearance 2 | Narrow approval cards, flags unbroken | Yes, and it opened should-fix 1 | `widths` approval strip: `--force-with-lease` whole at 180; the long token scrolls the well |

## My round-3 should-fixes

| # | Item | Handled? |
|---|---|---|
| 1 | Lifetime of an ended turn in the tree | Yes. §2.3; `states` Short window shows "pwsh · last command failed · exit 1" |
| 2 | "Watched" trusted window focus | Yes. `userPresent()` (§3.1) |
| 3 | Filter button hit area and position | Yes. 24px, pinned, same place in every lens and state (§5.2); visible in loading, Inbox zero and bootstrap-failed renders |
| 4 | Lens-level first-run hint | Yes. Tab tooltips plus a one-time line (§5.3), shipping in 2a |
| 5 | Scope line copy and where View goes | Yes (§4.3) |
| 6 | `nothing-to-reconnect` explained | Yes (§4.2, §4.4) |
| 7 | `Ctrl+W` on a desktop row names the desktop | Yes (§5.1) |
| 8 | Needs-you leaf wraps instead of eliding | Yes (§7.4), rendered at 180 and 208 |
| 9 | B7 before 2a reaches two-host users | Yes (§3.6, §12 dependency table) |

## 2. MUST-FIX to reach 9/10

None. The score is already 9. Should-fixes 1 and 2 below are the two I would want written into the spec before their phases start, because each sits on a decision the user cannot take back.

## 3. Should-fix

1. **§3.6 / §7.4 — a sideways-scrolling request can be approved with part of it out of view.** In the long-request figures (`widths` approval strip, `states` Inbox in use) `X-Deploy-Token:$STAGING_…` runs off the right edge of the well while **Allow once** is enabled. The spec disables options for a request over 12 lines until "Show all"; it has no equivalent for horizontal overflow, and "never approve blind" (§10) is the rule this design took from T3. Change: when any token overflows the well, either the options stay disabled until the well has been scrolled to its end or expanded, or the overflowing token wraps with a visible continuation mark instead of scrolling. I prefer the wrap: nothing is ever hidden, and a keyboard user does not have to find a second focus stop before deciding. Add the case to the 2c tests.
2. **§3.6 — say what `Esc` does on the replace-server dialog once "Decide later" exists.** Today `Escape` calls `onDismiss` → `dismissAll` (`ConfirmReplaceServerDialog.svelte:59`), which the spec itself calls a refusal. With a "Decide later" button beside it, `Esc` will be read as "not now" and will instead keep the older server on every host asked. Change: `Esc` = Decide later; refusing is the explicit Keep older button.
3. **§3.6 — "Show dialog" on a card cannot be pressed while its dialog is up.** Both dialogs are `aria-modal` with a full scrim and a focus trap, so the card behind is unreachable by pointer and keyboard. The mirror text ("Authentication dialog open") is right; the button is a dead control in that state. Change: while the dialog is presented, the card is status only. **Show dialog** belongs on the replace card after Decide later (where it reopens the dialog), which is the only state in which it can be used.
4. **§3.1 — two minutes without input turns a watched build into Inbox work.** Someone who sits and watches a three-minute test run without touching anything gets a To-review row for a thing they saw end. The row arrives already seen (§3.3), but it still has to be settled, and that erodes "watched endings never enter". Change: when the only missing fact was `userPresent`, and input arrives within about a minute while the pane is still observed, settle the row automatically (it stays in Settled today). The away-from-desk case keeps its row.
5. **§3.8 — say where task review opens and where focus goes.** The spec says it is "a mode of the review panel" and that two tasks on different desktops each open their own diff, but not that **Review changes** from the Inbox activates the task's desktop, nor where keyboard focus lands (I assume the file list), nor that `Ctrl+Shift+B` returns to the row (rule 3 implies it). State all three, and how the file list and patch are moved through by keyboard.
6. **§3.2 / §3.4 / §3.7 / §4.1 — the fixed rows above the footer can stack.** Undo toast, "Inbox changes aren't saved yet · Retry", the scope line (two lines at 264 in every render), the jump bar and the connection strip are each "outside the scroller". In a short window at 180px that is up to six fixed lines over a list that may show three rows. Give them an order and a limit: for example the save-failed line replaces the scope line while it is up, and the toast overlays the scope line for its 5s.
7. **§4.3 / §4.4 — Inbox zero says the same thing twice.** The `states` Inbox-zero figure has the fuller sentence ("1 closed desktop isn't watched…View") and, 100px below it, the footer line ("1 closed desktop not watched · View"). Drop the footer line in Inbox zero, where the sentence already carries it.
8. **§5.1 — a consumed key should not be silent the first time.** `Ctrl+W` doing nothing on a child row is the right rule, but a familiar key that does nothing reads as a hang. On the first such press, announce once through the live region and show a brief line: "Ctrl+W closes a desktop. Focus a desktop row, or use the row menu." Not on every press.
9. **Mockup consistency (not the design).** The `motion` Inbox and the approval-strip Inboxes have no scope line, though §4.3 says every Inbox state has one; the motion footer says "4 hosts connected" where the lens renders say "prod-db · reconnecting" (acknowledged in CHANGES). Fix the fixtures so the renders do not argue with the spec.

## 4. What is already strong

- **The three flows work end to end on paper.** Triage: pulse → `Ctrl+Alt+J` → card with the whole request and the reporter's own options. Find and switch: desktop rows in the user's order, click never toggles, filter in one fixed place. By project: the same rows regrouped, with path as the tie-breaker. Recover a host: one sentence, one Reconnect, shared with the banner.
- **Honesty about limits is now part of the UI.** The scope line, the past-tense Closed-here row, "can't verify — may still be running", "Inbox changes aren't saved yet", "Nothing to reconnect: no session is open on staging". Each says what the app does not know instead of guessing.
- **The keyboard model is three short rules** (own type or nothing; inputs stay native; open moves focus, one key returns), and each has tests named for it. `Alt+Enter` closes the gap that narrow widths open.
- **Safety on consequential acts**: `Enter` never approves, 400ms inert window, incomplete prompts offer Open only, a secret is typed in one place.
- **Narrow widths are designed, not tolerated.** At 180px the row that needs its title keeps it, state words and ages survive, flags stay whole, and Settle appears on focus.
- **The renders match the spec** closely enough that I found the remaining issues by reading the pictures, which was not true in round 1.

## 5. Answers to the open questions

1. **`USER_PRESENT_MS` at 2 minutes, or a setting?** Keep 2 minutes and do not add a setting; fix the cost of a false "not watched" instead (should-fix 4).
2. **One `sm:reconnect` for the first manager, then stragglers?** Fine for the user as long as the button shows one "Reconnecting…" state for the whole host until every row on it is back; let the 1d test decide the mechanics.
3. **One preference row per record vs a dedicated table?** No UX stake while the failed-save line exists; revisit with B5.
4. **"Decide later" on the credential dialog?** No. Cancel already means "not now" and the connect is waiting; make sure the cancelled host's row then offers Reconnect so the way back is obvious.
