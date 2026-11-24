# Left rail v2 — what changed against every round-1 MUST-FIX

"§" is a section of `SPEC.md`. "Render" is a PNG in this folder (`mockup-<view>-<theme>.png`).
Source evidence is from a read-only check of the repo; nothing was built or run.

Status: **Done** = changed as asked. **Part** = changed, with a stated limit. **Rejected** = not done, with the reason.

## Fable — UX (6/10)

| # | Must-fix | Status | Change | Evidence |
|---|---|---|---|---|
| 1 | `→` has three jobs; host note must be a real focusable child | Done | Host note is a level-2 tree item; `→` only expands/enters children; row actions via menu key or named keys; no `aria-describedby`-only content | §5.1, §5.3 |
| 2 | "Reuses tree context" is false; bare letters vs type-ahead | Done | New `rail` key context; binding table checked against `keybindings.svelte.ts` (`tree`: Space=activate, `I`, `.`); no type-ahead, no bare letters | §5.1 |
| 3 | Enter = primary makes approval accidental | Done | Enter opens; approve only by focused button or click; 400ms inert after movement; full command; Allow/Deny equal weight, fixed position | §3.4; render `states` (focus on Allow) |
| 4 | No find path; off-screen sections; overflow | Done | Filter field (`/`, `Ctrl+F`); "Not open here 3 ↓" jump pill; 10 children then "+n more"; scrolling body | §5.2, §4.1; render `states` (filter, short window) |
| 5 | Pulse hint key does something else; define "most urgent" | Done | `Ctrl+Alt+J` and the pulse both go to the next Needs-you item in Inbox order (kind rank, then oldest `blockedSince`); hint moved to tooltip | §3.8, §3.2 |
| 6 | Truncation at 264 | Done | State word first, `task/` dropped, shorter copy, two-line pulse, not-open rows wrap; rule + 264px fixture test | §7.7; renders `lenses`, `widths` |
| 7 | Parked actions and naming | Done | "Not open here" with "Closed here" / "On devbox"; row click + one labelled button; Shut down in menu; close toast with Undo | §4.3 |
| 8 | Tree semantics, nested interactive, live region | Done | DOM contract; no focusable descendants in tree rows (existing `aria-hidden` close pattern); announcer coalesces, never drops | §5.3 |
| 9 | Tasks need a visible home in the Inbox | Done | Tasks are first-class threads with derived states and an Open → TaskPanel flow | §3.7 |
| 10 | Cross-section dedup; AuthDialog overlap | Done | One host, one card (blocking wins); card says "Dialog open" while the modal is up | §3.1, §3.4 |
| 11 | One act, one name | Done | "Reconnect now" while retrying, "Reconnect" when down, "Diagnose…"; only the applicable acts shown | §2.2, §4.2 |

## Fable — developer (6/10)

| # | Must-fix | Status | Change | Evidence |
|---|---|---|---|---|
| 1 | Selector inventory incomplete; `host-desktops.spec` breaks | Done | Parity table with counts for 25 contracts; `.connection-badge` kept on the host tag with non-empty text; explicit spec rewrite | §9.1, §9.2; counts grepped from `tests/playwright` |
| 2 | One source for Needs you; `blockedSince` at the reporter | Done | `isBlocked()` over primary state, shared with `goto-entries`; `blockedSince`/`prompt` on `AiChatSession`, `since` on `processActivity`; `attentionStore` only escalates | §2.4 |
| 3 | `now` must not feed structural derivation; budget | Done | No clock in `rail-nodes`; per-desktop keyed derive; clocks read by leaves; stated budget + render-count test | §2.5 |
| 4 | Connection claims; listings vanish | Done | Retention per connection key with `stale/asOf/hostLabel`; no user-disconnect special case until B3 | §4.2, §11 |
| 5 | Attempt already on the wire; share with OverlayStack | Done | Rail reads `connectionStore`; `connection-summary.ts` shared with the banner; phase 1b/1c | §4.2, §12 |
| 6 | Projects: G4 not optional; no `latestInfo`; no `taskStore.create` | Done | `RepoIdentity` on every cwd change (B1); `getSessionInfo` only; `startFromCwd` path; worker end observed via execution `endTime` | §6, §3.7 |
| 7 | tablist→tree under-costed; axe in Phase 1 | Done | DOM specified; own phase 1d with axe + keyboard + NVDA script | §5.3, §12 |
| 8 | Split Phase 1; destructive actions separate | Done | 1a / 1b / 1c / 1d; phase 4 for new destructive actions | §12 |

