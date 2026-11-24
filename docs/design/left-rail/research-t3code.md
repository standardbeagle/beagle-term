# Research: T3 Code sidebar / task inbox and Theo Browne's agent-UI opinions

Date: 2026-11-22. Repo read at `pingdotgg/t3code` main, commit `c9e9e7d36a91044bdcd9c7e1163c97de297f5bde`
(https://github.com/pingdotgg/t3code, ~70k stars, MIT, "The open-source control plane for coding agents").
Confidence tags: [SRC] = read from source/docs in repo (first-hand). [2ND] = third-party summary of a Theo video/tweet (not verified against the video). [UNVERIFIED] = could not reach.

Limits of this research: x.com returned HTTP 402 and fxtwitter returned nothing, so Theo's tweets are known only through search-result snippets and
a blog that quotes them. No YouTube transcript was reachable; the video content below comes from BigGo/GitHub-issue/blog summaries. Treat exact wording of
quotes marked [2ND] as approximate.

---------------------------------------------------------------------------------------------------

## 1. T3 Code: how the sidebar actually works  [SRC]

Files read (all under https://github.com/pingdotgg/t3code/blob/main/):
- `docs/user/thread-sidebar.md` (user-facing behavior spec, the best single document)
- `docs/user/keybindings.md`, `docs/user/mobile-notifications.md`, `docs/user/multi-repo-projects.md`
- `apps/web/src/components/Sidebar.logic.ts` (sections, statuses, pills, folder dot, sorting)
- `apps/web/src/components/ThreadNotificationCoordinator.logic.ts` (when to notify)
- `apps/web/src/components/Sidebar.snooze.ts`
- `packages/client-runtime/src/state/threadInbox.ts` (the "inbox return" tracker and sort keys)
- `packages/contracts/src/settings.ts` (sort-order and grouping enums, auto-settle bounds)
- PR #4068 "Pure black dark theme" body (introduced Sidebar v2 beta): https://github.com/pingdotgg/t3code/pull/4068
Not read in depth: `SidebarThreadRow.tsx` (1981 lines), `ThreadStatusIndicators.tsx` (1116 lines), `threadSettled.ts`, mobile sidebar.

### 1.1 Data model: a thread is the unit, not a session
- A **thread** is a durable server-owned conversation for one task (provider, model, workspace, messages, approvals, PR links). A **project** is a directory root, environment-local
  (two machines with the same repo = two project records) - https://flaviocopes.com/t3-code [2ND, consistent with source].
- A thread may have **no project** (scratch folder `~/.t3/scratch/<date>-<first words>-<id>`, later "Turn into project") [SRC thread-sidebar.md].
- Each thread can run in its own **git worktree** ("New worktree") or share the checkout; threads sharing a checkout refuse a branch switch while one is working [SRC thread-sidebar.md; README].
- Subagents, side chats, and linked-machine threads are child threads that open in a right-hand panel, not as sidebar rows. Side chats "do not show in the sidebar" [SRC thread-sidebar.md].
- Server-side metadata (pin order, settled, snooze, last-visited, PR link) is saved on the server so it syncs across desktop/web/phone [SRC thread-sidebar.md].

### 1.2 Sections (lifecycle buckets)
`type SidebarSection = "pinned" | "active" | "working" | "snoozed" | "settled"` (Sidebar.logic.ts:201).
Resolution precedence (`resolveSidebarThreadSection`): snoozed > settled > pinned > active. "Working" is a separate fold-out of active (beta, default on).
- **Pinned**: above everything, manually ordered, drag to pin/unpin. Pinning does not prevent auto-settle; settling removes the pin.
- **Active**: ordered by "when each thread last came back to you" when the Working section is on (so no manual drag order); otherwise saved manual order, new threads on top. "Thread activity does not change the order" in manual mode.
- **Working (beta)**: collapsed section below active holding threads that are working or waiting on things they will resume from (subagents, PR checks running, Claude monitors, background commands). "A thread returns to the top of the active list when it finishes, fails, or needs an approval or answer." Sorted by last time *you* sent work (`sortWorkingThreadsBySend`).
- **Snoozed**: hidden shelf with a wake time. Snooze presets are configurable (e.g. 3h, 9 PM tomorrow); Custom date/duration; "Snooze until reset" for usage-limit stops. A snoozed thread stays hidden while the agent works, but "comes back early for an approval, a new question, a failed run, or a message or answer you send."
- **Settled**: "finished work" shelf at the bottom; not archive, not delete. Settle/Un-settle/Snooze/Archive each show an Undo toast for 5s; `mod+z` is `thread.undo`.
- Archive exists separately (Settings > archived threads panel).

### 1.3 Per-thread status (the attention vocabulary)
`SidebarThreadStatus = approval | input | request | preparing | working | waiting | failed | limited | ready` (Sidebar.logic.ts:919).
Derivation priority in `resolveSidebarThreadStatus` (first match wins):
1. `approval` - pending tool/command approval (or subagent approval)
2. `input` - agent asked the user a question (or subagent user_input)
3. `request` - a guest (shared-link visitor) is waiting on the owner
4. `waiting` - running but blocked waiting on another thread
5. `preparing`, then `working` (queued/starting/running/waiting runtime)
6. `waiting` when runtime idle
7. `failed`, or `limited` when `lastErrorClass === "usage_limit"`
8. `ready`
Notes worth stealing:
- Blocked-on-user outranks busy, same as our activity-state doc.
- "Sidebar row status: a failure the user has already opened settles to ready, like Done" (`resolveSidebarRowStatus`, uses `hasUnseenRunFailure`). Failed is dismissed by *looking*, not by an explicit action.
- Unread completion is purely `latestRun.completedAt > lastVisitedAt` (`hasUnseenCompletion`); interrupted/cancelled runs never count as unseen completions. `lastVisitedAt` is server-synced.
- The pill taxonomy (`resolveThreadStatusPill`) adds user-facing labels and colors: Pending Approval (amber), Awaiting Input (indigo), Guest Request, Working (sky, pulse), Connecting (sky, pulse), Waiting (muted), Failed (red), **Plan Ready** (violet; plan-mode run settled with an actionable proposed plan), **Completed** (emerald, only while unseen). A code comment: "A failed run goes to the inbox even while background work holds the thread."
- `shouldRecedeSidebarThread`: rows visually *recede* (dim) when working/preparing/waiting, or when ready/approval-but-already-seen; they never recede when `input` or `request`, or when active/selected. So "needs an answer" is the loudest state, approvals once seen get quiet.
- Window title also reports state ("approval", "input", "working") via `resolveWindowTitleThreadStatus`.

### 1.4 The inbox mechanism (packages/client-runtime/src/state/threadInbox.ts)
- `sortInboxThreadsByReturn`: sort key = max(createdAt, unsettledAt, latestRun.requestedAt, latestRun.completedAt, observedReturnAt), newest first, ties by id. I.e. "when did this thread last come back to me or get touched by me".
- `createInboxReturnTracker`: a module-level tracker that remembers when a thread *stopped working* (`returnedAt`), with a **2s grace** (`WORKING_EXIT_GRACE_MS`) so an orchestrator run that ends just before its continuation does not flicker to "done"; no grace if the run ended >60s ago (`STALE_EXIT_MS`, e.g. finished while client was closed). Pinned/archived/settled/snoozed threads are excluded from the shelf hold; actionable states (approval, input, plan ready, failed, error) are never held. Comment: "Only shelf placement is held: execution state and attention requests stay authoritative."
- `isThreadWorking`: false whenever a pending approval/input/subagent request exists, and false for a plan-mode thread whose plan is ready.

### 1.5 Auto-settle (the "empty the inbox" automation)
- Defaults in docs: settle after **7 days** inactive; settle when linked PR merged; closed PR can also settle an idle thread. Settings range 1-90 days (`SidebarAutoSettleAfterDays`, source default 7). (The original v2 beta used 3 days per PR #4068 and the 2026-07 video summaries; docs now say seven.)
- Blockers: work in progress, pending approvals/questions, background work being awaited. Only the user's own messages "resume" a settled thread, not background-triggered turns.
- Per-thread override: Auto-settle behavior -> Never / Follow settings. Actions can run on settle (`runOnSettle`, e.g. `cargo clean`; `stopOnSettle` for terminals).
- Server runs these rules even when all clients are closed. PRs are discovered server-side from the thread's branch.

### 1.6 Grouping and project view
- Default Sidebar v2 is a **flat thread list**, not project-grouped; a project dropdown filters it (`Cmd+K` palette also searches threads by title, branch, PR, project; message-content matches listed under "In messages").
- Optional **Labs: "Boring sidebar (group by project)"**: one folder per project, pinned projects first, archived project folders last, empty projects hidden unless pinned or filtered. A **closed folder shows its thread count and a dot** from `resolveSidebarFolderDot`: priority `attention` (input/approval/request/limited) > `failed` > `unread` (ready + unseen completion) > `working` > none. "Waiting threads stay quiet." Pinned stays above folders; Snoozed and Settled below. Drag-to-reorder and Working section are off in this mode.
- Project grouping across machines: `SidebarProjectGroupingMode = repository | repository_path | separate` (default `repository`), so the same repo on two environments can collapse into one logical project.
- Project sort: `updated_at | created_at | manual`; thread sort `updated_at | created_at` (settings.ts:75-81). `sortLogicalProjectsForSidebar` sorts projects by activity of their non-archived threads.
- New thread: project picker when >1 open project; Shift-click starts in the current project; per-folder pen button; `Cmd+1..9` jumps to first nine threads ("follow the current list filters and order"); `mod+alt+n` project-less thread.
- A "project" can span several repos (docs/user/multi-repo-projects.md).

### 1.7 Triage actions
Per row/menu: Pin/Unpin, Settle/Un-settle, Snooze (presets, custom, until limit reset)/Wake, Archive, Regenerate title, Copy link/thread ID, link/unlink PR, drag files onto a row to attach them, Auto-settle behavior. Bulk: Shift-click multi-select to snooze/settle several; press Settle and drag to sweep-settle everything between; drag between sections performs Pin/Unpin/Settle/Un-settle/Wake with the verb shown on the dragged card. Approval/answer happens in the thread's composer (`ComposerPendingApprovalActions`, `ComposerPendingUserInputPanel`) and from the phone via notification. Limit stops: Resume, Resume at reset, Snooze until reset. Keyboard: `mod+z` undo, `mod+1-9` jump, `mod+k` palette, `mod+Enter`/`mod+Alt+Enter` send-and-start-new-in-background, `thread.stop`. I did not find in the docs a dedicated "mark read" command: read state is implicit (opening the thread updates `lastVisitedAt`).

### 1.8 Notifications  [SRC ThreadNotificationCoordinator.logic.ts, mobile-notifications.md]
- Two kinds only: `input` (approval/question) and `completion`. A gate dedupes per thread: input notifies once per distinct request id until the thread stops needing attention; completion notifies once per completedAt.
- Suppressed for: archived, "quiet" (user is looking / stopped runs), snoozed (including a completion that landed during snooze), first sighting after load.
- Background-wake completions (progress ticks from a monitor) wait **5s** (`RELEASED_COMPLETION_GRACE_MS`) to confirm it is the final one.
- Sounds: `notification-input.mp3` vs `notification-completion.mp3` (distinct sounds for needs-you vs done).
- Mobile: push for finished / failed / approval / input; iOS Live Activity, Android Live Updates; foreground = silent; viewing on another device does not silence the phone.

---------------------------------------------------------------------------------------------------

## 2. Theo's opinions

### 2.1 Primary, short quotes (from search snippets; original tweets not fetchable)
- On launch: "T3 Code is here. I shot a short video about why we built it and why I'm so excited." https://x.com/theo/status/2030126522577879327
- Why it exists: "T3 Code exists because we were unhappy as a team. We tried every option and wante[d]..." and "I'm so tired of feeling the tools I rely on slowly eroding under me. That's why we open sourced it." https://x.com/theo/status/2044710197114097922 (truncated in snippet)
- Forkability: "The experience you have today will always exist, you can fork if you don't like any directional shifts we make." https://x.com/theo/status/2119761845448015969
- Agreement with a critique of agent UIs: "We built T3 Code specifically because we agree with this analysis" https://x.com/theo/status/2030137750905835561 (the analysis being replied to was not visible - UNVERIFIED).
- Sidebar v2: "The new T3 Code sidebar is available on the latest nightly build. It's a toggle in settings. It's a VERY different workflow. Think of it more like an inbox. When you're done with a thread, click the 'settle' button and it slides to the bottom. This has helped me 'finish' more..." https://x.com/theo/status/2079892861689254129 (snippet).
- "I give it 10 days before everyone starts copying this workflow. Seriously can't believe we've been dealing with single rows of text for over a year." https://x.com/theo/status/2079899200888967188 (snippet). Interpretation: "single rows of text" = the plain one-line-per-thread lists in Claude/Codex/ChatGPT sidebars; T3 uses rich cards.
- Via Simon Doba's blog (quoting Theo, [2ND]): "I've landed 11 PRs in the last 17 hours", "kind of stupid that this simple UX change has improved my productivity so greatly", "never felt so much drive to get PRs landed just so I can get them out of my sidebar." https://simondoba.com/en/blog/queue-that-can-be-empty (author notes he has no before/after throughput data; his thesis: "a list that can be emptied" mattered more than a model upgrade).

### 2.2 Videos (all via third-party summaries [2ND]; verify against video)
- **"T3 Code broke me"** (https://www.youtube.com/watch?v=uLGxb4F3SyI per search result; ~41 min). Summaries: https://finance.biggo.com/podcast/fc37ed5cc8193fef and timestamped notes in https://github.com/eltmon/overdeck/issues/4639
  - "Every time you open a thread, the goal should be to close it."
  - "If the thing is working, get it out of my face." (design goal: spatial awareness; running work should not occupy attention.)
  - Settle "feels much less permanent" than archive; Cmd+Z brings it back [16:09]. Snooze "until tomorrow" / "after stream" [17:09]. A thread with a question "popped back up to the top" with an input indicator [17:09]. Auto-settle on PR merge, per-thread disable [20:11]. Idle auto-settle default 3 days then [24:12]. Shift-click bulk snooze/settle [24:12]. Working section hides running threads; pinning keeps a thread out of it [18:10-19:10].
  - Criticizes ChatGPT's sidebar for not showing what is recent or needs attention; says OpenAI's newer activity sidebar, which he thinks was inspired by T3 Code, "has not succeeded."
  - Orchestration: an MCP lets agents launch/search/message threads in other repos; one review fans out to four sub-agents across models. "This isn't like a prescribed workflow we're giving you."
  - Candid: T3 Code started as "the open-source worse alternative" to the Codex and Claude desktop apps; limits: BYO compute, 3-device cap on T3 Connect, no computer use, token use feels higher because more threads run.
- **"I'm done with terminals"** (https://finance.biggo.com/podcast/1e4bc1739e6c1fa0): tmux with ~30 sessions across two Linux boxes "took more effort than the work itself"; terminal is the "skeuomorphic anchor" of AI development; "the terminal is not the ideal interface for the way that we build today."; credits the Codex desktop app as the tipping point (screenshot paste, clean copy, one-click switching between parallel tasks). Claude Code's best features live in the CLI and its desktop app is "just not very good." Cursor "Glass" has performance issues. Self-reported: from 3-4 PRs/week to up to 20/day. The summary did not mention Conductor.
- **"You're using AI agents wrong"** (https://finance.biggo.com/podcast/3425bc9e507bd8f7): "I start too many threads and I get lost sometimes." Returning to old threads should be rare (only when you need that context). Tokens used "to reduce stress and likelihood that you decide to go do something else." His babysit skill loops on a PR with review bots so he is "not pulled in until it's done." Linux boxes treated as effectively unlimited task capacity. "Safety nets, not guard rails."
- Codex app launch video (Feb 2026) per secondary summaries: values clicking between parallel tasks without losing context; Conductor described as a predecessor to the pattern, Codex first to make it work at scale (https://dev.to/sivarampg/openais-new-codex-mac-app-is-an-agent-command-center-and-its-lighting-up-the-devtool-wars-3aek, https://hotter.myaddr.dev/youtube-summaries/dLhcLqoff6k.html). The dev.to piece is weaker evidence; treat as UNVERIFIED re: Theo's exact words.
- T3 Code README states the team was inspired by the Codex desktop app, Conductor, Claude Desktop and Cursor Glass but none met its bar (reported by https://notes.nicolasdeville.com/ai/t3-code/ and forks; the current upstream README no longer includes that sentence in the part I read).

### 2.3 Other reception / critique
- Digg aggregation: inbox-style flow liked, some call the UI cluttered (https://digg.com/tech/14rflh3u) [2ND].
- Flavio Copes review: treats sidebar as inbox; cautions that remote approval makes it easy to approve without reading, and that a finished response is not a finished task - check diffs/tests before settling. https://flaviocopes.com/t3-code
- Known weakness per Theo himself: too many threads, getting lost.

### 2.4 Items I could not find
- No Theo statement located with the exact phrase "the inbox is the product". The closest are "Think of it more like an inbox" and "goal should be to close it".
- No verified Theo critique of Conductor UX specifically.
- Cursor background agents / GitHub agent HQ: no Theo comparisons found; skipped rather than guessed.

---------------------------------------------------------------------------------------------------

## 3. Design principles for BeagleTerm (distilled)

### 3.1 Task inbox
1. **The inbox must be emptiable.** Every item has a terminal state the user chooses (settle/dismiss), and that act is the reward. Theo's productivity claim rests on this. Do not make the list an ever-growing history. Our `ready` agent sessions should leave the inbox when handled, not on a timer alone.
2. **Settle is not close/kill, and is undoable.** Settle != archive != detach != shutdown. In our model: settle = dismissed from inbox but session/transcript retained (consistent with "ownership is not lifetime"). 5s undo toast + one key.
3. **Strict urgency order using our existing vocabulary.** T3's order maps cleanly: approval/input (`needs-input`) > failed/limited > plan-ready/completed-unseen > working (receded) > waiting/idle. Blocked-on-user outranks busy; failures are dismissed by looking; completion is "unseen" iff completed after last-visited.
4. **Things that are working leave the foreground** ("if it's working, get it out of my face"): a collapsed Working group, auto-returning to the top on finish/fail/needs-input. Sort the live list by "last returned to me", not by creation or chatter, and make that order stable (no reshuffle on every token).
5. **Debounce state flips.** Use a short exit grace (T3: 2s) so a run that ends just before its continuation does not flash "done"; hold attention flips and notifications for background-wake completions (5s). Never hold attention requests.
6. **Server-owned state.** lastVisitedAt, pinned, snoozed, settled belong in the daemon/layout store, same as T3's server-side metadata, so a GUI restart or second client agrees. Matches our tmux-model rule.
7. **Snooze with wake conditions that respect urgency**: wakes early for input/approval/failure. Offer a "snooze until usage limit resets" because we host many agents.
8. **Auto-settle rules, per-item override, never while the agent is waiting on the user or background work.** Merge/close of linked PR is the best signal; idle timeout (T3 default 7d) is the fallback. Make them visible and overridable ("Never").
9. **Triage in place.** Approve/deny and answer a question from the row or a peek, not only after navigating; bulk settle/snooze by shift-select; sweep-drag is nice-to-have. Add keyboard: jump `1-9`, settle, snooze, undo, next-needs-me.
10. **Notifications: only two kinds (needs-you, finished)**, deduped by request id, suppressed when the user is looking, snoozed, or archived, with distinct sounds. We already have `attention.svelte.ts`; align its dedupe rules.

### 3.2 Session view (flat, cross-project)
- A flat card list (project name, age, title, status ring) beats one-line text rows per Theo ("single rows of text for over a year"). Our `StateRing` is the right indicator; add a one-line "what it is waiting on" subtitle for needs-input.
- Rows recede when seen/working; only `needs-input` never recedes.
- Drop-target verbs shown on the dragged card (Pin/Settle/Snooze) are cheap, discoverable UX if drag is added.
- Keep children (subagents, side chats) out of the top-level list; show under the parent or in a side panel to avoid inflating counts.
- Undecided/avoid: T3 beta caveats - flat list in creation order was criticized as cluttered by some; keep a project filter and search.

### 3.3 Project view
- Folder per project with **a closed-folder summary dot using max-urgency** (attention > failed > unread > working > none) and thread count. Empty projects hidden unless pinned/filtered. This is T3's "Boring sidebar" and is opt-in there, meaning Theo's primary design is the flat inbox and project grouping is the secondary lens. Mirror that: inbox first, project view as an alternate grouping of the same rows and same status logic (one `resolveStatus`, two groupings).
- Group the same repo across hosts (T3 `repository` grouping) - for us: local/WSL/SSH checkouts of one repo should fold into one logical project, with host as a badge. Do not branch on transport; ask the config/route (per AGENTS.md).
- Worktree = thread-level property shown as a badge, not a project node. Warn on shared checkout conflicts.
- Pinned projects first; sort by activity (`updated_at`) with manual override.
- Project-less sessions are legitimate; give them a home ("No project") and a promote action.

### 3.4 Avoid
- Archive-style permanence; a status taxonomy per agent type (T3 unified one for all providers; so do we).
- Notifications on every completion while the user is looking at the thread.
- Auto-removing anything that needs the user, or a failed run that was never seen.
- Reordering rows under the cursor on activity ("Thread activity does not change the order").
- Approving blind: Flavio's critique - show command/diff context in the inline approve affordance; do not make one-tap approve the only path.
- Treating a "done" agent message as done work; settle should be a human act (or PR-merge-driven).
- Relying on exact numbers from videos (PRs/day, 3-day default); those are anecdotes or since changed.

### 3.5 Sources index
Repo: https://github.com/pingdotgg/t3code (files listed in 1.). Docs: https://github.com/pingdotgg/t3code/blob/main/docs/user/thread-sidebar.md
X: status ids 2030126522577879327, 2030137750905835561, 2044710197114097922, 2079892861689254129, 2079899200888967188, 2119761845448015969 (snippets only).
Videos via summaries: https://finance.biggo.com/podcast/fc37ed5cc8193fef , .../1e4bc1739e6c1fa0 , .../3425bc9e507bd8f7 ; https://github.com/eltmon/overdeck/issues/4639 ; https://openclawdatabase.com/news/videos/2026-07-27-t3-code-sidebar-v2/ (an AICodeKing video, not Theo).
Blogs: https://simondoba.com/en/blog/queue-that-can-be-empty , https://flaviocopes.com/t3-code , https://notes.nicolasdeville.com/ai/t3-code/
