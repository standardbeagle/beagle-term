---
paths:
  - "src/BeagleTerm.Core/Acp/**"
  - "src/BeagleTerm/Acp/**"
  - "src/BeagleTerm.Core/Review/**"
  - "src/BeagleTerm.SessionServer/Acp*.cs"
  - "src/BeagleTerm.SessionServer/Agent*Journal*.cs"
  - "src/BeagleTerm.SessionServer/Ai*.cs"
  - "src/BeagleTerm.SessionServer/LegacyCopilotTranscripts.cs"
  - "src/BeagleTerm/App/Handlers/Acp*.cs"
  - "src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte"
  - "src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte"
  - "src/BeagleTerm.Frontend/src/lib/components/Acp*.svelte"
---

# Agent chats

Migrated and server-owned today: PTY sessions, agent chats (`AcpRpcHandler` for `/acp`;
`/claude` rides `process.spawn` on a pipe, not `AiRpcHandler` — see below),
desktop layout (`Services/Layout/LayoutService.cs` + `App/Handlers/LayoutHandler.cs`), execution
history (`SmRpcHandler.sm.getHistory`).

**Ownership is not lifetime.** A client disconnect must RELEASE a session, never close it.
`AgentSessionJournal` holds that split for the journaled agent surfaces (`/acp`, and the unused
`ai.*`): `CleanupClient` detaches,
notifications buffer into a byte-capped ring while nobody is attached, and `*.list` / `*.attach`
/ `*.detach` bring a session back with its transcript replayed. Only sessions whose agent has
**exited** age out of the live journal, and aging out keeps the transcript: the entry becomes the
`recovered` one a restart would read back (`AgentSessionJournal.PruneExited`); a
detached-but-running one is never swept. Each surface used to keep a
`sessionId → clientId` map whose removal doubled as "close the agent", so a reload killed a
running agent while the PTY sessions beside it survived by design.

Survival is server-wide; **restore covers both agent chats** — `/acp` (journaled) and `/claude`
(pipes). The GUI records the desktop linkage when a chat binds (`kind: 'acp'` / `'claude'`), owned
by the chat slot's own `ownerProcessId` — never resolved from the session manager, which matched an
unconnected tile and attributed the chat to the wrong pane. On desktop restore it verifies each
surface against what actually owns it: ACP against its journal (`acp:list`/`acp:attach` — one
list/verify/queue pass per kind, `queueKindRestores`), then reattach with the transcript replayed behind a synthesized `*.created`
carrying the attach's correlationId (order is load bearing: the frontend binds on created and
drops events for unknown sessions). `/claude` has no journal — it rides a **pipes** process — so
it is verified against `sm:list-processes` and reattached with `process:attach`, whose replay for
a pipe is the ring itself: a pipes `ManagedProcess` has no screen, its ring is a retained
transcript (session-scale budget, delivery advances a watermark instead of consuming), and every
attach replays it from the top (its newest page, when the panel asks for pages: `transcripts`) — the wire client is the GUI backend's bridge, a multiplexer whose
identity survives a page reload, so "same client" can never mean "same reader"; only a fresh,
empty panel sends `process:attach` for a pipe, which is what makes the replay safe. A chat whose
recorded owner is no longer on the desktop — `LayoutService.RemoveProcess` keeps attachment rows —
is adopted by the desktop's foreground process instead of dropped, and a PTY tile queues its own
recorded chats once its session is up. A desktop left with no process able to connect — none at
all, or only an inert legacy PTY tile — cannot verify them, so its recorded chats are reported to
interruptions rather than dropped; no recorded agent is silently skipped. `ai.*` has no
production caller so nothing restores it, and nothing calls `*.detach` — a client disconnect is
what detaches.

**A `kind: 'copilot'` record is a legacy transcript, never a session.** BeagleTerm used to run
GitHub Copilot through the Copilot SDK (`/pilot`); that surface is gone — the Copilot CLI is an
ACP agent now (`/acp copilot`) — but desktops still hold its attachment rows and hosts still hold
its `copilot` transcripts. Restore does not list or attach them: it asks `copilot:transcript`
(daemon `copilot.transcript {sessionId}`, `LegacyCopilotTranscripts`, read-only) per record. Found,
the chat reopens READ-ONLY over the transcript with a standing notice and **Start an ACP chat**,
which opens a new `/acp copilot` chat beside it under the same owner; not found, the record goes
to `interruptions` (`daemon-restarted`), never silently dropped. Closing it forgets the layout row
only — the transcript stays on disk, like every transcript. Shutdown counts it as stopped without
an RPC (nothing runs). Old `copilot` resume records are ignored and no new ones are written.