## Fable — appearance (6/10)

| # | Must-fix | Status | Change | Evidence |
|---|---|---|---|---|
| 1 | Truncation; mockup 276 ≠ 264; renders at exact widths | Done | Rails rendered at real 180 / 208 / 264 / 420 / 48 with container queries, plus 264 at 16px font | render `widths` |
| 2 | Small coloured text under 4.5:1 | Done | State text mixed toward `--text-primary`; no opacity dimming; 33 pairs computed in-page over real backgrounds, all pass both themes | §7.2; render `legend` |
| 3 | Healthy too loud | Done | Quiet rows have no orb; neutral pips; arc turns only while output flows; one loop per fact; static footer | §7.1, §7.5, §7.6 |
| 4 | Neutral connected chip | Done | Neutral tag, 6px profile mark | §4.2; render `lenses` |
| 5 | Monogram tiles; no active+attention gradient | Done | 24px tiles with corner badge; selection / attention / focus are separate channels | §7.4; render `states` |
| 6 | Dedicated 12px icon set, real cog | Done | 12px row set + 16px chrome set, shown at 3× | render `legend` |
| 7 | Orbs distinguishable still | Done | Heavier arc, slash ring, square for failed; greyscale + motion-off strip | render `legend` |
| 8 | Dark card depth inverted; three frames on selected card | Done | Cards on `--surface-overlay` with top highlight; selection is one inset outline | render `lenses` (dark) |
| 9 | Prototype the motion | Done | Live thumb slide, count roll, pulse flash, settle collapse + Undo; filmstrip for the static render | `mockup.html?view=motion` |

## sol — UX (7/10)

| # | Must-fix | Status | Change | Evidence |
|---|---|---|---|---|
| 1 | Complete task-triage flow | Part | Task states, Inbox → task → Diff/Finish, creation entry, what returns it. **Limit:** review happens in the existing right-rail `TaskPanel`; no new review screen | §3.7 |
| 2 | Separate navigating from deciding | Done | As Fable UX 3, plus pending/success/failure states and the where-line | §3.4 |
| 3 | Consistent source-driven resolution rules | Done | Lifecycle table; seen ≠ settled ≠ answered; focus placement; snooze wake without focus theft | §3.3, §3.5 |
| 4 | Projects dependable | Done | Pinned projects + New session; verified roots; "Unknown repository" vs "No repository"; worktrees under parent; branch per checkout | §6 |
| 5 | Keep remembered remote desktops; explain Parked | Done | Stale listings kept; "Not open here"; "recorded processes" | §4.2, §4.3 |
| 6 | Keyboard and screen-reader contract | Done | Standard tree + menu key; Tab through Inbox buttons; focus vs current; tabpanels; keyboard resize and section collapse | §5 |
| 7 | Prove readability at 208/264, larger font, short height | Done | Renders at each; short-window render; computed contrast | renders `widths`, `states`, `legend` |
| 8 | Stable ordering; no unsolicited expansion; find | Done | Immutable order keys; no auto-expand; per-lens focus/scroll; filter linked to Go to | §3.5, §4.1, §5.2, §2.5 |
| 9 | Host/origin identity where actions happen | Done | Host tag on children that differ from the parent; desktop breadcrumb in Projects; host named in every act; tag text kept at every width | §4.2, §6.3, §7.7 |

## sol — developer (6/10)

