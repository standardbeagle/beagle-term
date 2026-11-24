# Left rail v3 — what changed, against the round-2 reviews

Round-2 scores: Fable UX 8, developer 7, appearance 8; sol UX 8, developer 7, appearance 8.
Every MUST-FIX from the six reviews is listed below with its resolution and where to check it.
"§" is a section of `SPEC.md`; renders are `mockup-<view>-<theme>.png`.

Nothing in the repository's source was changed, and nothing was built or run. Everything here is a design claim checked against source by reading, or against the mockup by rendering. Section 4 lists what was not verified.

## 1. Coordinator decisions

| # | Decision | Resolution | Evidence |
|---|---|---|---|
| 1 | Inbox stays emptiable | Work that ends while its pane is visible, its desktop is active and the window is focused creates no row, success or failure. 5s is a floor only. E2E: a watched 6-second command creates no row; the same command unwatched creates one | §3.1, §3.3, §9.3 |
| 2 | Settle discoverable | Resting ✓ on every To-review row at ≥ 232px; on the focused/hovered row below that. The hint ships in 2b with the feature | §3.4; `lenses` (Inbox), `widths` (180, 208), `states` (Inbox in use: hint + focused row) |
| 3 | Closed desktops | Close toast names working and blocked agents; Closed-here row shows the state recorded at close; backend B6; scope line in the Inbox footer and scoped Inbox-zero copy | §4.3, §11 B6; `states` (Close toast, Inbox zero), `lenses` (footer, "scratch") |
| 4 | Snooze | Needs-you: 30 min (default) or 2 h. "Until it asks again" only for To review and Working. Replace-server question is not snoozable. The orb stays in the trees; header says "1 waiting on you". `attentionStore.mute(source, requestId, until)`; settle never clears attention | §3.5; `lenses` (Snoozed header) |
| 5 | Rename "Came back" | **To review**. Half of what the section holds did not come back (lost sessions, unreachable hosts, notices); what they share is that each deserves a look and none needs an answer. Row copy stays literal | §3.2 |
| 6 | Reconnect | `reconnectHost(key)` in `connection-summary.ts`: `request('connection:reconnect')`, read `triggered`, fall back to `sm:reconnect` for the session managers on that key; contingent backend B4. Shared with the banner. E2E for WSL and SSH | §4.2, §11 B4, §9.3 |
| 7 | Live-terminal index | `turn-index.svelte.ts`, written at three transitions, never derived from `executions`. Budget row: an output chunk causes 0 derivations and re-renders 0 rail rows. `findDaemonProcessOwner` is neither exported nor extracted; **`desktop.svelte.ts` gains about 6 lines** (three calls + import) | §2.5, §8 |
| 8 | Marks survive reload | Return records are written once at the transition and persisted with `returnedAt`; a table names the durable source per kind; agent threads key by persisted attachment id with `rekey` on bind and on resume; reload test; `rail-marks.svelte.ts` is in the file list | §3.7, §8, §9.3 |
| 9 | Selector parity | `.state-indicator` always rendered with `state-idle`/`state-executing`, visually empty when idle but sized, so `sidebar-interactions.spec.ts:239–251` passes unchanged. `.card-header` dropped. Counts corrected (`desktopSidebar()` 11/5, `.resize-handle` 2/2). Rows added for click-activates, double-click-renames, chevron-toggles | §9.1 |
| 10 | Prompts | `promptOf` is a provider getter over its own state. One act model: the mounted chat registers its answer function by request id. Copilot permissions already have `requestId`. Reporter's options, capped at 3, else Open. Question and input cards specified. `isBlockedNode(n)` / `isBlocked(item)` / `isEligible(item, marks)` over an `InboxItem` union | §3.6, §2.4; `states` (question card, five-line request) |
| 11 | Phasing | Tree roles land with the first child rows (1c). 1a covers only what today's UI uses. Phase 2 → 2a read-only, 2b marks, 2c inline approval. `DockCard`, `gotoStateOf`, `nextNeedingInput` in the touched-files table. Rail pre-empts `Ctrl+arrows` and `Ctrl+W`. `Ctrl+F` dropped | §12, §8, §5.1 |
| 12 | Empty/error states | Table restored, in 1b, with `sidebar-desktops-empty` and its parity row. Row buttons described as `DesktopCard`'s `<span>` + `onmousedown`, no `tabindex`. Accessible names say what Enter does | §4.4, §5.3, §9.1; `states` (bottom row) |
| 13 | Appearance | See section 2, "Fable appearance" and "sol appearance" | |
| 14 | sol-only items | See section 2, the three sol tables | |