**`/acp <agent>` names the agent; the daemon knows the flags.** `AcpAgentRegistry` (`BeagleTerm.Core/Acp`)
is the one table: `copilot` → `copilot --acp --stdio` (GitHub Copilot CLI), `agy` → `agy acp`
(Antigravity), `opencode` → `opencode acp` (bare `/acp`, and `BEAGLE_ACP_COMMAND` overrides that
default), `codex` → `codex-acp` (the official adapter, no args), `cursor` → `agent acp` (Cursor
CLI). Any other command line launches verbatim (`/acp my-agent --serve`); an explicit argument list
is never appended to. Gemini CLI is end-of-life (Antigravity replaced it):
`gemini` and `goose` stay as silent legacy mappings, never offered. A built-in agent missing from the
host fails `acp.create` with how to install it and sign in, on the existing `acp:error` path. There is
no `/pilot`, `/copilot` or per-agent shortcut, and the one-shot `/summarize` `/explain` `/fix`
`/translate` `/rewrite` `/extract` went with the Copilot SDK they ran on.

**An `/acp` chat's permission level is the daemon's, and Allow all is the user's.** Ask / Accept edits / Allow all
(`AcpPermissionPolicy`, `AcpPermissionAuthority`) are applied by the daemon answering `session/request_permission`
with the agent's allow-ONCE option, each journaled as `acp.permissionAutoApproved` — never by launching the agent with
its own skip flag, which would send no requests and leave no record. A typed flag (`AcpAgentDefinition.AllowAllFlags`)
is taken off the launch line and becomes the level. No level ever selects an agent's own
bypass mode (it would stop asking), and only a window may put an agent in one (`acp.setConfigOption`). A mode's NAME does not
say whether the agent asks in it: `agent` asks in Cursor and Copilot and not in Codex, so such a mode is listed per agent
(`AcpAgentDefinition.ModesThatDoNotAsk`). opencode asks only by its rules, which `OpencodeRules` adds at the launch under keys that
come last, repeating the user's own after them, so that no deny is loosened. Only a window sets Allow all; a chat that `chat open` opened
without the user's Allow says `openedByCaller` and never starts there, whether the level was asked for, typed in
`agent`, remembered or the default. A resume continues at the conversation's own recorded level and never raises it.

**No level answers a question or a plan.** They are held with the permissions but not in `PendingRequests`, and carry their own
reply (`AcpAsk`: `elicitation/create`, `cursor/ask_question`, `cursor/create_plan`); one that comes as `session/request_permission` is
told by `AcpPermissionPolicy.IsDecision`. Cursor takes an ERROR to `cursor/create_plan` for consent: what cannot be shown, Stop and close
answer `cancelled`, never an error.

**"BeagleTerm reviews" is a filter on requests, never a sandbox, and it only ever says allow or ask.**
`BeagleTerm.Core/Review/ActionReviewer` is free of ACP types (`AcpReviewAdapter` is the one place that knows them), so
`/claude` and the phone can use it. Its rules, and the reasons they must hold: an allow list everywhere — a program,
option, variable or request field it does not know is a question; the COMMAND is the only evidence — a title, a
description or an agent's own review mark (agy's `autoReview`) is never read, so nothing an agent or a web page writes
can move a verdict towards allow; a POSIX line is read by the bash parser AND a strict scanner, and a disagreement is a
question; paths are walked through links the way the kernel does. A project command (`npm test`) is allowed only while
the files that DEFINE what it runs match the last commit. `fs/*` calls BeagleTerm itself serves are reviewed too,
because no request announces them. Accept edits uses the same paths: it answers only for ordinary files of the project,
because an agent in its own accept-edits mode asks about exactly the others. agy does not (it changes CI files and creates a
`.bashrc` unasked), so Accept edits keeps it in its Default mode, where it asks, and BeagleTerm's answer does the whole job
(`AcpAgentDefinition.OwnAcceptEditsGoesTooFar`; a new agent like it sets that flag, never a second list of files). A standing answer is made from the request the daemon holds, covers exactly it, and
only the desktop window may add or remove one. Every way round a rule gets a row in `ActionReviewerTests` and the list
in `docs/features/acp-review.md` is checked against the code.

**`ai.*` has no production caller.** `AiSessionManager` / `AiRpcHandler` drive an agent over
plain stdio pipes, and nothing in the app uses them: `/acp` goes through `AcpRpcHandler`, and
`/claude` needs a terminal so it goes through `process.spawn` (`ClaudeChat.svelte` speaks
`process:spawned`, never `ai:*`). The surface is kept and tested; just don't read it as
documentation of how Claude works here.

**The agent chats are one shell, so the state lives in the shell.** `/acp` and `/claude` are two
protocols behind `AiChat.svelte` (as is the read-only legacy Copilot transcript), which owns the ring
and the attention escalation for all of them. The shared `AiChatSession` carries what the states are made of —
`isConnected`, `isProcessing`, `pendingInputRequest`, and `lastActivityAt` (advanced by
`updateStatus`, which every provider already calls on output). A provider declares only what the
session cannot express: ACP passes `needsInput` for its permission prompt. Adding another agent
gets the indicators for free; putting this in a provider instead is how the three (then `/pilot`
too) drifted apart the first time.
