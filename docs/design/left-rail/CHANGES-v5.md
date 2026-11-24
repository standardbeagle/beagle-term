# Left rail: what changed from v4 to v5

Round-4 scores: Fable UX 9, Fable developer 9, Fable appearance 9, sol appearance 9, **sol UX 8, sol developer 8**.
v5 answers the six sol must-fixes, the four Fable developer amendments, the coordinator's eleven binding decisions and the cheap should-fixes.
Files: `SPEC.md` (v5), `mockup.html`, twelve `mockup-*.png`, this file.

Every source claim below was read in the code this round. Line numbers are from the working tree on `feat/remote-browser-open`.

## 1. Must-fixes

| # | Finding | Checked in source | Resolution in v5 |
|---|---|---|---|
| sol UX 1 / sol dev 4 | A task does not know its host | **True, and it is a bug today.** `tasks.svelte.ts:136–149` persists `ownerProcessId: undefined` and no host; `desktop-restore.ts:579–583` gives an ownerless task the desktop's first process with a session manager; `taskStore.bindSession` (366) has no caller; the worker is saved as a block id (`Terminal.svelte:759`) | New phase **T0**, before any rail work: `ownerProcessId` in the attachment's own column, `hostKey` / `hostLabel` / `workerKey` in the payload, written at creation; `bindOwner` beside both `widgetPanelStore.bindSession` calls (709, 1046); the first-process fallback is removed. A legacy task shows **"Task host unknown · Choose host…"**, and a chosen host is accepted only if `git:worktree:list` there shows this worktree on this branch. SPEC 3.8; rendered in `mockup-widths` |
| sol UX 2 | "Watched" was block intersection | True: `live-shelf.svelte.ts` observes at `threshold: 0`. Also found: the outcome badge is in the block **header** (`ExecutionBlock.svelte` ~197–245); there is no footer today | Watched now means **the result was readable**: a zero-height `[data-block-end]` sentinel and a new one-line `[data-block-result]` at the end of a block, both fully inside the uncovered pane; for chats `[data-turn-end]` on the turn's final message. No percentage. One pixel, header only, and output-without-the-end are all "not watched". SPEC 3.1. The result line is the one addition to the terminal surface and is listed as open question 3 |
| sol dev 1 | Execution lifecycle had one operation where there are five | True: id rename at `execution-actions.svelte.ts:1050–1062`; `sm:exec:routed` splices the pending row and spawns a PTY block (1108–1134); `markBackgrounded` writes `endTime` (487–499); system rows are created already ended (512–519); inline PTY ids are minted `pty-<uuid>` (~667); `onRetireExecution` / `onRetireProcess` exist (`process-runtime.ts:93–94`) | Operations `pending`, `started`, `dropped`, `replaced`, `bound`, `finished`, `backgrounded`, retired. Ending is idempotent; a row that arrives already ended skips `started`; backgrounding never emits a return. Marks and task workers are keyed by a **durable work key** (`pty:<daemonProcessId>`, `cmd:<processId>:<executionId>`). Nine unit tests. SPEC 2.5 |
| sol dev 2 / Fable dev 1 | Persistence semantics were left to the client | True: `SessionStore.SetUiPreference` is an unconditional upsert (884–899); `HandleList` ignores its payload and replies uncorrelated; `updated_at` exists | Rows are keyed by a **mark id minted once**; the thread key is a field, so a re-key is one row write and the destination wins when it already has marks. **B8** enforces at the write boundary: conditional set on `(rev, writer)`, tombstones with a 7-day prune, a correlated ranged list with `since`. The return record is acknowledged before `workingAt` is cleared; the working mark is written at once. The "acknowledged when the turn started" sentence is corrected. SPEC 3.7, 11 |
| sol dev 3 / Fable dev 3 | Reconcile ran before its inputs existed | True: `restoreTranscript` (1540–1609) is a callback whose failure is only a `console.warn`; `ClaudeChat.svelte:244–262` ends a replay on 1.5s of quiet and says the daemon sends no marker; the daemon replies, then replays (`ProcessRpcHandler.cs:1048–1090`) | A **restoration result per process**: `history-hydrated`, `live-verified`, `unresolved`. Reconcile needs that result and hydrated marks. `unresolved` creates nothing and deletes nothing. New backend item **B9**: `process.replayed { processId, watermark }` after the replayed ring and before live output, forwarded as `process:replayed`; small. An older daemon leaves `/claude` `unresolved` instead of guessed. SPEC 3.7, 11, 12 |
| Fable dev 2, 4 | `reconnectHost` always took the first manager; restore and eviction wording | True: the banner is driven by its own manager's `sm:state-changed` | `reconnectHost(key, preferSessionManagerId?)`: the banner passes its own, a rail row its desktop's. SPEC 2.5 now states that restore bypasses `appendExecution` and uses `turnIndex.hydrate`, and that eviction never removes a live execution (`desktop-shared.ts:36–62`), which withdraws v4's "eviction calls forget" |

