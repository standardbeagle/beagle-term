# Agent chats: input during a turn, surviving upgrades, and saying where they work

Status: plan, not implemented. It is the synthesis of a five-member council, run on 2026-12-12 against
`origin/main` b8c43236. The members were opus, astra, neon, fable and glm. Implementation starts from
the phased plan in §6.

## 1. Scope and the two pain points

The user's request: "run a council on improving the needed features of /acp /pilot etc, I can't update
in the middle of work and there isn't project/folder/git state etc".

This plan covers every agent chat surface:

| Surface | Path through the code | Agent process |
|---|---|---|
| `/acp <cmd>` | `AcpChat.svelte` → `AcpMessageHandler` (GUI) → `AcpRpcHandler` → `Core/Acp/AcpService.cs` | a plain child `Process` of the daemon (`AcpConnection.cs:103-124`) |
| `/pilot` | `CopilotChat.svelte` → `AiChatMessageHandler` → `CopilotRpcHandler` (Copilot SDK 0.1.32) | the SDK's own CLI child; the daemon has no pid (`CopilotRpcHandler.cs:1196`) |
| `/claude` | `ClaudeChat.svelte` → `process.spawn {usePty:false}` (`claude-pty.ts:35-41`) | a pipes `ManagedProcess` |
| shared shell | `AiChat.svelte` + `AiChatSession` (`stores/ai-chat.svelte.ts`), `agent-chat-lifecycle.ts` | — |

There is no `/copilot` command; "copilot" is only the internal kind (`docs/features/ai-integration.md:24`).
The comparison point is the agent the user mostly runs: `claude` / `agy` as CLIs in a PTY terminal.

### 1.1 "I can't update in the middle of work": the code supports both readings

Every council member reached the same verdict. Both readings are real defects in the code. (b) is the
literal meaning, given the user's standing rule that an upgrade which cuts nothing off is silent. (a) is
the one the user would hit every day. The plan fixes both in phase 1, so the user's answer to decision
D1 changes only the order inside that phase.

**(a) No input while the agent works.**
- `AiChat.svelte:387` returns early from `sendMessage` while `session.isProcessing`.
- The textarea is `disabled` (`:564-566`), and the placeholder reads "Waiting for response..." (`:568-572`).
- The only exception is `CopilotChat.svelte:860,879`, which enables input while Copilot's `ask_user` waits
  for an answer.
- There is no queue, no "send now" and no steer. Changing course means Stop, wait for it, then resend.
- The block is mostly in the GUI. The daemon's position differs by surface:
  - **ACP refuses.** `AcpService.StartTurn` throws "The agent is still answering the previous prompt"
    (`AcpService.cs:454-470`).
  - **Copilot accepts.** `HandleSend` has no busy check and calls `SendAsync`, which queues inside the SDK
    (`CopilotRpcHandler.cs:557-622`).
  - **`/claude` accepts.** `ManagedProcess.WriteTurnStart` is "Never refused" (`ManagedProcess.cs:732`).
    An overlapping start marks the turn count uncertain (`AgentTurnState.cs:118-122`).
- Claude Code, Copilot CLI, Cursor, Zed and Warp all accept a message typed mid-turn (§8).

**(b) An upgrade either asks or cuts the chat off.**
- A live upgrade moves PTY terminals, so it moves claude/agy in a terminal (`docs/design/live-upgrade.md`).
- It never moves an ACP or Copilot chat. They are recorded in the shutdown ledger and recovered from
  transcripts (`SessionServer.LiveUpgrade.cs:516-518`; `live-upgrade.md` §4).
- `/claude` moves only when the PTY host runs it. The host defaults to `IsWindows()`
  (`PtyHost/PtyHostRouting.cs:39-45`), so every WSL/SSH `/claude` is cut and restarts with `--resume`.
- **Any live chat, even an idle one, turns the silent upgrade into a question.** The rule:
  `LiveUpgradePolicy.IsNoImpact(... chats) => ... && chats == 0` (`Core/Utilities/LiveUpgradePolicy.cs:43-44`).
  `AcpRpcHandler.LiveChats` / `CopilotRpcHandler.LiveChats` include idle chats (`AcpRpcHandler.cs:149-167`,
  `CopilotRpcHandler.cs:1297-1310`). This contradicts the user's standing preference whenever a chat is open.
- **What the user gets back afterwards:**
  - A recovered, read-only chat.
  - Automatic resume only for a chat that was working or waiting when the stop was announced
    (`ShutdownLedger.cs:340-369`). An idle chat waits for a Resume click, and after a crash every chat does.
  - The turn in flight and any pending permission request are always lost.
  - An ACP agent without `loadSession` "resumes" into a silent fresh `session/new`
    (`AcpService.cs:319-357`), and a failed Copilot resume falls back to a new session the same way
    (`CopilotRpcHandler.cs:209-231`). The user is not told.

