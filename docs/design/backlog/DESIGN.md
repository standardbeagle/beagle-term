# Backlog: queued agent sessions that start as capacity frees

Status: phase 1 implemented (this PR). Phase 2 (source adapters, worktrack first) is specified here, not built.
Date: 2026-12-08.

## 1. What it is

A **backlog item** is a new agent session that has not started yet: a prompt that, once admitted,
starts a fresh `claude` or `agy` terminal in a project on a host. Items wait in a per-host queue, grouped
by project. When the host has room, the session server starts the next one. **Pause** stops new starts,
globally or for one project. Agents that are already running are never touched.

Where things live follows the tmux model and "core owns decisions":

- **The session server owns it.** Each host's daemon owns the backlog of the work it will run
  (`SessionServer/Backlog/`). It holds the queue in its own database, decides the order, admits items,
  starts the terminals and follows them to their end. The queue survives a GUI restart, a reload, a VPN
  drop, a daemon restart and an upgrade.
- **Clients pass facts.** The window, `beaglectl backlog …` and the MCP `backlog_*` tools send a project
  reference, a prompt, an agent name and a priority. They draw what the daemon answers. No client
  computes an order, a cwd, an argv or a "why is it waiting".
- **The fleet is a provider, not the core.** Room on the machine is answered through a generic capacity
  seam (§4). The fleet code registers itself there, so core never names the fleet. With no provider,
  the core's running cap is the only gate.

## 2. The model