## 2. Coordinator decisions

| # | Decision | Where |
|---|---|---|
| 1–5 | as in section 1 | |
| 6 | Remaining sol must-fixes on their merits | all six verified true and taken; none rejected |
| 7 | Replace-server dialog | **Decide later** and **Esc** close without refusing (today Esc refuses everything: `ConfirmReplaceServerDialog.svelte:59` → `dismissAll`). The card shows status, time left and one **Show dialog** button; at the backend's 60s expiry it becomes the existing "kept its older server · Replace now" notice. While a dialog is up its card has no buttons. Credentials unchanged. SPEC 3.6; `mockup-lenses`, `mockup-states` |
| 8 | Long approval tokens | The well never scrolls. Breaks fall between tokens; `-H` stays with its value; nothing shorter than the well breaks inside; a token longer than the well wraps at `/ : = _ . -` with a `↵` mark. Re-rendered at 180, 208 and 264px/16px: `hidden-wells 0`, `split-pairs 0`, `brokenflags 0` |
| 9 | `reconnectHost(key, prefer?)` | SPEC 4.2, with the two-desktops-one-host test pressing Reconnect in desktop B's banner |
| 10 | Restore bypasses `appendExecution` | SPEC 2.5 |
| 11 | Cheap should-fixes | section 3 |

## 3. Should-fixes taken

| From | Item | Change |
|---|---|---|
| Fable UX, appearance | fixed rows could stack | two slots above the footer; a toast takes the scope line's place; save-failed outranks the scope line (SPEC 4.1) |
| Fable UX, appearance | Inbox zero said its scope twice | the footer line is not shown in Inbox zero |
| Fable UX | a consumed key was silent | the first press is announced once per key per session |
| Fable UX, sol UX | 2-minute presence could file a row for someone reading | if only "someone is there" was missing and input returns within 60s with the result still readable, the row settles itself; both constants are marked provisional |
| Fable UX, sol UX | task review: where it opens, focus, states | activates the task's desktop, focus on the file list, `Ctrl+Shift+B` returns; loading, failed, truncated, empty, no shared history, not connected, host unknown are distinct (SPEC 3.8) |
| sol UX | Projects parent rows undefined | project and checkout rows expand; leaves go; "New task…" lives on a checkout (SPEC 6.3) |
| sol UX | telling identical titles apart | rendered: two "fix flaky test" agents on two hosts at 180 and 264px with details |
| sol UX | overflow summary hid failures | the summary counts failures separately |
| sol dev | 2b too large | 2b-i storage, 2b-ii restore and reconcile, 2b-iii watched and live returns, 2b-iv task review |
| sol dev | per-desktop membership; daemon `title` | slot membership is a per-desktop cell; the daemon title is leaf telemetry, never the node title |
| sol dev | E2E lens strategy | decided: the `desktopSidebar()` fixture selects Sessions |
| sol dev | file status inferred from `OldCount == 0` | removed; the list shows paths and counts. A real status is optional item B10 |
| sol dev | `hasConnectedRemotes` diagnosis | **v4 was wrong.** It is a derived function and its one consumer calls it (`DesktopSidebar.svelte:200`, 266), so it works. Now a tidy-up, not a bug fix |
| Fable dev | hygiene test and `{…, endTime}` shorthand; `since`; range not `LIKE` | in SPEC 2.5 and B8 |
| Fable dev | CHANGES-v4 said "14 sites in 6 files" | it is five files that write `endTime`; SPEC 8 lists them |
| Fable appearance | separator rhythm | every separator, typed or generated, is one 12px cell; outcomes are separate phrases ("failed · exit 1 · 2m") |
| Fable appearance | "opencode worki…" at 180 | state is always its own first phrase; a phrase is dropped whole |
| Fable appearance | a single word on a row's last line | a place phrase alone on the last line is dropped when another place phrase remains |
| Fable appearance | two bold `pwsh` | bold only on the focused pane's shell |
| Fable appearance | unseen dot 2px from the focus outline | 12px gutter, 4px clear |
| Fable appearance, UX | fixture drift ("4 hosts c…", counts) | footers and counts made consistent |
| sol appearance | non-monospace specimen | an Inbox rendered with a sans-serif `--font-ui` |