A GUI reload is already fine for all three. Ownership is not lifetime, so the agent keeps running,
reattach replays the transcript, and `*.attached` reports `busy` and the pending permissions.

### 1.2 "There isn't project/folder/git state": confirmed, and worse for `/pilot`

**Terminals.** Since #240/#243, terminals get a daemon-computed place.
- The cwd comes from `ProcessCwd.Resolve`: the OSC 7 report, then the foreground program, then the
  process itself.
- `ProcessRpcHandler.PlaceWireOf` turns it into `TerminalPlace(ProjectKey, Project, Branch, Folder)`.
- `ActivityPublisher` pushes that as `process.activity {project{key,name,branch}, folder}`
  (`ActivityPublisher.cs:270-321`).
- It is shown on the rail row (`NodeRow.svelte:130-140`), the tile header, the dock card and the Inbox.

**Chats get none of that.**
- **Header.** It shows icon, title, model and status (`AiChat.svelte:636-644`). The cwd appears only in
  the Terminal button's tooltip (`:672`).
- **Rail.** `NodeRow` skips agent rows for the place line (`:131`). The frontend guesses an agent's
  project from `agentCwd`/`launchCwd` via `project:identify` (`process-identity.ts:54-56`). A fresh
  `/acp` chat has neither set, so it often has no project at all.
- **`/pilot` has no working directory.** `copilot:create` carries no cwd (`CopilotChat.svelte:252-256`).
  `BuildCreateConfig` sets no `WorkingDirectory` (`CopilotRpcHandler.cs:415-429`), nor does
  `BuildResumeConfig` (`:431-439`), and the client options set only `CliPath` (`:1196`). The cwd reaches
  the model only as the system-prompt text "Current working directory: {cwd}"
  (`AiChatMessageHandler.cs:359-379`). The Copilot CLI child therefore runs, and edits files, wherever
  the daemon runs, and the journal records `cwd: null` (`CopilotRpcHandler.cs:176`).
  - This is a correctness bug, not a display one.
  - It is cheap to fix: SDK 0.1.32 has `SessionConfig.WorkingDirectory`,
    `ResumeSessionConfig.WorkingDirectory` and `CopilotClientOptions.Cwd` (checked in the package's XML
    docs). Several members assumed an SDK upgrade would be needed; it is not.
- **No git status anywhere a place is shown.** Nothing computes dirty or ahead/behind for a place; the
  repo identity is read from files and never runs git (`RepoIdentityResolver.cs`). The numbers already
  exist elsewhere in the daemon: `GitWorktreeOps.Inspect` computes dirty, untracked, unpushed, ahead and
  behind (`Capabilities/GitWorktreeOps.cs:91-117`).
- **No worktree marker.** `isLinkedWorktree` is on `RepoIdentity` but not on the place wire, and a linked
  worktree folds into its main repo's project (`ProcessRpcHandler.Names.cs:189`).
- **No choice of folder or worktree at chat start.** No slash command, `PtyRequestEvent` or
  `beaglectl chat open` carries a cwd (`overlay-manager.svelte.ts:546-570`, `window-command-handlers.ts:448-461`).
- **Worktree-per-task already exists.** The Tasks feature (`stores/tasks.svelte.ts`) runs "a branch
  checked out in its own worktree, so two agents never write into the same files". The daemon decides
  removal safety (`git.worktree.remove` refuses anything unsaved). Its worker is a terminal today.

## 2. Principles the plan holds to

- **The daemon owns every decision.** The queue, its draining, whether an upgrade has impact, a chat's
  place and its git summary are all daemon state, published to every window. The GUI renders it and
  sends intents. Several windows and the phone can hold one chat, and only the daemon sees them all.
- **One shell, one behaviour.** Queueing, place, the upgrade notices and honest-resume labels go into
  `AiChat.svelte` / `AiChatSession` and one daemon shape, never per provider. A provider declares only
  what it can or cannot do.
- **Never claim more than the mechanism proves.**
  - A queued prompt is not "steering".
  - A resume that fell back to a fresh session says so.
  - A turn is sent only after the daemon has seen the previous one end. The GUI's 5 s Stop settle does
    not count.
  - A prompt that may already have reached the agent is never replayed silently.
- **Reuse before building.** Use the place pipeline, `GitWorktreeOps` status, the Tasks worktree flow,
  the pipes handover and the ledger. Most of this plan is wiring.