| Field | Meaning |
|---|---|
| `id` | `bl_` + 10 hex digits. |
| `project`, `projectName` | The daemon's project key (`origin:…`, `repo:…`, `folder:…`; `ProjectRegistry`) and its display name. A client may name the project by key, by name, or by a path inside one of its checkouts. The daemon resolves it. An ambiguous name is refused with the candidates. |
| host | Implicit: the daemon the item was added to. That host's backlog starts it on that host. Remote `/commands` use remote resources, so a WSL project's item runs in WSL. |
| `agent` | `claude` or `agy`. Started interactive with the prompt as its first turn (`BacklogAgents.Argv`): `claude "<prompt>"`, and `agy -i "<prompt>"` (`--prompt-interactive`; agy's `-p` is non-interactive print mode). |
| `prompt`, `title` | At most 16,000 characters. The title (at most 120) defaults to the prompt's first line, cut to 60. |
| `cwd` | Optional absolute folder. Null means the project's most recently active checkout on this host, read at start time (`ProjectRegistry.RootOf`). Either way this is the item's **checkout**; §5.1 decides whether it runs there or in a worktree of it. |
| `priority` | `urgent`, `high`, `normal` or `low`. |
| `rank` | The user's order within a priority band (§3). |
| `estimate` | Optional `{cores, memMb}`. The core never reads it; a capacity provider may. |
| `desktop` | Optional desktop reference. The started terminal is placed there (`desktop.placeRequested`). |
| `source` | `{kind, ref, url}`: `window`, `beaglectl`, `mcp`, `client`, or an adapter's kind (§8). |
| `state` | `queued` → `starting` → `running` → `finished`, or `failed`. |
| `reason` | Why the last start failed, or how a run ended (`interrupted: …`). |
| `processId`, `attempts`, timestamps, `exitCode` | What the item became and when. |
| `ranIn`, `worktree` | Where its terminal ran, and the worktree `{path, branch, state}` it was given when another item held its checkout (§5.1). `state` is `active`, `removed` or `kept: …`. |

`waitingFor` / `waitingText` and `activity` are **derived on every read**, never stored, so every client
says the same thing:

- `waitingFor` is one of `paused`, `project-paused`, `retry-later`, `behind` (another item is next),
  `running-cap`, `capacity` or `no-session`.
- `activity` is the running terminal's state in the shared vocabulary: `working`, `needs-input` or
  `ready`.

**Persistence.** `backlog.db` (SQLite, WAL) sits beside `desktops.db` and `projects.db` in the daemon's
data directory, and is loaded whole at start (`BacklogStore`).

- Each item is one JSON column. A later field is an additive change that needs no migration, and an
  older build ignores what it does not know.
- `user_version` moves only for a change an older build must not read. A database newer than the
  build is left on disk untouched, and the backlog runs in memory for that daemon's life.
- The pause switches live in the same database, so a pause survives a restart.
- A test daemon keeps its `backlog.db` in its private temp root.

**Bounds.**

- At most 1,000 queued items per host.
- At most 200 ended items (`finished` / `failed`). Past that the oldest ended item goes, and its removal
  is logged.
- Nothing queued is ever dropped by age.

## 3. Ordering and fairness

The rule is decided in one place, `BacklogOrder.Next`, a pure function.

1. **Eligible** items are queued, not paused (globally or by project), and not held back after a failed
   start (`notBefore`).
2. **Within a project**: priority first (urgent > high > normal > low), then rank (the user's drag
   order), then age.
3. **Across projects**: take each project's head. The highest priority wins. Among heads of equal
   priority, the project that started something least recently goes first, so projects take turns.
   Fifty items in one project cannot starve one item in another. Ties then go to age.

Reordering puts an item just above another (`beforeId`) and takes that item's priority, so a drag lands
exactly where it was dropped. It can also send an item to the top or the bottom of its project. Ranks
are halved into the gap and re-spaced when the gap runs out.

Not in phase 1 (open decision 6): a per-project running cap and weighted shares.

## 4. Admission: the loop and the capacity seam

`BacklogService` runs a tick every 5 seconds, and at once on any change: an add, a resume, a reorder, a
retry, or an item's terminal exiting. Ticks never overlap.

1. **Reconcile.** A `running` item whose terminal is gone is `finished`. If it ran under an earlier
   daemon, it is finished with reason `interrupted` after a 30-second adoption grace, because a live
   upgrade hands terminals over and keeps their ids. It is never re-run on its own, since it may have
   done half its work.
2. **Running cap.** While fewer than `MaxRunning` items are `starting` or `running`, the loop considers
   the next item. `BEAGLE_BACKLOG_MAX_RUNNING` sets the cap; the default is 2 (open decision 2).
3. **Capacity.** Ask the provider about that item: `IBacklogCapacity.Check(item)` returns `free`, `full`
   (with a sentence) or `unknown`. `full` stops the tick, and the head waits with `waitingFor: capacity`.
4. **Book, then start.** Book the room with `AcquireAsync` (bounded to 2 minutes), mark the item
   `starting`, and start the terminal (§5). The booking is bound to the new terminal, or released if
   the start fails.
5. Repeat until something blocks. One start runs at a time.

The seam, in `Backlog/BacklogCapacity.cs`:

```csharp
interface IBacklogCapacity {
    string Name { get; }
    BacklogRoom Check(BacklogItem item);                                 // cheap, every tick
    Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct); // book before start
}
interface IBacklogGrant { void Bind(string processId); void Release(string why); }
```

The core owns the mechanism: the loop, the order, the pause, the cap, re-queueing and the reasons. The
provider owns the resource decision, as in the plugin design's spawn admission hook
(`docs/design/plugin-architecture.md` §4.4).

**The fleet provider** is `Fleet/FleetBacklogCapacity.cs`. It registers on the seam from the fleet
wiring.

- Room means a free slot in this host's tman `agents` queue with **nobody already waiting**, so a
  backlog item never jumps ahead of an agent terminal the user started.
- On a tman that budgets the queue by cores and memory instead of slots, room means the item's
  `estimate` fits what the queue has free.
- No tman, or a machine that has not been polled yet, answers `unknown`, and the running cap decides.
- A start books the agent slot exactly as a user-started agent terminal does
  (`FleetAllocations.AdmitAgentAsync`, the `HandedAgentSlot` path). The hold is bound to the started
  terminal, so the fleet panel, `fleet status` and the over-use checker see it like any agent.

When the fleet becomes a plugin process (plugin-architecture phase 4), this class becomes the plugin's
answer to a `plugin.backlogCapacity` call over the same seam. Core does not change.

## 5. What a started item becomes

`ProcessRpcHandler.StartBacklogItemAsync` starts an **ordinary agent terminal**. Nothing about it is
special once it runs.

- **Program and folder.** It runs `claude "<prompt>"` or `agy -i "<prompt>"` in the folder §5.1 chose:
  the item's checkout, or a worktree of it.
- **Session manager.** It starts unheld in one of the daemon's live session managers, like "New
  terminal here". No client's disconnect ends it.
- **Tokens.** It gets its `BEAGLE_PROCESS_TOKEN`, its question token and the agent plugin directory, as
  every spawn does.
- **Name** (#149). It is titled `<projectName>: <title>`, so the rail, the dock's Unplaced list and the
  Projects lens all lead with the project. It is tagged `backlog:<id>`.
- **Placement.** With a `desktop`, the windows are asked to place it there. Without one, it waits in the
  dock's Unplaced list and the Projects lens, which is where background work already goes.

**A failed start goes back to the backlog with its reason.**

- A spawn error (`spawn-failed: …`) re-queues the item with `notBefore = now + 30s × attempts`. After 3
  attempts it is `failed` until the user presses Retry.
- A start that can never work fails at once, with no retry: `no-folder` (the project has no folder on
  this host) or `agent-not-found` (`claude`/`agy` is not installed there).
- A start that **could not be tried** for a reason that is not the item's does not count as an attempt.
  The item stays queued with `waitingFor: no-session` ("Waiting for a session on this host (open
  BeagleTerm)") when the host has no live session manager to start it in.
- A restart that catches an item `starting` puts it back in the queue, with reason `interrupted`.

**The end.** When the terminal exits, its item is `finished` with the exit code. The exit frees its
place, and the next item is admitted at once.

### 5.1 Worktrees: only when items of one project run at once

Two agents editing one working tree trample each other, but a worktree for every item would leave a
folder per task and hide the work from the user's own checkout. The rule (decided by the user) sits
between: **the first running item of a project uses the checkout; an item that starts while another
item still works in that checkout gets a fresh worktree.**

- **Decided by the service** (`BacklogService.TryStartNextAsync`), under its lock, at the moment the item
  is marked `starting`: its checkout is its `cwd`, else the project's root on this host. If another
  `starting` or `running` item of the same project holds that same checkout (`HoldsCheckout`: active, no
  worktree of its own), this item needs a worktree. An item already in a worktree does not hold the
  checkout, so after the checkout's item exits the next item of the project is back in the checkout.
- **Made by `IBacklogWorktrees`** (`GitBacklogWorktrees`, over the host's `git`):
  `git worktree add -b bl/<id> <parent>/<repo>-bl-<id> <HEAD>`, beside the checkout rather than inside
  it. The worktree is recorded on the item (`worktree {path, branch, baseSha, checkout}`, state
  `active`) before the terminal starts, and the terminal starts in it. A checkout that is not a git
  repository gets no worktree and the item shares the folder (logged). A failure to make one is an
  ordinary failed start (`worktree-failed: …`, retried with backoff).
- **Only the backlog's own items count.** A user's terminal or an agent started by hand in the
  checkout is not tracked; the backlog cannot know whether it is editing.

**Cleanup when the item ends** (exit, a start that did not happen, or a restart that found the terminal
gone). Keep work, never keep clutter:

- uncommitted changes, untracked files included (`git status --porcelain --untracked-files=all`) →
  **kept**, `kept: uncommitted changes`;
- commits reachable from nothing else, not the base it was made from and not any remote-tracking ref
  (`git rev-list --count HEAD --not <base> --remotes`) → **kept**, `kept: N unpushed commits`;
- otherwise → `git worktree remove` and `git branch -D bl/<id>`; the item says `removed`.

A check that fails keeps the worktree (`kept: its state could not be read`): "could not tell" is never
"nothing to lose". A kept worktree is the user's to finish, push or remove; "Clear finished" forgets the
item, never its worktree. Cleanup runs off the admission loop and announces the item again when it
settles.

## 6. Pause

| State | Effect |
|---|---|
| Global pause | Nothing new starts on this host. Queued items say `paused`. |
| Project pause | Nothing new starts in that project. Other projects continue. Its items say `project-paused`. |
| Resume | Clears the switch and runs a tick at once. |

- Pause never stops, signals or detaches a running agent. Running agents finish.
- Both switches persist in `backlog.db`.
- Any client may pause and resume, including an agent: pausing starts nothing, and "hold the queue
  while I fix the build" is a reasonable thing for an agent to say. See open decision 5.

## 7. Questions first

A started item is an ordinary agent terminal, so everything it asks reaches the user through the existing
question UI:

- Claude's permission prompts and notices.
- Program Question rounds (`docs/protocols`).
- `surface_ask` / `notice_post` cards.
- The Inbox, via `needs-input` activity and attention escalation.

The backlog adds no second channel.

- A running item's `activity` comes from the terminal's live classifier. The panel draws it with the
  same `StateRing` as everything else, so a backlog agent waiting on the user shows `needs-input` in the
  backlog, on its dock card and in the Inbox at once.
- Clicking a running item focuses its terminal, where the question is.

## 8. Source adapters: integrations (phase 2, specified, not built)

An adapter turns another system's work items into backlog items and reports what happened back. Phase 1
already carries what adapters need: `source {kind, ref, url}` on every item, and an add path that takes
facts only.

### 8.1 The interface

Adapters run on the **local** daemon, the one beside the window. It holds the secrets vault
(`docs/design/secrets`), so credentials never leave this computer. An item for another host is added to
that host's backlog through the window relay, the same way `desktop.forward` crosses hosts.

```csharp
interface IBacklogSource
{
    string Kind { get; }                    // "worktrack" | "linear" | "jira"; the item's source.kind
    SourceCaps Caps { get; }                // Pull, Webhook, Claim, Heartbeat, Comment, Transition

    // Work that should become items. Idempotent: (kind, ref) is the identity. Pulling twice adds nothing.
    Task<SourcePage> PullAsync(SourceCursor cursor, CancellationToken ct);

    // Called by the admission loop right BEFORE the item starts (a second seam beside capacity).
    // Taken elsewhere → the item is dropped with reason "taken: …". Unreachable → the start waits (no attempt counted).
    Task<ClaimResult> ClaimAsync(SourceRef item, ClaimContext ctx, CancellationToken ct);
    Task HeartbeatAsync(SourceRef item, CancellationToken ct);   // while running, for lease-based sources
    Task ReleaseAsync(SourceRef item, string why, CancellationToken ct);

    // The item's life, reported back: queued, started{processId, host}, needs-input, finished{exitCode}, failed{reason}, removed.
    Task ReportAsync(SourceRef item, BacklogEvent e, CancellationToken ct);
}

record SourceItem(string Ref, string? Url, string Title, string Body, string? ProjectHint /* repo URL or workspace */,
                  string? Priority, IReadOnlyList<string> Labels, string? Agent, DateTimeOffset UpdatedAt);
```

**Configuration.** Each source is configured in Settings, and the config is kept beside the vault:
`kind`, the secret name of its credential, a filter (below), a project mapping (`ProjectHint` → project
key and host), a default agent, a priority map, a poll interval and a maximum number in flight.

**Rules every adapter follows.**

- **Identity.** One live item per `(kind, ref)`. A pull never re-adds an item that is queued, running,
  or ended inside the source's own "done" window.
- **Prompt.** The adapter builds the prompt from the source item's title, body and URL, plus a footer
  that tells the agent how to report back (the worktrack MCP, a Linear comment, …). The user can edit
  it before it starts.
- **Backoff and rate limits.** Each adapter honours `Retry-After` and backs off with jitter. A source
  that is down marks its items "source unreachable" and never fails them.
- **Status back.** Reporting is best effort and never blocks admission. A report that fails is retried
  with the next one.

### 8.2 worktrack (first planned adapter)

Worktrack v2 (`~/work/core/track/v2/DESIGN.md`) has workspaces, tasks (a plan's **slices**), leases with
epochs, and **drains** that claim tasks for a host's slots. BeagleTerm fits as a *claimer*, like an MCP
session (`mcp/<author>/<ulid>`). It is not a worktrack drain: it runs no workflow engine.

| Step | Call | Notes |
|---|---|---|
| Pull | `task_search` (`todo`, workspace, tags such as `agent:beagleterm`) | No lease is taken while an item waits. A queued item holds nothing in worktrack. |
| Claim (pre-start) | `lease.claim {workspace, tags, holder: "beagleterm/<host>/<itemId>", ttl}` | Uses the workspace's `lease_ttl`. A claim that returns a different task, or none, means the item is taken: drop it. |
| Heartbeat | `lease.heartbeat {id, epoch, ttl}` every `ttl / heartbeats_per_ttl` while the terminal lives | A fenced write (`stale_epoch`, `lease_expired`) means the lease is lost: tell the agent and mark the item. |
| Report | `task_comment` on start (the host and terminal), on `needs-input` past the workspace's `question_deadline`, and on exit | The agent itself closes or updates the task through the worktrack MCP. The adapter does not judge "done". |
| Release | `lease.release {id, epoch}` on exit or remove | Expiry is the backstop. |

- Slices of one epic arrive as separate items in that workspace's project. Worktrack's `blocks` links
  already keep a blocked slice unclaimable, so `ClaimAsync` refuses it and the item waits.
- A drain and BeagleTerm can share a workspace: the lease decides who has a task.
- Worktrack events (`events.subscribe` by sequence number) let the adapter react to `task_created`
  without polling.

### 8.3 Linear (researched 2026-12-08: linear.app/developers, pages undated)

- **API.** GraphQL at `https://api.linear.app/graphql`.
  - A personal API key goes in `Authorization: <key>`. OAuth2 uses `Bearer`.
  - Pagination is Relay-style (`first`/`after`, `pageInfo.endCursor`).
  - A 200 response can carry `errors`, so check for them.
- **Pull.** Issues filtered by team and label (`agent`), or by **delegate**, in an unstarted state,
  ordered by `updatedAt`. Updates go through `issueUpdate(id, {stateId})`.
- **Agent mode.** Install an OAuth app with `actor=app` and scopes `app:assignable` / `app:mentionable`.
  - Delegating an issue to the app makes it the **delegate**; the human stays the assignee. This raises
    an `AgentSessionEvent created` webhook with a `promptContext`.
  - The receiver must answer within 5 seconds, and must emit an activity or set an external URL within
    10 seconds, or the session is marked unresponsive.
  - Progress is reported with `agentActivityCreate` (`thought` / `action` / `elicitation` / `response`
    / `error`) and `agentSessionUpdate` (`externalUrls`, plan).
  - These map cleanly onto the backlog: queued → `thought` "Queued on <host>". Started → `action` plus
    an external URL. `needs-input` → `elicitation`. Finished → `response`. Failed → `error`.
- **Webhooks.** Signed with `Linear-Signature` (HMAC-SHA256 of the raw body), with replay protection via
  `webhookTimestamp` (±1 minute). Retries come at 1 minute, 1 hour and 6 hours.
- **Rate limits.**

  | Credential | Requests per hour | Complexity points per hour |
  |---|---|---|
  | Personal API key | 2,500 | 3,000,000 |
  | OAuth app | 5,000 | 2,000,000 |

  A single query is capped at 10,000 points. Over a limit, the API answers 429 `RATELIMITED` with
  `Retry-After`.
- **Constraint.** Agent mode needs a reachable webhook endpoint and a 10-second acknowledgement. A
  desktop app has neither on its own. Phase 2 starts with **polling under a personal key** (delegate or
  label filter, comments for status), and adds agent sessions only with a relay (open decision 9).

### 8.4 Jira Cloud (researched 2026-12-08)

- **Search.** `POST /rest/api/3/search/jql`, paged with `nextPageToken`. The old `/rest/api/3/search`
  was removed in 2025. There is no total count, and JQL must be **bounded**, for example
  `project = X AND labels = agent AND statusCategory = "To Do" ORDER BY Rank`.
- **Claim and report.** Claim by transitioning to In Progress (`GET`/`POST /issue/{key}/transitions`)
  and assigning. Report with comments in ADF and a final transition.

  > The transition and comment shapes are from the long-standing v3 reference. They were not
  > re-verified for this design; re-check them before building.
- **Rate limits** (atlassian.com rate-limiting page, updated 2026-12-08).
  - Points-based quotas have applied to OAuth and Forge apps since 2026-03-02. API-token traffic is
    excluded from the points quota, but the burst limits still apply: GET 100/s, PUT 50/s, and 20
    writes per 2 seconds per issue.
  - Back off by reading `RateLimit-Reason`, then honour `Retry-After`.
- **Credentials.** Start with an API token held in the vault.
  - Scoped tokens have a reported `/search/jql` failure (JRACLOUD-96181), so test them before relying on
    them.
  - Webhooks registered through the REST API expire after 30 days unless refreshed, so polling stays the
    primary path.
- **Agents in Jira.** Atlassian announced them on 2026-02-25 (open beta, with GA reported in May 2026).
  They appear in the assignee list, and their extensibility is MCP. No Linear-style agent-session API
  was found, so Jira stays poll + transition + comment.

### 8.5 How comparable products queue agent work (as of 2026-12)

| Product | How work enters | Concurrency and queue controls | Status back |
|---|---|---|---|
| GitHub Copilot coding agent (docs.github.com) | Assign an issue to Copilot, the Agents tab, schedules, Slack and Teams | One branch and one PR per task. Each Actions session is capped at 59 minutes. No user-visible queue or pause. The April 2026 incident put session-start delays at about 54 minutes. | Session log and a PR |
| Cursor cloud agents (cursor.com docs) | Delegate in Linear, or @Cursor | Users report roughly 8-10 simultaneous agents, with no official number | Linear comments and PRs |
| OpenAI Codex in Linear | Assign, @mention, or a triage rule | No published concurrency | Linear activity and a summary |
| Devin (docs.devin.ai) | Assign a ticket (Linear or Jira playbooks), or @mention | Usage-metered (ACUs). No queue control. | Session link |
| Claude Code GitHub Actions | @claude in an issue or PR | GitHub concurrency groups | Comments and commits |
| Linear delegation | Delegate to any agent app | Left to the agent | AgentSession activities |

None of them gives the user a visible, reorderable queue gated on their own machines' capacity, with
pause. That gap is what this feature fills. Their common entry point, assign or delegate an issue, is
exactly the source-adapter pull, so adapters should accept "delegated to BeagleTerm" as a filter.

## 9. Surfaces (phase 1)

**Daemon RPCs.**

| Method | Params |
|---|---|
| `backlog.add` | `{project?, cwd?, agent?, prompt, title?, priority?, estimate?, desktop?, source?}` |
| `backlog.list` | `{project?, subscribe?, window?}` |
| `backlog.remove` | `{id}` |
| `backlog.reorder` | `{id, beforeId? \| position?}` |
| `backlog.update` | `{id, priority?, title?, prompt?}` |
| `backlog.pause` / `backlog.resume` | `{project?}` |
| `backlog.retry` | `{id}` |
| `backlog.clear` | `{project?}`: forgets ended items ("Clear finished"); replies `{removed}` |

- Subscribers hear `backlog.changed {item}`, `backlog.removed {id}` and
  `backlog.state {paused, maxRunning, running, capacity}`.
- Refusals carry `data.reason`: `bad-request`, `not-found`, `unknown-project`, `ambiguous-project`
  (with `candidates`), `bad-agent`, `bad-cwd`, `too-many`, `starting`, `not-queued` or `not-ended`.
- None of the methods starts work on the request path: admission starts work on its own loop.

**GUI relay.** `BacklogMessageHandler` bounds each `backlog:*` message and relays it to the routed host.
`SmHandler` forwards `backlog:changed`, `backlog:removed` and `backlog:state` host-wide, with
`sessionManagerId` injected.

**`beaglectl backlog`** has the verbs `add`, `list`, `remove`, `move`, `pause`, `resume`, `retry` and `clear`.
The MCP tools are `backlog_add`, `backlog_list`, `backlog_remove`, `backlog_reorder`, `backlog_pause`,
`backlog_resume`, `backlog_retry` and `backlog_clear`. The agent-plugin skill `beagleterm-backlog` covers them. With no
`--project`, the caller's cwd decides the project.

**The window.** The rail has a **Backlog** lens. It shows:

- a global pause toggle, and "running N of M" with the capacity sentence;
- one section per project, each with its own pause toggle and an Add form (prompt, agent, priority,
  title);
- rows with a `StateRing`, the title, a priority badge, why it waits or why it failed, and actions to
  move up or down, remove and retry, and "Clear finished" for the host;
- for a running item, a link that focuses its terminal.

## 10. Decisions (resolved 2026-12-08)

1. **When a running item stops counting against capacity:** when its terminal exits, as built. An
   idle-time release (an agent `ready` for a while counts as done) can come later.
2. **Default running cap with no capacity provider:** 2 per host (`BEAGLE_BACKLOG_MAX_RUNNING`).
3. **Scope:** one backlog per host. A cross-host "next free host" dispatcher can come later, on the same
   seam.
4. **Who may pause, remove and reorder:** any client, agents included.
5. **Fairness:** priority, then round robin by last start. Per-project caps and weights can come later.
6. **Worktrees:** not for the first item; only for an item that starts while another item of the
   project is still working in the checkout (§5.1). A finished item's worktree is removed unless it
   holds uncommitted or unpushed work, in which case it is kept and the item says why.
7. **Ended items:** the last 200 are kept, with Retry, plus "Clear finished" (`backlog.clear`,
   `beaglectl backlog clear`, `backlog_clear`, the lens button).
8. **First adapter:** worktrack (§8.2), claiming the task's lease just before the item starts (phase 2).
9. **Linear:** polling with a personal key first; agent sessions (a webhook answered within 10 seconds)
   only through the web host or a relay.
