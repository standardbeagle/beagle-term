# Left rail: what changed from v5 to v6

Round-5 scores: Fable UX 9, Fable developer 9, Fable appearance 9, sol appearance 9, **sol UX 8, sol developer 8**.
v6 answers sol UX's two must-fixes, sol developer's five, Fable developer's two amendments, the coordinator's eight decisions and the new user direction.
Files: `SPEC.md` (v6), `mockup.html`, twelve `mockup-*.png`, this file.

Source claims were read in the working tree on `feat/remote-browser-open`. Another agent is editing that tree, so line numbers have moved since v5; the spec marks them approximate.

## 1. The user direction: no old data

"Don't worry about previous data, I'm the only user right now."

| Removed | Was |
|---|---|
| "Task host unknown · Choose host…", the host chooser, its proof by `git:worktree:list`, its render | recovery for task records saved before the host binding. Such a record is now **dropped at restore** |
| `unresolved: 'no-replay-marker'`, `replayMarker` on the attach reply, the 1.5s quiet timer as a fallback | a branch for a daemon older than the marker. `REPLAY_QUIET_MS` is deleted outright |
| `slot:` mark keys and "a pre-bind mark adopts the bound one" | marks for threads with no durable identity. No durable key, no stored row |
| the optional status of B10 and "paths and counts only" | status letters now come with the inventory |
| open question 4, and the "reload between the two ending writes" case | answered, and no longer possible (one write) |

Kept, because it is about runtime and not about old data: a failed reattach or an unresolved restore of a **live** session deletes nothing.

## 2. Must-fixes

| # | Finding | Checked in source | Resolution |
|---|---|---|---|
| sol dev 1, Fable dev 1 | a backgrounded command never finishes; docking loses the turn | **True.** `markBackgrounded` sets `endTime` and unbinds the route; `sm:exec:complete` returns at `if (!processId) return` (`execution-actions.svelte.ts` ~1180). `inline-pty-dock.ts` (~89–116) calls `ctx.retireExecution(executionId)` and creates a tile with `attachSessionId: daemonProcessId` | Completion is the turn's; `endTime` is presentation. `sm:exec:complete` calls `turnIndex.finished` before its route check. `process:exited` (one handler, `desktop.svelte.ts` ~1202) calls `finishedByWorkKey('pty:'+id)`, which serves a block and a tile alike. Docking is `turnIndex.promote(workKey, …)` before the retire; the retire hook removes a turn only if it still points at the retired id. Tests: background → completion; task worker → dock → exit → reload with one ending, one generation, and Open worker reaching the tile. SPEC 2.5, 3.8, 9.3 |
| sol dev 2 | observation not implementable against the DOM | **True.** `.chat-header .status` (`AiChat.svelte:500`) is a sibling of `.messages` (535) under `.ai-chat` (491); an observer delivers changes only | The decision is **one geometry check** at the ending: `tick()`, then `getBoundingClientRect()` for each target against its clip root. Chat status against `.ai-chat`, the turn end against `.messages`. Observers give hints only. Mounted tests: a fully visible chat whose geometry does not change; a tall block whose result line is inserted by the ending. SPEC 3.1 |
| (same) | when does the result line exist | — | A property of the block: **taller than its pane when it ends**. Decided by one comparison, kept in `ExecutionRenderState`, re-derived on first mount after a reload. Drawn in `mockup-app`: a tall failed block and a tall successful one, both themes, as a muted footer reusing the header badge |
| sol dev 3 | B8 identity and generations | **True** of v5's design | Key = `inbox.t.<threadKey>`, derived, never minted. **One row per thread** holding the generation, the working mark and the current return. One conditional write: `gen` greater, or equal with a newer `(rev, by)`. `ui:pref:rekey {from,to}` in one transaction, destination wins. Listing by a `seq` column assigned in the writing transaction. Acceptance: two windows on one thread; a stale return after a newer turn; a write racing a list. SPEC 3.7, 11 |
| sol dev 4, Fable dev 2 | B9's boundary | **True.** `ResumeAsync` holds `_deliverGate` only for the snapshot branch (`_hasScreen`), releases it, then calls `DeliverAsync` (`PtyOutputPump.cs` ~401–452). `_claimEpoch` and `_ring.NewestSeq` exist and are read under `_lock` there | Capture `replayCutoff` and the epoch with the claim; emit `process.replayed {processId, watermark, claimEpoch}` inside the delivery loop after the cutoff chunk, or at once for an empty ring; a failed send stays owed; the page ignores another epoch's marker. Four pump tests. SPEC 3.7, 11 |
| (same) | phases | — | 2b-i storage → 2b-ii watched + the producers of working marks → 2b-iii restore and reconcile. 2b-ii states its limit (nothing reconciled after a reload yet). SPEC 12 |
| sol UX 2, sol dev 5 | task review's data | **True.** `GetDiffSinceBase` returns `null` for a failed `merge-base`, an empty sha and a failed `git diff` (`GitStatusService.cs` ~166–178); `GitRpcHandler.DiffSinceBase` (~266–272) maps all three to `mergeBase: null`; the file count is the parsed sections of a capped stream | **B10**: a paged path inventory (`--name-status`, `--numstat`, untracked) with status letters and totals; a patch per selected path with `partial`; a typed `ok` / `no-merge-base` / `git-failed`. Small–medium; needed by 2b-iv. SPEC 3.8, 11, 12 |
| sol UX 1 | empty pinned project unreachable by keyboard | True of v5's own rules: tree-row controls are `aria-hidden` spans (5.3) and the row did nothing | `Enter` starts **New session here**; the menu names it; the accessible name says project, host and path; with the host unreachable the act becomes **Retry**. Keyboard-only test. SPEC 6.3; menus drawn in `mockup-states` |