- **Shared infrastructure first.** The user lives in terminal agents. Wherever an item helps both, such
  as the place git summary, worktree tasks or mobile answering, build it for both.

## 3. Pain point 1: the plan

### 3.1 Mid-turn input: a daemon-owned queue (P0)

**Behaviour, the same in all three chats:**
- **The composer is never disabled.** During a turn the placeholder reads "Queued: sends when the agent
  finishes".
- **What Enter does, in priority order:**
  1. If the agent asked something (Copilot `ask_user`), the text answers it. This is the current
     behaviour, and it never enters the queue.
  2. Otherwise, while a turn runs, Enter **queues**.
  3. When idle, Enter sends as today.
- **Permission dialogs stay separate.** Typed text never answers a permission.
- **The queue UI.** Queued prompts are chips above the composer, each with Edit, Remove and Send now.
  The state ring carries a queued count. Reordering follows in phase 2.
- **Ctrl+Enter / Send now is "Interrupt & send".** It runs the existing Stop for the provider: ACP
  `session/cancel`, Copilot `AbortAsync`, Claude `interrupt`. The prompt goes as the next turn once the
  daemon has seen that turn end.
  - If the agent never confirms, the prompt stays queued and the queue pauses.
  - It is never sent over a turn that may still be running.
- **The queue drains** one prompt each time a turn ends normally.
- **It pauses** on Stop, on an error turn, on a pending permission or question, and while the chat is
  disconnected. "Resume queue" (or the next Enter) restarts it.
- **Delivery uncertain.** A prompt the daemon wrote but never saw accepted, for example when the
  daemon died in between, comes back marked "Delivery uncertain", with Resend and Discard. It is never
  replayed automatically.

**Where it lives: the daemon.**
- There is one queue per chat, held beside the journal entry (`AgentSessionJournal` for ACP and
  Copilot, the `ManagedProcess` for `/claude`). It is persisted as `queue` records in the chat's
  `TranscriptStore` file, so it survives reload, takeover, upgrade and restart.
- **One RPC shape for all three kinds**, `chat.queue {op: add|edit|remove|reorder|sendNow|resume}`,
  addressed by chat id. It is not three families: `/claude` has no RPC handler of its own. Its ordering
  key is the chat's existing conversation chain.
- `acp.attached`, `copilot.attached` and the `/claude` attach carry the queue. Every change is published
  so all windows agree.
- **Per provider:**
  - **ACP.** Drain when `TurnInFlight` clears. The "still answering" throw stays as an internal guard
    that the UI can no longer reach.
  - **Copilot.** Hold the prompt in the daemon and call `SendAsync` one turn at a time, rather than handing
    it to the SDK's internal queue. That queue cannot be edited or listed, and it dies with the process.
  - **`/claude`.** Call `WriteTurnStart` only once the previous turn has ended. That also ends the
    "turn count uncertain" state for chats. The raw "never refused" `process.input` stays for `beaglectl`
    callers.
- **The GUI** removes the `isProcessing` guard and `inputEnabledDuringProcessing`, and renders queue state.

**Steer is not in v1.** True steering, meaning input the agent folds into the running turn, needs the
agent to support it. Zed's docs say steering is "unavailable for external agents" because the client
cannot see their turn boundaries, and all three of our chats are external agents. Copilot CLI 1.0.125
(2026-12-11) accepts mid-turn follow-ups over ACP. Steer comes back as a per-agent capability once an
agent advertises it (P2), never as a relabelled queue.

**Where:** daemon queue and drain, GUI chips. **Effort:** M. **Priority:** P0.

### 3.2 Upgrades: classify chats, defer instead of asking, come back ready (P0)

**A. `LiveUpgradePolicy` stops counting chats and classifies them (daemon, S).**
The daemon assigns each live chat to one of five classes and stamps them on the preview (`cuts`):

| Class | Example | Upgrade |
|---|---|---|
| moves | `/claude` in the PTY host; ACP after §3.2 E | no impact |
| idle-resumable | idle `/pilot` (journaled SDK id); idle `/claude` with a `session_id`; idle ACP whose agent advertised `loadSession` | no impact (needs B) |
| idle-unresumable | idle ACP without `loadSession` | impact: "starts a fresh conversation; transcript kept" |
| working | a turn in flight | defer (C) |
| waiting | a pending permission or question | defer (C) |

The impact rule changes in `LiveUpgradePolicy` only. `ShutdownPlanner.Preview` supplies the classes and
the GUI keeps reading the stamp (`UpgradeImpact.FromPreview`).

