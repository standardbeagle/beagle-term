# Left rail v4: what changed, from the six round-3 reviews

Round-3 scores: Fable UX 9, Fable developer 8, Fable appearance 8, sol UX 8, sol developer 8, sol appearance 8.

Files: `SPEC.md` (v4), `mockup.html` (v4), `mockup-<view>-<theme>.png` (twelve renders, regenerated after the last edit). Section numbers below refer to `SPEC.md`.

---

## 1. The binding decisions, and where each landed

| # | Decision | Where | Evidence |
|---|---|---|---|
| 1 | One writer for an execution ending | 2.5, 8, 9.3 | The 14 `endTime` sites are listed by file and line (9 in `execution-actions.svelte.ts`, 2 in `execution-stops.svelte.ts`, 1 each in `desktop.svelte.ts`, `desktop-restore.ts`, `utils/transcript-restore.ts`). `endExecution` / `endedExecution` live in `desktop-shared.ts`; the turn index is written only there and in `appendExecution`; eviction calls `forget`. A hygiene test fails on any other `.endTime` assignment under `lib/stores` and `lib/utils`. The touched-files table now names both files v3 omitted |
| 2 | Observation contract | 3.1 | `paneObservation.isObserved(id)` is the one question, fed by component registration, built on `live-shelf` where it fits. `attentionStore.isLookingAt` is exported. Unknown is **not watched**, so the return is created. Evaluated at `endExecution` and at agent turn end |
| 3 | Phase 1c split; primitive blocked predicate; `.state-indicator` | 12, 2.4, 9.1 | 1c-i (refactor, index, cells, no UI), 1c-ii (children, tree roles, `isBlockedBy`, keys), 1c-iii (filter, announcer). `isBlockedBy(BlockFacts)` is the predicate; `isBlockedNode` calls it; `gotoStateOf` and `DockCard` call it directly. `.state-indicator` reads `desktopStore.isDesktopExecuting` in every phase |
| 4 | Generations and hydration | 3.7 | `ThreadKey` is separate from the generation id (`<threadKey>#<turn>`). Settle, undo, delayed callbacks and storage all name a generation; a stale Undo is a no-op. Restore hydrates and emits nothing; one reconcile per thread when its replay completes. Re-key happens inside `recordAgentAttachment` after the replacement binds; a failed restart keeps the old key. All four required cases have a row in the table, plus the terminal-ends-while-the-GUI-is-closed case |
| 5 | Marks persistence | 3.7, 11 (B8) | One preference row per record (`inbox.t.<threadKey>`, `inbox.r.<genId>`), so two writers cannot overwrite each other's records; the same record is last-writer-wins by revision. Writes are acknowledged (B8: a correlated reply to `ui:pref:set`, plus `ui:pref:delete`). A failed or pending save shows "Inbox changes aren't saved yet · Retry". The reload guarantee covers acknowledged writes; `pagehide` is best effort. Protected records are never evicted; the 500 cap applies to unprotected ones; protected records are bounded at 200 per desktop, then a summary record |
| 6 | Modal collision | 3.6, 8, 9.3 | One presentation per request type. Credentials stay in the modal `AuthDialog`; the card says "Authentication dialog open" and its one act is **Show dialog**. Replace-server has one request/answer state: the dialog gains **Decide later**, which hands the question to the card; answering in either place resolves both. Queue progression for two hosts, expiry while another dialog is open, and focus return are specified. `App.svelte` is in the touched-files table and the acceptance list |
| 7 | Scope notice | 4.3, 11, 12 | A plain muted line in the fixed footer, outside the scroller, in every Inbox state. The fuller sentence is only in Inbox zero. B6 is split: **B6a** (state at close) ships with the close toast in 1c-ii; **B6b** (detached monitoring) may follow 2b, and the Inbox is not called complete until it has (phase 2d) |
| 8 | Keys | 5.1 | Three rules. Destructive keys act only on the focused object's own type and are consumed as no-ops elsewhere (`Ctrl+W` on a child, project or Inbox row closes nothing). Inputs keep native editing. Opening moves focus to the destination, `Ctrl+Shift+B` returns to the same row; `Alt+Enter` shows details |
| 9 | Task review | 3.8 | **Review changes** opens "Changes since <base>", fed by `git:diffSinceBase` (`tasks.svelte.ts:241–249`), so committed work is included; untracked files come from `git:status` and open in the viewer. The flow is drawn in `mockup-states` |
| 10 | Appearance | 7, mockup | See section 3 below |
| 11 | Cheap should-fixes | throughout | See section 4 below |

---

## 2. Every round-3 MUST-FIX

### Fable developer

| Must-fix | Resolution |
|---|---|
| 1. The turn index does not have three writers | Decision 1. The claim "three transitions" is withdrawn; the real count is 14 sites in 6 files, each listed in 2.5 |
| 2. "Watched" needs an owner that can see the pane | Decision 2. `pane-observation.svelte.ts` is that owner |
| 3. Phase 1c is oversized | Decision 3. The first third changes no UI and can land before 1a |