No sol must-fix was rejected.

## 3. Should-fixes taken

| From | Item | Change |
|---|---|---|
| Fable UX 6, appearance 3 and 7, sol appearance 4 | continuation mark | a muted hanging `›` opening each continuation line; one extra character of indent; not copied (the well handles `copy`); **Copy command** on the card; in the legend and the contrast table (40 pairs) |
| Fable appearance 2 | a lone `\` | the backslash hangs in the well's right padding where that is wide enough; below 232px the pair breaks as one long token, so the backslash ends the last piece and is never alone |
| Fable UX 5 | Decide later | the countdown sits beside the button in the dialog; drawn |
| Fable UX 7 | project rows look like desktop rows | project and checkout chevrons lead the row; no hover-open affordance |
| Fable UX 8 | present-again rows vanish | listed in Settled today with the reason "watched" |
| Fable appearance 4 | paths broke at hyphens | paths break only after `/` or `.` |
| Fable appearance 5 | "View" orphaned | the short scope line whenever the long one would pass two lines (measured); "1 unwatched · View" at 180px |
| Fable appearance 6 | "4 hosts · connected" | "4 hosts connected" |
| Fable UX 2 | Dismiss | "The worktree and branch are left in place." |
| Fable dev | tombstones and today's readers | tombstones only under `inbox.`; `delete` refuses other keys |
| Fable dev | tie-break after a reload | a refused write whose `current` equals the intended value counts as applied |
| Fable dev | second hygiene rule; estimate | only `desktop-shared.ts` and the two handlers may call `finished*`; estimate raised |
| sol UX | unresolved hidden under Working | "Working 4 · 1 can't verify", with Retry on the row |
| sol UX | review focus wording | focus on the file list, labelled by the heading; a focus target per state |
| sol UX | New task discoverability; dead item | menus drawn; the disabled item becomes "Connect devbox to start a task" |
| sol UX, sol dev | key table still scrolled a well; width assertion forbade a wrapped flag | both corrected |
| sol dev | rune ownership; measurement budget; E2E helpers | derivations live in `DesktopRow`; cells are replaced, not mutated; layout reads are counted; every list helper goes through one `sessionsList()` and E2E starts on the Sessions lens |
| sol appearance 3, 6 | metadata floor; specimen drift | the floor is stated; the review figure shows its scope line; "v4 page" corrected |

## 4. Rejected or limited

| Item | Decision | Reason |
|---|---|---|
| Real app chrome; a live motion check | not done | need the running app; builds are off limits. Both are listed as release gates in 9.3 |
| Fable UX 1 (probe hosts before asking) and Fable dev's stronger proof for Choose host | moot | the chooser is deleted |
| "Both move to the next line" as the only backslash rule | amended | at 180px `--force-with-lease \` is wider than any line, so the rule cannot be met there. The backslash hangs in the padding where it fits; at 180px the flag breaks at a hyphen with the backslash on its last piece (`--force-with-` / `›lease \`). At 208px and at 264px/16px the pair fits on one line |
| **Copy** on every approval card at every width | limited | at 180px and 208px the footer `Snooze · Copy · Open` overflows the card. Below 232px Copy command is in the card's menu |
| Label the empty pinned row's button "New session here" | limited | it truncated the project name at 264px and overflowed at 180px. The button reads **New session**; the menu item, tooltip and accessible name say "New session here" with host and path |
| Dropping `-` as a break character for every over-long token | not done | `-H X-Deploy-Token:…` at 180px would then break mid-word. Hyphen breaks stay for a token that cannot fit; paths are the exception, as decided |
| Persisting the result-line flag | not done | it is one comparison a restored block can make again; nothing stored means nothing to migrate |
| Drawing "Working 4 · 1 can't verify" and the present-again "watched" reason | specified, not drawn | each is one line of text in an existing section |
| A dedicated marks table | no | one row per thread on preference rows gives the same semantics |

## 5. Backend work

| # | What | Size |
|---|---|---|
| B8 (revised) | conditional set on `(gen, rev, by)`, tombstones under `inbox.` only, `rekey`, list by `seq`; five nullable columns and a counter | small–medium |
| B9 (revised) | cutoff per claim, marker in the delivery loop with the claim epoch; quiet timer deleted | small–medium |
| B10 (new shape) | path inventory, per-path patch, typed result | small–medium |

## 6. Not verified

- Nothing was run. No build, no test, no app.
- That `ExecutionRenderState` survives a desktop switch for an ended block in the way the result line needs. I read that the API exists and is the required home for presentation state; I did not trace its lifetime.
- That a new desktop on an unconnected host can be started from a recorded `connectionKey` and profile URI alone, which the empty pinned project's `Enter` assumes.
- The exact statement in `PtyOutputPump` where a claim is taken. I read the snapshot path and the release-then-deliver order; `DeliverAsync`'s loop body I know from the reviewers' reading (~531–559), not my own.
- The PTY restore verdicts' mapping to "alive" and "exited".
- How a docked tile's execution is represented, and so exactly what `promote` receives as the tile's execution id.
- Whether `git diff --numstat` and `--name-status` together stay cheap on a very large change; paging is specified, cost is not measured.
- The hanging backslash. The rule is specified and coded, but no rendered width needs it (`hung 0` on every page): the pair either fits on a line or is broken as one long token. It has not been seen drawn.
- The well's `copy` handler and native selection across forced breaks. The page metric checks only that each token's text equals its source.
- Screen-reader output, real keyboard routing, motion, and the rail beside the real terminal.

## 7. Renders

All twelve PNGs were regenerated by one render after the last mockup change, and every one was viewed after it: `mockup-lenses`, `mockup-app`, `mockup-widths` (six slices), `mockup-states` (four slices), `mockup-legend` (two slices) and `mockup-motion`, each in dark and light.

Page metrics from that render:

- legend, both themes: 40 contrast pairs, 0 below target; 27 working orbs, arc-to-track offset 0.000
- lenses: 0 wrapped tokens
- widths: 0 broken flags, 7 wrapped tokens, 0 hung, 0 lone backslashes, copy text equals source, 0 hidden wells, 0 split pairs
- states: 2 wrapped tokens, copy text equals source

The motion view was viewed as a still only.