## 2. MUST-FIX items, review by review

### Fable — UX (8)

| # | Must-fix | Resolution | Evidence |
|---|---|---|---|
| 1 | Inbox can't be emptied: watched endings enter | Watched rule; E2E for a watched 6s command | §3.1, §9.3 |
| 2 | Settle is hover-only | Resting button, focused-row rule, hint in 2b | §3.4; `lenses`, `widths` |
| 3 | Closed desktops are a blind spot | Toast, state at close, B6, scope line | §4.3 |
| 4 | "Until it asks again" hides a block | Timed snooze only for blocked items; orb stays; "n waiting on you" | §3.5 |
| 5 | Empty/error states dropped; nested-interactive wording; names say what Enter does | Table in 1b; span + `onmousedown`; names | §4.4, §5.3 |

Should-fix taken: rename; ACP option lists capped at 3; question/input cards; `Ctrl+Alt+J` with the rail collapsed (§3.9); undo lasts until the next undoable act and is announced (§3.4); "+n more" keeps position order (§4.1); tooltips on icon tabs; button under the text when the name would be cut (§7.7); close toast names the desktop; Enter on a host note acts and the name says so.

### Fable — developer (7)

| # | Must-fix | Resolution | Evidence |
|---|---|---|---|
| 1 | Reconnect by key is dead on WSL and on SSH after Disconnect; `triggered` unread | `reconnectHost` with the `sm:reconnect` fallback; B4 contingent; the post-detach state of session managers is named as untraced and put in 1d's acceptance | §4.2; `ConnectionHandler.cs:154–169` |
| 2 | Inline-PTY input re-derives per output chunk | Turn index at three transitions; per-id activity cells; derivation-count test | §2.5 |
| 3 | `returnedAt` and thread keys not reload-stable; `rail-marks` missing; resumed chat is a new journal entry | Return records; rekey on bind and resume; file listed; reload test | §3.7 |
| 4 | Parity table wrong | Corrected (decision 9) | §9.1 |
| 5 | `prompt` as a copy; act registration; Copilot `requestId`; `isBlocked` signature | Decision 10 | §3.6, §2.4 |
| 6 | Phasing invalid | Decision 11 | §12 |

Should-fix taken: `DockCard`/`unverified`; `nextNeedingInput` rewrite with a thread-key cursor; capture-listener pre-emption; `KeyContext` union, `KEYMAP`, help overlay and shortcut settings listed as touched; node `disconnected` comes from `connectionStore`; B1 names its delivery field; marks writes debounced; snooze suppression in the store; Close-Undo restores position.

### Fable — appearance (8)

| # | Must-fix | Resolution | Evidence |
|---|---|---|---|
| 1 | Unmanaged wrapping (dangling "·", breaks at hyphens and inside flags, 3-line rows, floating age) | Phrases are no-wrap units carrying their own separator, clipped at line starts; tree rows ≤ 2 lines, extra phrases dropped whole; no hyphen breaks; ages pinned to line 1; command text breaks at spaces and after `/`, never inside a flag | §7.4; `lenses`, `widths`, `states` (five-line request) |
| 2 | Header cramped at 264 and at 16px | Filter button moved to the first section line; tabs switch to icons by measured overflow | §7.7; `widths` (264px/16px) |
| 3 | Narrow-width contradictions | Partly: not-open buttons go under the text below 232 ("nightly-build" whole at 180 and 208); To-review titles may take 2 lines; tree titles still elide at the end below 264 (see section 5); toast has its own row and no key hint; fixture test extended to 180/208/264@16 and toasts | §7.7; `widths` |
| 4 | Badge/pips colour-only, too small, low contrast | 12px orb-shaped badges; five pip shapes in one neutral colour at ≥ 3:1; dashed tile border ≥ 3:1; both in the greyscale strip and the contrast table | §7.5, §7.2; `legend` |