### Fable appearance

| Must-fix | Resolution |
|---|---|
| 1. The working orb renders off-centre | The arc sits in an outer `<g>` that is the animated element, with `transform-box: fill-box; transform-origin: center`; the start angle stays on the inner circle. The legend shows the arc at 0° to 315° in 45° steps at 1× and 4×. The page measures the distance between arc and track centres for every working orb: **0.000 of 12 units** on all four views (27, 22, 9 and 7 orbs) |
| 2. The age beats the title | The age moves to the meta line, after the state word, when the title would elide (measured, not a breakpoint). To-review rows always carry the age on the meta line |
| 3. The unseen dot is clipped | It has its own 10px gutter column inside the row |

### Fable UX

No must-fixes.

### sol appearance

| Must-fix | Resolution |
|---|---|
| 1. Keep the working arc concentric | As Fable appearance 1 |
| 2. Finish narrow approval cards without breaking flags | Below 232px the request well, where-line and decision buttons span the full card width; below 216px decisions stack. `overflow-wrap: anywhere` is removed; no token breaks inside except a long path after `/`. A token wider than the well scrolls the well, shown by a thin bar. Short and long requests are rendered at 180, 208 and 264/16px. The page counts broken flags: 0 on every view |

### sol developer

| Must-fix | Resolution |
|---|---|
| 1. Return identity, hydration, generations | Decision 4 |
| 2. Persistence promise vs the preference protocol | Decision 5. `UiPreferencesHandler` sends an uncorrelated `ui:pref:saved` today (verified, lines 51–63), which is why B8 exists |
| 3. Observation contract | Decision 2 |
| 4. Index retention, telemetry, unread budget | 2.5: the index holds live turns only and forgets on eviction and exit; `statusCell` (with `since`) and `telemetryCell` are separate so output does not invalidate state readers; unread counts are read per desktop, not per row |
| 5. Snooze at the escalation boundary; terminal request generations | 3.5: the mute is enforced inside `attentionStore.light()`, which `relight()` also goes through (verified, lines 115 and 142–145). A terminal's waiting episode is `<processId>@<since>`, so a new prompt wakes a snooze |
| 6. Review changes must review the task's changes | Decision 9 |
| 7. Phase dependencies; split B6 | 12 has a dependency table; chat-slot registration moved from 2a to 1c-ii so the node model is complete when it ships; B6a / B6b |

### sol UX

| Must-fix | Resolution |
|---|---|
| 1. Review changes against the base | Decision 9 |
| 2. Inbox decisions vs modal dialogs | Decision 6 |
| 3. Persistent coverage warning, coherent release dependency | Decision 7 |
| 4. Keys must not target other work | Decision 8, with key-routing tests in 1c-ii |
| 5. Origin disambiguation at narrow widths | 6.3: the phrase that tells two rows apart (host, then path, then desktop) is kept ahead of other phrases; two checkouts on one host and branch show their paths, rendered at 180px; `Alt+Enter` gives the full identity from the keyboard. Cards name the host on the where-line |
| 6. Terminal work finishing while the GUI is absent | 3.7: a tracked command leaves a working mark; on reopen, history replay shows it ended and reconcile writes one unseen row. A command that was never tracked creates nothing |

---

## 3. Appearance changes (decision 10), with what the renders show

| Item | Change | Seen in |
|---|---|---|
| Orb | outer `<g>` animated; frames at fixed angles | `mockup-legend-*` |
| Age | to the meta line when the title would elide | `mockup-widths-*` Sessions 180 / 208 / 264@16 |
| To-review rows | age on the meta line; titles mostly one line at 264 | `mockup-lenses-*` |
| Unseen dot | own gutter | all Inbox renders |
| Narrow cards | full-width well below 232; stacked decisions below 216 | `mockup-widths-*` Inbox 180 / 208, approval strip |
| Flags | never broken; long token scrolls the well | approval strip; "Inbox in use" in `mockup-states-*` |
| Replace card | no age beside the expiry line | `mockup-lenses-*` |
| Tile unseen | solid accent dot | `mockup-legend-*` |
| Type weights | parent 600, open 700, child 400, unseen and card titles 700 | all; table in 7.3 |
| Projects at 180 | added | `mockup-widths-*` |
| Narrow Inbox, focused row with Settle | added at 208 | `mockup-widths-*` |
| Scope line | unboxed footer line | `mockup-lenses-*`, `mockup-widths-*` |
| Filter button | pinned top right of the panel, 24px | all |
| Inbox-zero flourish | all inside 600ms | 7.6 (static in the render) |
| Breadcrumb gap | at least 12px | Projects renders |
| Legend wording | "Can't verify" | `mockup-legend-*` |

Contrast, recomputed on the v4 page: 39 pairs, 0 failing, tightest 1.05× its target in dark and 1.02× in light.

---

## 4. Should-fixes taken