**B. An idle chat comes back ready, not read-only (daemon, M).**
Silence is honest only if nothing changes for the user. After a planned upgrade, the new daemon presents
every idle-resumable chat as `ready`. It loads lazily, on the first attach or the first prompt: ACP
`session/load`, Copilot `ResumeSessionAsync`, `/claude` `--resume`. No continuation prompt is sent.
This extends the ledger verdict in `ShutdownLedger.cs:340-369`, which today auto-resumes only working
or waiting chats.

**C. Defer instead of asking (daemon, M).**
- When everything an upgrade would cut is a working or waiting chat, the daemon stages the upgrade and
  runs it at the next moment when none is working or waiting.
- The user sees only the host tag, "Upgrade pending: waiting for 1 chat", with an "Upgrade now" override.
- The impact question returns only for an idle-unresumable chat, for an explicit Upgrade now, and after
  a timeout (proposed 30 min without a quiet moment).
- Impact is re-checked just before the handover, because a turn may have started since.
- This is the daemon's own "Upgrade when safe"; no GUI timer decides when an agent is safe to interrupt.

**D. Honest resume (daemon + GUI, S).**
- Each resume records `contextRestored: true|false`.
- When it fell back to a fresh session (ACP without `loadSession`, or a failed `ResumeSessionAsync`), the
  chat shows a permanent divider: "The agent started a new session here; it does not remember the
  conversation above."
- Today that fallback is silent.

**E. Move what can move (daemon):**
- **`/claude` on every host (M, P1).** The pipes handover already carries the ring, the turn tracking
  and the claude `session_id` (`HandoverManifest.Pipes`). What is missing is the PTY host off Windows.
  Route pipes processes through it on Linux, WSL and SSH, behind `BEAGLE_PTY_HOST` and a soak period,
  before changing the default (D5).
- **ACP (L, P2).** Build the design in `live-upgrade.md` §8:
  - the child rides the host's stdio session;
  - the pending JSON-RPC ids, the agent session id and the capabilities are serialized;
  - pending permissions are re-posted once;
  - the queue goes with it.
- **Copilot: cannot move while it uses the in-process SDK** ("owns its own child", `live-upgrade.md:426`).
  See D4.

**F. Merge the unmerged auto-continue work (daemon + GUI, S).**
Rebase `feat/auto-continue-chats` and `feat/auto-continue-gui` onto C and D. That work covers the user
who presses Upgrade now on a working chat, and a restart. Use the `agents.autoContinue` setting
(`docs/design/web-client/DESIGN.md:161-178`), default on. The continuation prompt is sent only after a
verified load, never after a fresh-session fallback. Crash recovery stays a click, because the ledger
has no record of the chat's state.

**Exit test:** with an idle `/pilot`, an idle `/claude` on WSL and an idle ACP agent that supports
`loadSession`, an upgrade runs with only the host tag. Each chat answers its next prompt with its
context, or shows the divider. An upgrade requested mid-turn waits for the turn, then runs silently.

## 4. Pain point 2: the plan

### 4.1 A chat has a place, on the same wire as a terminal (P0)

**Computed by the daemon, reusing `PlaceOfCwd` / `PlaceWireOf` and their caches (2 s cwd, 60 s project):**

| Surface | Source |
|---|---|
| `/claude` | it is a `ManagedProcess`, so its `process.activity` place already exists; stop skipping it |
| `/acp` | `ProcessCwd.Platform.CwdOf(pid)` of the `AcpConnection` child, falling back to the journaled cwd |
| `/pilot` | the journaled working directory from 4.2. It is static, since there is no pid, and labelled as the configured folder |

- **Delivery.** It travels on `process.activity` under the chat's process id and on `acp.attached` /
  `copilot.attached`. `terminal-places.svelte.ts` becomes the one place map, and the frontend's
  `project:identify` guess for agents is deleted.
- **Wire additions.** `isLinkedWorktree` and `detached`, both already on `RepoIdentity`. The worktree
  stays folded into its main project for grouping, but is badged.
- **Shown in the GUI:**
  - **Chat header.** A place chip, "project · branch", or the folder outside a repo, with a worktree
    badge, a detached marker and the git summary from 4.3. Hover shows the full path and host. Click
    opens a menu: terminal here, git panel, open folder in the viewer.
  - **Rail row, dock card, tile header and Inbox.** The same chip. `NodeRow` stops skipping agent rows
    for the place line; agent rows keep their "who" line.

**Effort:** M. **Priority:** P0.

### 4.2 Fix the `/pilot` working directory (P0, S)

- `copilot:create` carries a cwd resolved exactly as `/acp`'s is: `SessionCwd.ResolveAsync` from the
  owning session's live cwd (`SessionCwd.cs`).