Should-fix taken: one signal per fact on parents; static orbs on Inbox cards; docked jump bar; folder tile for path rows; "· seen" dropped; Inbox-zero flourish; tile tint; full-window app render with the footer.

### sol — UX (8)

| # | Must-fix | Resolution | Evidence |
|---|---|---|---|
| 1 | Task review has no destination | "Review changes" opens the existing `gitStatus` widget panel (per-file patches) on the task's worktree; "Open worker"; Settle / Continue / Finish kept distinct | §3.8; `TaskPanel.svelte:35–37`, `GitStatusWidget.svelte` |
| 2 | Coverage limitation not visible | Scope line; scoped Inbox-zero sentence | §4.3; `lenses`, `states` |
| 3 | Durable entries separate from live nodes | `ReturnRecord` | §3.7 |
| 4 | Keyboard/SR contract contradictions | Space, `/`, tablist arrows, checkout level, no top-level group, Inbox focus model, collapsed activation, focus recovery — each stated once | §5 |
| 5 | Reshuffling in "+n more"; focus recovery beyond the Inbox | Position order; one recovery rule for every lens | §4.1, §3.9 |
| 6 | Disambiguation | Owner on same-name repos; path tail on same host+branch checkouts; host on To-review rows; per-child host tags on a mixed desktop; where-line names the host | §6.3, §3.6; `lenses` (Projects: "acme", "jdoe (fork)") |
| 7 | Failure/expiry/empty states | Replace question not snoozable, shows its expiry, becomes a notice; the 4.4 table | §3.5, §3.3, §4.4 |

Should-fix taken: snoozed items shown in trees and excluded from the pulse; a pin path in the empty state; peek stays while the pointer is on it; chevron and name are separate targets.

### sol — developer (7)

| # | Must-fix | Resolution | Evidence |
|---|---|---|---|
| 1 | Canonical data model (ended turns, panels, unknown worker) | Turn index + return records; `panel` node; `worker: 'unknown'` | §2.3, §2.5, §3.7 |
| 2 | Return generations, thread identity, pruning, cap | §3.7 in full | |
| 3 | Snooze contract with `attentionStore` | Stable source key, `mute`, blocked vs eligible, store-owned timers, tests | §3.5, §2.4 |
| 4 | Credential → host | B7 + request-keyed queue + two-host test; listings keyed by connection key | §3.6, §4.2, §11 |
| 5 | Approval adapter keeps provider option ids; incomplete context | `PromptView.options` carry the reporter's ids; `complete: false` → Open only | §3.6 |
| 6 | Invalidation design | Per-id activity cells; identity-preserving nodes; reactive slot registry with disposer; derivation-count test; ordinary commands get a working state | §2.5 |
| 7 | `unverified` is not lost; `daemon-stopped` has no session ids; dedup | Own status and copy with Retry; one notice per host; interruption overrides its node | §2.4, §2.3 |
| 8 | Repo freshness | Launch binding separate from refreshable identity; sequence ordering; `setCwd` clears; daemon-side normalisation | §6.1 |
| 9 | Parity and phase details | §9.1, §12; predicate lands with its first consumer; mounted axe | |

### sol — appearance (8)

| # | Must-fix | Resolution | Evidence |
|---|---|---|---|
| 1 | Glyphs broken through `<use>` | Inline paths; the animated part is a real element; inner marks are in the contrast table | §7.5; `legend` (3× strip) |
| 2 | Responsive type in header and Projects | Measured header; breadcrumb shown whole or not at all; three lenses at 180, 208 and 264@16px rendered | §7.4, §7.7; `widths` |
| 3 | Card zones, paired buttons, wrap origin | Grid zones (orb / title / age; where; request; decision grid; secondary row; expiry); two equal columns, one below 200px | §3.6; `lenses`, `states`, `widths` |
| 4 | Duplicated attention framing | Parents carry the badge only; active + attention + focus drawn on one row | §7.1; `states` (first figure) |
| 5 | Motion proof | One rule set for reduced motion, dormant and motion-off; toast expiry in the prototype | §7.6; `motion`, `mockup.html?view=motion&dormant=1` |