- **Fable UX:** an ended turn's lifetime ("last command failed · exit 1" on the shell row until its next command); `userPresent()` (no input for 2 minutes means not watched); filter button hit area and fixed position; lens tooltips and a one-time first-run line; "Watching the desktops open here"; the nothing-to-reconnect sentence; needs-you leaf may wrap its title; B7 required before 2a reaches users with two remote hosts.
- **Fable developer:** `reconnectHost` simplified (`sm:reconnect` for one manager, awaited; `connection:reconnect` only when no manager exists) with a two-desktops-one-host test; re-key inside `recordAgentAttachment`; `.state-indicator` kept on `isDesktopExecuting`; per-id cell carries `since`; `workingAt` counted in the cap.
- **Fable appearance:** all six (To-review age, single timer, solid tile dot, plain scope line, earlier decision stack, breadcrumb gap).
- **sol developer:** correlated `sm:reconnect` through `tryRequest`; B1 traced through `SmRpcHandler.SettleAsync` and the frontend payload, with Windows paths; the selector table is called a specification of parity, with lens-switch and reload cases added; prototype limitations stated in 5.3.
- **sol appearance:** quieter scope notice; type hierarchy; Projects at 180 and focused Settle; flourish timing.
- **sol UX:** flags never broken; Settle on focus and hover at narrow widths; "New task…" on a project row, started through `taskStore.startFromCwd`; snooze expiry in `Alt+Enter` details; "Can't verify" wording.

---

## 5. Rejected or limited, with reasons

| Item | Source | Decision | Reason |
|---|---|---|---|
| Rail shown against real app chrome | sol appearance (should-fix) | not done | The terminal and right dock are still schematic. Reproducing them faithfully means running the app, and builds are out of bounds this round. The balance with the real app stays provisional |
| A "New task" button in the rail header | sol UX | not added | The header's one primary button stays "New desktop". "New task…" is on the project row, where host and repository are already known |
| A commit count in the review summary | own v4 draft | removed | `git:diffSinceBase` returns merge base, files, stats and a truncated flag; it has no commit count, and the design does not add a call for one |
| Per-file status letters in the review list | sol UX (implied) | limited | `GitFileDiff` has no status field. "New file" is derived from an empty old path; other letters in the schematic are illustrative |
| Age-on-meta alone keeps the title whole | Fable appearance | limited | At 208px in a monospace font "fix the login redirect" does not fit one line even with the age gone. A needs-you leaf may therefore take two title lines; quiet rows still elide at the end |
| Watched failure as a seen row | open question | rejected | All six reviewers said no. The failure stays on its shell row |
| "Decide later" on the credential dialog | considered | rejected | A connect is waiting on it and Cancel already means "not now" |
| A dedicated marks table with server-side merge | sol developer (alternative) | deferred to B5 | One row per record already prevents lost records without a migration |
| B6b before 2b | sol UX, both appearance reviewers preferred it | after 2b | Binding decision 7. The Inbox is described as covering open desktops only until 2d |

---

## 6. Not verified

Source claims in the spec were checked against the code read-only. These were not, and the spec says so where they appear:

- The success reply shape of `sm:reconnect` (the refusal path and reply scope were read; the success payload was not traced to the frontend).
- Whether one `sm:reconnect` restores sibling session managers on the same host. The 1d test decides it.
- What session managers are told after `connection:detach`.
- Whether `live-shelf` observes slots that are not running, which `paneObservation` relies on for ended blocks.
- An end-of-replay marker for `/claude` over `process:attach`; reconcile for that surface depends on one.
- `ui:pref` key length limits and whether `ui:pref:list` can filter by prefix (B8 assumes it must be added).
- The derivation budget under streaming output; the mounted count test in 2.5 is the check.
- Anything that needs the running app: WebView2 rendering, keyboard routing, NVDA output, the animation in motion. The orb evidence is static frames plus a geometric measurement, not a recording.
- No build, test or `tman` command was run, by instruction.

---

## 7. Renders inspected after the last change

All six views were inspected on the render made after the last layout change: lenses in both themes, widths in light in full and dark in part, states in light in full and dark in part, legend in both themes, app and motion in dark. The tall ones (widths, states, legend) were inspected in crops. App-light and motion-light were regenerated and not opened.

One edit followed that inspection: a section label in the states view ("phase 1b" became "each ships with its feature"). All twelve PNGs were regenerated after it; the page's own metrics were identical to the inspected render, and only the changed region was looked at again.

Known imperfections left in the mockup:

- In the long-request example, `-H` and its value sit on separate lines at narrow widths. Neither token is broken, but the pair reads less well than on one line.
- The replace-server card appears with **Show dialog** in the dialog figure and with **Replace / Keep older** in the lens render. Both are correct states (before and after Decide later); the caption says so, but a reader comparing the two may pause.
- The motion view's footer says "4 hosts connected" while the lens renders say "prod-db · reconnecting". They are different fixtures.