| # | Must-fix | Status | Change | Evidence |
|---|---|---|---|---|
| 1 | Inline terminals in the node model | Done | Discriminated `RailNode` incl. `terminal` (execution id, owner, daemon process id); narrow snapshot seam | §2.3; `findDaemonProcessOwner` is the scan being exposed |
| 2 | Inbox identity and lifecycle contracts | Done | Stable thread keys, `PromptRef.requestId`, acts registered on the session and validated at click time | §3.1, §3.4, §2.4; `claude-messages.ts:33`, `acp-chat-state.svelte.ts:29` |
| 3 | Host disconnect ≠ `sm:disconnect` | Done | `connection:detach {connectionKey}` via a new store wrapper | §4.2; `ConnectionHandler.HandleConnectionDetach` |
| 4 | Authoritative project membership | Done | B1, handles `.git` files | §6.1; `PsRpcHandler.cs` 817–830 uses `Directory.Exists` only |
| 5 | Membership for independently bound work | Done | Launch binding table; project row persists while anything is bound | §6.2, §6.3 |
| 6 | Task integration | Done | Execution-id worker resolution, refresh on end, `task-reveal` store | §3.7 |
| 7 | Selector and interaction inventory | Done | Includes the 200px width contract and collapse behaviour | §9.1 |
| 8 | Rune wiring | Done | `SvelteSet`, per-lens retained state, `rail-sources.ts` adapter for the context-provided overlay manager | §2.3, §2.5 |
| 9 | Full interaction contract in Phase 1; multi-desktop tests | Done | Phase 1d; test list | §5.1, §9.3, §12 |
| 10 | State contradictions | Done | Leaf order unchanged; parent prefers a *reachable* question; stale prompt on a down host not actionable; cached vs never-loaded hosts | §2.4, §4.2 |

## sol — appearance (7/10)

| # | Must-fix | Status | Change | Evidence |
|---|---|---|---|---|
| 1 | Names over instrumentation | Done | Names first, state word leads meta, ages/pips yield first | §7.1, §7.7; render `widths` |
| 2 | Composited contrast, button labels | Done | Accent fills use `--on-accent` (5.65:1 dark); Allow/Deny are neutral buttons | render `legend` |
| 3 | Separate selection, attention, focus | Done | Three channels, shown together | §7.1; render `states` |
| 4 | Less redundancy, aligned columns, badge meaning | Done | One glyph column; the only pill count is Needs you | §7.4 |
| 5 | Redraw glyphs; light working track | Done | SVG orbs; arc 1.9px carries the state, track is decoration | render `legend` (light) |
| 6 | Stricter motion budget | Done | Budget table | §7.6 |
| 7 | Mockup must match | Done | Scrolling bodies, complete Inbox, real sliding thumb, local host tag on the first project, whole-app composition | renders `lenses`, `app`, `motion` |

## Rejected or limited, and why

| Suggestion | Decision | Reason |
|---|---|---|
| Raise the minimum width to 208 (sol UX, v1 spec) | Rejected | Coordinator decision: keep 180 and the stored width. At 180 a long command title can still elide; state word and host do not (§7.7) |
| `Ctrl+Alt+digit` lens keys | Rejected | AltGr on Windows types characters in a terminal. Lens actions exist unbound; `Ctrl+PageUp/PageDown` cycle inside the rail |
| Type-ahead in the tree | Rejected | Clashes with command letters and does not scale; the filter replaces it |
| A separate "Broken" Inbox section | Rejected | T3 model: reconnecting is Working, unreachable is Came back, credential is Needs you |
| Kind glyph **and** orb on every row (v1) | Rejected | One glyph column; quiet rows show kind, others show state, the kind is in the meta text |
| Next-retry countdown | Rejected | Not on the wire; attempt n of m is |
| "Disconnected by you — not news" special case | Deferred | Needs backend reason (B3); until then a user disconnect reads as disconnected |
| A dedicated task review screen (sol UX 1) | Limited | Reuses `TaskPanel` Diff/Finish with a reveal API; a new surface is outside a rail redesign |
| Inbox items for a detached desktop's agents | Limited | Their chats are not in memory; the row says "Reattach to see its agents" (§2.3) |
| Live multi-window agreement on Inbox marks | Deferred | `ui:pref` JSON now; daemon-owned marks listed as B5 |
| T3's pinned threads, PR auto-settle, sweep-select, usage-limit status | Rejected | §10 |

## Not verified

- Nothing was built, and no test was run (another agent is working in the repo). All source claims are from reading files.
- The mockup is static HTML with hand-written content. Contrast numbers are computed by the page from the copied theme values, not from the app.
- Renders were inspected at 180 / 208 / 264 / 420 in both themes for the Sessions and Inbox lenses; the Projects lens was inspected at 264 only.