Should-fix taken: hierarchy by weight and space; `--font-mono` for commands; no card shadow; whole-window composition.

## 3. Rejected or limited, and why

| Item | From | Decision |
|---|---|---|
| `Ctrl+F` for the filter | v2, Fable dev | **Dropped.** WebView2's own find accelerator is not disabled anywhere I could find, and I could not run the app to check. `/` and the button remain |
| "Mark watched completions as seen, but keep the row" | sol dev | **Rejected** in favour of decision 1: a watched ending makes no row. Keeping rows for things the user saw end is what made the Inbox a log |
| Watched **failures** enter as seen rows | implied by sol UX | **Rejected** for the same reason; the failure is visible where it happened. Left as open question 3 |
| Manual "group this fork with…" | v2 open question | **Rejected.** Forks are told apart by owner on the row; hand-made grouping is state to persist and explain for a rare case |
| Answering questions or typing input in the rail | sol UX (suggested option) | **Rejected.** "Answer in chat" / "Go to terminal". A second input surface for agent text is a second place to send the wrong thing |
| Exporting or extracting `findDaemonProcessOwner` | decision 7 offered it | **Not needed.** The turn index is written at the transitions, so the closure stays private; the cost is ~6 lines in `desktop.svelte.ts`, said plainly |
| B4 (by-key reconnect in the backend) as a prerequisite | Fable dev | **Contingent**, not required: the `sm:reconnect` fallback covers every case where a session manager exists; B4 is needed only for a host with none |
| Inbox items for closed desktops now | Fable UX, sol UX | **Limited** until B6. The UI says so in three places instead of pretending |
| Live two-window agreement on marks | sol dev | **Deferred** (B5) |
| Demonstrating the whole keyboard contract in the prototype | sol UX | **Limited.** The motion view proves arrows, tab switching, Enter-opens, Delete-settles, undo. The page header says what it does not prove |

## 4. Not verified

- Whether `Ctrl+F` opens WebView2's find bar in Photino (hence dropped).
- What session managers are told after `connection:detach`; put into phase 1d's acceptance.
- That `toBeVisible()` passes for a transparent, sized `.state-indicator` — true by Playwright's definition (non-empty box, not `visibility:hidden`), not run.
- The derivation budget: designed, not measured.
- That no registered answer act can outlive its request in all three providers: the registry is keyed by request id, but the unregister points were read, not exercised.
- B1's delivery point ("the per-command completion payload") was not traced to a specific DTO.
- The selector counts were taken with grep over `tests/playwright` on this branch; another agent is working in the repo, so they may move.
- Contrast is computed from the mockup's copy of the tokens, not from the theme files.

## 5. Renders inspected

I looked at every render listed here after the final change to `mockup.html`, at full size:

`mockup-lenses-dark`, `mockup-lenses-light`, `mockup-app-dark`, `mockup-app-light`, `mockup-widths-dark`, `mockup-widths-light`, `mockup-states-dark`, `mockup-states-light`, `mockup-legend-dark`, `mockup-legend-light`, `mockup-motion-dark`, `mockup-motion-light`.

Contrast as computed in the page: 39 pairs, 0 failing in either theme.

Known imperfections left in the mockup, on purpose or for lack of a better answer:

- At 180px long titles elide at the end: "dotnet watc…", "fix the log…", and the desktop name "data-migrati…". At 208px and at 264px with a 16px font the agent title still elides ("fix the login r…", "fix the login redir…"). State words, ages and host tags never do. A reviewer who wants no elision at all below 264 will not find it here.
- At 180 and 208 the Snoozed header shortens to "1 waiting".
- In the Close-toast figure the list scrolls behind the toast's row, so the last visible row is cut by the scroll edge.
- Where a breadcrumb does not fit whole it is omitted, so two rows in one list can differ in whether they show it.
- The app view's terminal and right rail are schematic.