- The daemon sets it on `SessionConfig.WorkingDirectory` and `ResumeSessionConfig.WorkingDirectory`
  (both exist in SDK 0.1.32) and journals it in place of `null`.
- The system-prompt line is derived from the same value.
- A test proves that a tool call's cwd is the chosen folder. Until that test passes, the chip says
  "folder unverified".

### 4.3 Git summary on every place: dirty, ahead, behind (P1, M)

- A per-root summary `{dirty, untracked, ahead, behind}` is computed by the daemon with the same parse
  `GitWorktreeOps` already uses (`GitWorktreeOps.cs:91-117`).
- It is cached by **worktree root**, not by place, so terminals and chats in one checkout share it.
- It is computed only for roots with a visible place, and never on the 1 s activity tick.
- **Refresh triggers:**
  - a chat turn's end;
  - `sm.complete` for a terminal;
  - an ACP `fs/write_text_file`;
  - an attach;
  - a slow timer (about 30 s) for visible roots.
- Each run has a time budget, so a huge repo or a slow SSH host shows "–" rather than stalling, and
  unknown is never shown as clean. There is no automatic fetch: ahead/behind is against the local
  upstream ref. Off-switch: a per-host setting (D6).
- **Display:** `●3 ↑2 ↓1` on the chip, the rail row and the dock card, for terminals and chats alike.

### 4.4 Choose the folder or a worktree when a chat starts (P1, M)

- Add `--cwd <path>` to `/acp`, `/pilot` and `/claude`, a `cwd` on `PtyRequestEvent` and the chat-open
  intent, and `beaglectl chat open --cwd`.
- With no `--cwd`, the default stays the owning session's live cwd, so nothing changes for a user who
  ignores the option.
- On a fresh chat the place chip is editable until the first prompt. It offers the terminal's folder,
  recent projects from the Projects store, "Choose folder…", and "New worktree task…".
- **"New worktree task" reuses Tasks** rather than adding a second worktree system:
  - it creates the task's worktree and branch through `git.worktree.add`;
  - the chat becomes the task's worker, so the task's `workerKey` takes a chat kind beside `pty:`;
  - finishing the task goes through the daemon's existing loss-aware removal.
- A chat never removes a worktree when it closes.
- Moving a live chat to another folder is not offered. ACP has no such method, and `/claude` keeps its
  cwd for `--resume`; Claude's own `/cd` covers that case, and the place then follows the process.

## 5. Other improvements

| # | Problem (code) | Behaviour | Where | Effort | Pri |
|---|---|---|---|---|---|
| 5.1 | `/pilot` model select applies only at create/restart; there is no set-model RPC, so a change on a live chat does nothing (`CopilotChat.svelte:160-164`) | Wire `CopilotSession.SetModelAsync` (present in SDK 0.1.32) behind a `copilot.setModel` | daemon | S | P0 |
| 5.2 | ACP `diff` content shows only the path; `oldText`/`newText` are never rendered (`AcpActivity.svelte:76-80`); `fs/write_text_file` writes with no review (`AcpService.cs:842-852`) | Render inline diffs with "open in editor"; a per-chat "Review writes" option (default off) makes the daemon hold each write as an accept/reject card | daemon holds, GUI renders | M | P1 |
| 5.3 | Copilot and Claude show one transient "active tool" line; ACP has rich rows (`AcpActivity.svelte`) | The daemon normalizes Claude stream-json `tool_use`/`tool_result` and Copilot tool events into the `AcpActivity` row model; one component for all three | daemon map, GUI | M | P1 |
| 5.4 | No allow-always for Copilot (fixed Allow / Deny / "Deny and stop") or Claude (`PermissionDialog` Approve / Deny); `permissionMode:'approveAll'` is never passed (`OverlayStack.svelte:759-777`) | "Allow for this chat" per tool, remembered by the daemon and journaled; one shared permission card for all three | daemon decides, GUI card | M | P1 |
| 5.5 | Mobile `/m/` cannot open a chat; its consent cards cover terminal access only | Read-only chat transcript, then answering chat permissions and `ask_user` with the existing WebAuthn consent flow — the multiplexer-plus-chat edge herdr and Rex lack | daemon replay + web | M | P1 |
| 5.6 | No transcript search; the UI holds only 1,000 messages (`ai-chat.svelte.ts:248`) | Ctrl+F in a chat, searched by the daemon over the persisted transcript (archive included) and scrolled to | daemon search, GUI | S–M | P1 |
| 5.7 | No session list; `acp:list` is used only for restore | A "Chats" list per host: live, detached and recovered chats with place, state and last activity; Attach, Resume or Start new. Copilot's own `ListSessionsAsync(filter: cwd/branch)` can feed history | daemon list, GUI | M | P1 |
| 5.8 | No export or whole-transcript copy | "Export as Markdown" from the transcript file | daemon | S | P2 |
| 5.9 | ACP does not parse `modes` from `session/new` and does not implement `session/set_mode` / `set_model`; only `set_config_option` (`AcpService.cs:381,566`) | Parse `modes`, implement both, and show them in the existing generic pickers when the agent has no config option for them | daemon + GUI | S | P2 |
| 5.10 | The composer is text only; every ACP prompt is `[{type:"text"}]` (`AcpService.cs:481-485`) | `@` file picker scoped to the chat's host and cwd, sent as path text for every provider first; images and structured resources only where the provider takes them (Copilot `MessageOptions.Attachments` exists in SDK 0.1.32; ACP per `promptCapabilities`) | GUI picker, daemon builds | M | P2 |
| 5.11 | Edit & resend is absent | Edit a queued prompt (free with 3.1); "Edit and resend" on the last prompt after Stop or an error | GUI | S | P2 |
| 5.12 | ACP advertises only `fs`, no `terminal/*` (`AcpService.cs:307-311`) | Implement `terminal/*` by spawning a visible `ManagedProcess` tile beside the chat, so an agent's commands get a place, attention and upgrade survival | daemon | M | P2 |
| 5.13 | Copilot has no in-chat slash commands | Only if the transport offers a list (see D4); otherwise skip | daemon | S | P2 |
| 5.14 | Terminal claude/agy get no structured view of what they changed | They get the place chip and git summary from 4.1/4.3 for free; a "changed files" card fed by the existing lifecycle hooks at turn end | daemon | M | P1 |