## 4. Rejected or limited

| Item | Decision | Reason |
|---|---|---|
| Real app chrome in the mockup (both appearance reviewers) | not done | It needs the running app. Builds and `tman` are off limits while another agent works in the repo. The app view stays a schematic and says so; the first check against the real terminal and dock is written into phase 1b's acceptance |
| Live motion check with a busy rail (sol appearance) | not done | Same constraint; headless stills cannot show it. Written into phase 5 |
| Needs-you leaf at 180px in three lines instead of four | not done | Dropping the agent name saves no line at that width (state, age and place still wrap), and the name is what tells two prompts apart |
| "Decide later" keeps Replace / Keep older on the card (v4) | withdrawn | Two places to answer one question was the source of the dead-button state. The answer lives in the dialog; the card reopens it |
| "Decide later" on the credential dialog | no | A connect is waiting on it and Cancel already means "not now" |
| A percentage threshold for "watched" | no | Any percentage admits a block whose end is out of view |
| A dedicated `inbox_marks` table | no, for now | B8 gives the same semantics on preference rows; revisit with daemon-owned marks (B5) |
| Path rows keep their last segment when cut | not adopted | I wrote a middle-elision rule and then removed it: the mockup elides at the end and I did not render the alternative. The spec states end elision with the full path in the tooltip and details |

## 5. Backend work added or changed

| # | What | Size |
|---|---|---|
| B8 (revised) | conditional set, tombstones, correlated ranged list with `since`; three nullable columns, one migration | small–medium |
| B9 (new) | `process.replayed` after the replay, `replayMarker` on the attach reply, forwarded as `process:replayed` | small |
| B10 (new, optional) | a `status` on `GitFileDiff` | small |

T0 is frontend only.

## 6. Not verified

- Nothing here was run. No build, no test, no app: every behavioural claim about the design is a specification.
- **B9's emit point.** I read that the daemon replies and then resumes, and that the pump delivers buffered output before live output under one gate. I did not trace the exact line in `PtyOutputPump.ResumeAsync` where the marker must be written to be ordered after the last replayed chunk.
- The exact shape of the PTY restore verdicts used for `live-verified`. `restore-verdict.ts` and its use at `desktop-restore.ts:1243–1259` exist; I did not map each verdict to "alive" or "exited".
- Whether one `sm:reconnect` restores sibling managers on the same host, and what session managers see after `connection:detach`. Both are assigned to the 1d spec.
- The `sm:reconnect` success payload.
- That the `desktop_attachments` owner column accepts an owner for a `task` kind without a backend change. The frontend type carries `ownerProcessId`; I did not read the handler's validation.
- `git:worktree:list` as proof of host for a legacy task: the call exists (`tasks.svelte.ts:202`); that its reply carries path and branch in a comparable form was not checked field by field.
- Limits on `ui:pref` value size and row count; the derivation budget numbers; the 2-minute and 60-second constants.
- Screen-reader output, real keyboard routing, and motion.

## 7. Renders

All twelve PNGs were re-rendered after the last mockup change. Page metrics from that render: legend 39 contrast pairs, 0 below target (minimum margin 1.05 dark, 1.02 light), 27 orbs, 0 off-grid; widths view 6 wrapped tokens (states view 2), 0 hidden wells, 0 split flag/value pairs, 0 broken flags.

What was looked at after the last change is listed in the hand-off message, since it is a statement about this session and not about the design.