### 5.15 What not to build

- **Our own checkpoints, rewind or code restore.** The CLIs own conversation state and ship `/rewind`
  themselves (Claude Code; Copilot CLI 1.0.122). A second system that disagrees with the agent's is
  worse than none; Cursor's forum-reported restore bugs show the cost. A council proposal for
  git-shadow-tree checkpoints was rejected by every other member.
- **Fork.** The same reasoning; it is rare and agent-owned.
- **A fake steer.** A relabelled queue would be a lie.
- **A permission classifier of our own** ("auto mode"). That is the agent's trust decision.
- **Silent upgrade for a working chat with auto-continue.** One proposal suggested it. The turn in
  flight and the pending permission are lost, so it does cut something off. Defer instead (3.2 C).
- **Leaving `/pilot`'s queue in the SDK.** It is opaque, cannot be edited, and is lost on upgrade.
- **Automatic worktrees per chat.** They are opt-in only, through Tasks.
- **Re-implementing CLI-native features in `/claude`** (`/diff` panel, `/usage`, `/cd`). A user who wants
  them runs claude in a terminal, which already survives everything.
- **A mobile chat composer** before mobile can answer prompts (5.5).

### 5.16 Chats versus terminal agents

Yes, invest in chats, but narrowly. The aim is that a chat can be trusted: it is never cut off, always
shows where it works, and always accepts input. That is phases 1 and 2. Beyond that, prefer work that
also serves the terminal agents the user lives in: the git summary on places, worktree tasks with a
chat or terminal worker, mobile answering, and changed files. Chats should do what a terminal cannot,
which is structured review, prompts answered from anywhere and one state model across hosts. They
should not race the CLIs on features those ship every month.

## 6. Phased plan

**Phase 1 (P0): stop blocking the user.**
- Items:
  - 3.1 queue v1: daemon queue, Enter queues, chips, Interrupt & send, pause rules, persisted.
  - 3.2 A, B, C, D: classify, ready-on-return, defer, honest resume.
  - 3.2 F: merge auto-continue.
  - 4.1 chat place on the wire, header chip and rail.
  - 4.2 the `/pilot` cwd fix.
  - 5.1 the Copilot live model switch.
- Exit criteria:
  - A prompt typed mid-turn in each of the three chats runs after the turn and survives a GUI reload
    and an upgrade, with an E2E spec per surface.
  - With idle chats of all three kinds open, an upgrade shows only the host tag.
  - An upgrade requested mid-turn runs by itself after the turn.
  - Every chat shows project · branch within 2 s of opening, from the daemon wire.
  - A `/pilot` started from `~/repo` runs its tools in `~/repo`.

**Phase 2 (P0/P1): chats know where they are and keep their turn.**
- Items:
  - 4.3 git summary for terminals and chats.
  - 4.4 `--cwd`, the start chip and worktree tasks with a chat worker.
  - 3.2 E: `/claude` through the PTY host on Linux, WSL and SSH, behind the switch, then by default.
  - Queue reordering.
  - 5.14 terminal-agent changed files.
- Exit criteria:
  - `●/↑/↓` shows on every place.
  - A chat can be started in a new worktree task and finished without losing unsaved work.
  - A `/claude` on WSL keeps a turn in flight across an upgrade.

**Phase 3 (P1): review and reach.**
- Items: 5.2 diffs and write review; 5.3 one tool timeline; 5.4 allow for this chat; 5.5 mobile
  read-only, then answering; 5.6 search; 5.7 Chats list; the D4 spike.
- Exit criteria:
  - An ACP edit can be reviewed before it lands.
  - A chat permission can be answered from the phone.
  - A chat can be found by searching a transcript older than 1,000 messages.

**Phase 4 (P2): depth.**
- Items: 3.2 E ACP live move; 5.8 export; 5.9 ACP modes; 5.10 `@` and images; 5.11 edit/resend;
  5.12 ACP `terminal/*`; 5.13; per-agent steer.
- Exit criterion: an ACP turn with a pending permission survives an upgrade, and the permission card
  reappears answerable.

## 7. Decisions for the user

Each decision has a recommendation; the plan assumes the recommended option until the user answers.

| # | Decision | Options (recommended first) |
|---|---|---|
| D1 | Which "update" did you mean? | Both, with upgrades first in phase 1 · only upgrades · only mid-turn input |
| D2 | What Enter does while the agent works | Queue, with Ctrl+Enter for Interrupt & send (Claude Code, Cursor, Zed) · interrupt and send (Warp's default) · steer where supported (Copilot CLI) |
| D3 | Upgrades while chats are open | Idle resumable: silent, back ready. Working: wait for the turn, with a 30-minute timeout. Unresumable: ask · always ask while any chat exists (today) · silent always, even when context is lost |
| D4 | `/pilot`'s transport | Fix the cwd and model on the SDK now, and spike Copilot CLI over ACP in phase 3 (it gains the queue, the move and review) · stay on the SDK for good · drop `/pilot` in favour of `/acp copilot` |
| D5 | The PTY host off Windows | Pipes processes (`/claude`) through it after a soak, then by default · the whole host by default · keep it Windows-only and accept a cut remote `/claude` |
| D6 | May the daemon run git for dirty/ahead/behind on places? | Yes, for visible roots only, with a time budget and a per-host off switch · dirty count only · no |

D4 risk: the Copilot CLI over ACP may not report what the SDK does (premium requests, quota,
`ask_user`), so the spike's exit is parity on those. D5 risk: a PTY-host defect on Linux would take
`/claude` chats with it, so keep `BEAGLE_PTY_HOST=off` as the escape hatch.

## 8. Competitors as they ship today (dated sources)

| Feature | Claude Code | Copilot CLI | Cursor | Zed agent panel | Warp | herdr | Rex |
|---|---|---|---|---|---|---|---|
| Queue mid-turn | Y | Y | Y | Y (default) | Y | n/a | n/a |
| Send now / steer | partial | Y (Enter steers, Ctrl+Q queues) | Y (Ctrl+Enter) | Send Now; Steer for Zed's own agent only | Y (interrupt default) | n/a | n/a |
| Rewind / checkpoints | Y | Y | partial (restore bugs) | N | — | n/a | n/a |
| Branch / dirty in UI | partial | partial (PR + checks in footer) | partial | partial | — | N | N |
| Worktree per chat | Y | Y | Y | Y | — | N | — |
| Session list / resume | Y | Y | Y | partial | — | partial | partial |
| Survives restart / upgrade | Y | Y | — | — | queue lost | layout only | reported |
| `@` mentions / images | Y / — | Y / Y | — | Y / Y | — | n/a | n/a |
| Diff review | Y | Y | — | Y (per hunk) | — | N | N |
| Model switch mid-session | Y | Y | — | Y | — | n/a | n/a |
| Transcript search / export | Y / partial | Y / Y | Y / — | N / Y | — | N | — |
| Mobile / remote | Y | partial | Y (web, iOS) | N | — | SSH | Y (iOS) |

Y = confirmed, partial = partial or unverified detail, N = not found, — = no evidence either way,
n/a = not an agent chat (herdr and Rex host agents rather than run them).

Sources:
- **Claude Code.** code.claude.com: interactive-mode "queue messages", checkpointing, what's-new weekly
  digests, desktop changelog (read 2026-12-12). Desktop 1.6889.0 on 2026-05-08 stopped dropping queued
  messages. Worktrees, `worktree.baseRef` (2026-05), `/fork` (2026-07), `/diff` (2026-09), auto mode
  default (2026-08-14), mobile push (2026-04), transcript search (2026-03).
- **GitHub Copilot CLI.** github/copilot-cli `changelog.md`, versions 1.0.115–1.0.125:
  - 1.0.120 (2026-12-03): Enter steers, Ctrl+Q queues.
  - 1.0.122 (2026-12-07): `/rewind`.
  - 1.0.123 (2026-12-08): PR and checks in the footer.
  - 1.0.124 (2026-12-09): images.
  - 1.0.125 (2026-12-11): ACP clients can send follow-ups mid-turn; `sessions list --json`.
- **Cursor.** cursor.com/docs/agent/overview (queue, Cmd/Ctrl+Enter sends now); 3.2 changelog
  2026-04-24 (worktrees, `/multitask`); checkpoints docs and forum restore-bug threads.
- **Zed.** zed.dev/docs/ai/agent-panel (read 2026-12-12): queued by default; edit, remove and Send Now;
  Steer "unavailable for external agents"; per-thread worktrees; Review Changes.
- **Warp.** docs.warp.dev prompt-queueing (read 2026-12-12): Queue, Send now, and interrupt-and-send as
  the default; the queue is lost on restart. Changelog 2026-08-27: per-category cost.
- **herdr.** github.com/herdrdev/herdr. Thoughtworks Radar, Assess, 2026-11-04.
- **Rex (Superlogical).** GA 2026-12-03, per secondary sources (ai-tldr.dev, kunalganglani.com
  2026-12-04). Sessions are reported to survive server updates.

## 9. How the council ran, and what was resolved

1. **Fact pack.** It was built from the code, with file references for every claim, and given to all
   five members.
2. **Proposals.** Each member proposed independently.
3. **Cross-critique.** Each member scored the other four on accuracy (×2), pain fit (×2), architecture
   fit (×1.5), effort versus impact (×1.5), completeness and originality.
4. **Synthesis.** A synthesis followed, checked against the code once more.

Weighted medians: fable 8.9, opus 8.2, astra 7.9, neon 7.4, glm 6.5.

**Consensus (all five)**
- Both readings of "update" are real.
- One daemon-owned queue, with Enter to queue and an explicit Interrupt & send.
- No fake steer.
- Chats get a daemon place, and the `/pilot` cwd is a bug.
- No checkpoints or rewind of our own.

**Disagreements, and how they were resolved**
- **Should idle chats allow a silent upgrade?**
  - Astra said no: a restart of an idle provider can fail to restore it. The other four said yes.
  - Resolved: yes, but only for chats whose resume is supported (3.2 A). They come back ready (3.2 B),
    and any fallback is labelled (3.2 D). The cost of astra's concern is a visible divider, not a
    silent loss. This remains user decision D3.
- **What happens to a working chat at upgrade?**
  - Glm proposed a silent upgrade with auto-continue. Four members rejected it: the turn in flight and
    the pending permission are lost.
  - Adopted: fable's and neon's defer-until-idle, with astra's re-check before the handover.
- **Copilot's queue.**
  - Glm proposed leaving it in the SDK. Rejected: it cannot be edited, is lost on upgrade, and gives one
    provider its own behaviour.
- **Copilot's future.**
  - Fable and glm proposed moving `/pilot` to the Copilot CLI over ACP. Astra proposed a separately
    hosted SDK owner.
  - Resolved: spike ACP in phase 3 (D4). The separately hosted SDK was dropped as speculative.
- **The PTY-host default.**
  - Neon would flip it in phase 1. Resolved: phase 2, behind a soak (D5).

**Corrections from re-reading the code after the council**
- Several members planned an SDK upgrade, or an "unverified" state, for the `/pilot` cwd, and treated
  the Copilot live model switch as impossible. SDK 0.1.32 already has `SessionConfig.WorkingDirectory`,
  `ResumeSessionConfig.WorkingDirectory`, `CopilotClientOptions.Cwd`, `CopilotSession.SetModelAsync`,
  `MessageOptions.Attachments` and `ListSessionsAsync(SessionListFilter{Cwd, GitRoot, Branch})`. So 4.2
  and 5.1 are small and ship in phase 1.
- Members proposed a new worktree flow. Tasks (`stores/tasks.svelte.ts`) and `GitWorktreeOps` already
  provide worktree creation, loss-aware removal and dirty/ahead/behind, so 4.3 and 4.4 reuse them.

**Cut as unsupported by the code**
- Git-shadow-tree checkpoints.
- Built-in cross-provider `/cd` and `/diff` commands.
- "Rewind to here" via the CLI's fork.
- Live-cwd tracking for Copilot: there is no pid.
- Ahead/behind "from `git.status`": the numbers come from `GitWorktreeOps`.
