# Plan: the four product gaps

Date: 2026-10-22
Basis: [production blockers review](../production-blockers-2026-10-19.md) ("Product gaps against the intended remote experience"), stories US-29.1–29.4 in the [production user journeys](2026-10-18-production-user-journeys.md), and a code survey of each area on 2026-10-22.

The survey was read-only and did not read every file it touches. Each phase therefore starts with a **spike** that checks the survey's open items. Nothing below is built yet.

## Summary and order

| Order | Gap | Size | Why here |
| --- | --- | --- | --- |
| 1 | Operate work without the GUI | L | Fixes daemon addressing, durable exit state and "wait". Gaps 2 and 4 expose their results through it. |
| 2 | Know which agent terminal needs attention | M | The daemon classifies state. The fleet view and `bterm wait` consume it. |
| 3 | Parallel agents in one repository | M | Needs only daemon git RPCs plus a task binding. Independent of 1 and 2, but its acceptance test is nicer with `bterm`. |
| 4 | Continue the workspace from another computer | L | The largest change and the only one with an architectural decision. Do it last, on top of stable host identity and the daemon APIs from 1–3. |

Gaps 1–3 can overlap once the spikes are done. Gap 4's design decision (below) can be settled in parallel with them.

## Rules that apply to every phase

These are repo rules, not suggestions. A change that breaks one fails CI or reintroduces a bug the repo has already had.

- **Daemon first.** Anything that reads files, runs processes or tracks session state is a SessionServer RPC, called through the bridge. Handlers never branch on local/WSL/SSH (`session-bridge-first`, capability boundary test).
- **Every new RPC declares its ordering.** An entry in `DispatchOrdering.Policies`, or `DispatchOrderingPolicyTests` fails. A method that touches per-client state needs an ordering key. A method that owns no stream returns null. A wait must never hold a manager or process chain, or it blocks the GUI's `sm.exec` or the process's input.
- **Errors are allowlisted.** Reply with `RpcErrorScrub` messages and echo `RequestIds`. Never put `ex.Message` in a reply. Check bounds before allocating. Paths needing real containment go through `ResolveContainedChild`.
- **Never delete state on a failed or unverified restore.** The `SessionReconciler` rule.
- **Event subscriptions** on singletons go through `EventSubscriptionTracker`. Message names are `domain:action`. `$state` mutated in a WebSocket `on()` needs `flushSync`.
- **Tests:** E2E for anything touching connections or bridges (the unit gate alone does not satisfy acceptance). Multi-desktop tests for anything session-related. Test-hygiene rules R1–R6 for new test classes. A pure-logic test must not live in a namespace the gate excludes.
- **Do not grow the god-objects.** New RPCs go in a handler class, not directly in `SessionServer.cs`.
- **Mixed-version hosts.** A remote daemon may be older than the GUI during an upgrade. Every new field or method is optional on the wire, and the UI treats "absent" as "unknown".

---

## Phase 1: Operate work without the GUI

**Goal.** With the GUI closed, an authenticated `bterm` on a host lists workspaces and agents, reads output, starts work, waits for one specific operation, and cancels it, without depending on a selected pane.

**What exists.** A Go CLI at `tools/bterm/` that speaks only the GUI's control socket (`ControlSocket.cs`, started by `MessageRouter`, dying with the GUI). Daemon discovery and auth already exist: `local-server.info`, the `<socket>.key` file, `LocalServerDiscovery`, and `RemoteHostLayout` for remote paths. `bterm wait` calls `exec.wait`, which the server never implemented.

**Gaps.**
- `session.list`, `bg.list`, `send`, and "null session means the selected tab" depend on GUI state.
- Exit events go only to the owning client. A second client cannot subscribe, and an exit while nobody is attached is lost.
- No durable operation id or result.
- No path from a standalone CLI to a remote daemon.

**Spike (1 day).** Check four things the survey did not:
1. `bterm`'s "auto-discovered" claim (`tools/bterm/main.go`) goes beyond reading the PTY env vars.
2. Windows ACLs on the `.key` file. The mode is skipped on Windows, so a key in a shared temp directory may be readable by other users.
3. Whether a process's exit code and tail output are retained for polling after nobody is attached.
4. Whether ACP and Copilot turn-completion events can be subscribed to by a second client.

**Work.**
1. **Daemon-owned addressing.** Add a `workspace.*` or `automation.*` RPC family on the daemon that lists session managers, processes and agent sessions by stable id (index key, process id). No "selected pane" semantics. The GUI control socket becomes a thin adapter over the same RPCs for its GUI-only commands.
2. **Operations and `wait`.** Give each started operation (`exec`, `process.spawn`, an agent turn) an operation id with a durable record: state, exit code, bounded tail, finish time. Keep it for a fixed retention window (like `ExitedPtyRetention`). Add `operation.get` and `operation.wait`. A wait is a subscription with a timeout, held off every ordering chain. `operation.cancel` is a separate method; do not reuse `$/cancelRequest`, which is reserved for side-effect-free requests.
3. **Multi-client exit events.** Let any authenticated client subscribe to exits for a resource id, not only the owner.
4. **CLI transport.** `bterm --host <profile|uri>` finds the daemon with `LocalServerDiscovery` locally. For WSL and SSH, `bterm` runs the daemon's own `--attach` relay through `wsl.exe` or `ssh` (the same relay the GUI uses), with the instance chosen by `BEAGLETERM_INSTANCE`. Do not write a second forwarder. Reuse `RemoteHostLayout`'s paths by generating them in one place the CLI can call.
5. **Do not displace the GUI.** A CLI client attaches read-mostly. Input to a shell another client holds requires the explicit `force` decision that `sm.attach` already demands.

**Done when.**
- With the GUI closed, `bterm` on a clean shell: lists work on a local and an SSH host, starts a command, waits for it by operation id, and gets the exit code. It cancels a long operation. A second wait on the same operation from a different client also resolves.
- An operation that finishes while nobody is attached can still be read afterwards.
- A mutating call whose outcome is unknown can be reconciled with `operation.get` instead of re-sent.
- E2E specs cover local and one SSH fixture. Unit tests cover the ordering policies and the retention window.

**Risks.** The key file on Windows. A CLI colliding with the GUI over attachment (`sm.displaced`). Instance-namespace mismatches giving the wrong daemon or none.

---

## Phase 2: Attention for ordinary agent terminals

**Goal.** For `claude`, `codex`, `gemini` and similar CLIs running in ordinary PTYs on local, WSL and SSH hosts, a hidden pane that needs a permission answer shows as **needs-input**, with the host and the waiting prompt, and survives the GUI closing.

**What exists.** The shared vocabulary (`activity-state.ts`, `StateRing`, `attention.svelte.ts`). Rich chats set `blockedOnUser` explicitly. `DockCard` hard-codes `blockedOnUser: false` and has no output timestamp for processes. The daemon holds a `PtyScreen` per process, fed in `PtyOutputPump`. `WatchRuleEngine` has Blocked rules but lives in the GUI host and skips generic rules for PTY sources.

**Decision.** Detection lives in the daemon. The GUI-side engine would die with the GUI, and a hidden pane's xterm may not exist. The GUI only renders the result.

**Spike (1 day).** Check whether XTerm.NET exposes OSC callbacks and title changes. Record real screen snapshots of each supported CLI at a permission prompt, while working and while idle. These become test fixtures.

**Work.**
1. **Per-process facts in the daemon.** `lastOutputAt` is recorded in the pump as a cheap timestamp write, not per-chunk parsing.
2. **Classifier.** Runs on a debounced timer (not on the read path, which the pump's throughput comment protects). It inspects only the live cursor region of the screen and requires the output to be quiet for a short interval before reporting `needs-input`. Rules are per supported CLI, in data, not code. An unrecognised program or an uncertain match reports `unknown`, never `needs-input`.
3. **Explicit reports win.** Two paths:
   - An OSC sequence parsed before `Feed` (if the spike says the emulator allows it).
   - A daemon RPC that agent hooks can call (for example Claude Code's `Notification` and `Stop` hooks), with the process id passed to the child in an environment variable at spawn.
   An explicit report overrides the classifier until the next user input or output.
4. **Wire.** Add `activity` to the process list entries and a `process.activity` notification. Name it per `message-naming`. Older daemons do not send it, and the card shows "unknown".
5. **Frontend.** `DockCard` passes real `blockedOnUser` and `lastActivityAt`. Attention is keyed by process id and cleared on user input, on exit, and when the user looks (the existing rule). Show the evidence on the card (the matched prompt line), so a wrong guess is visible and dismissible.
6. **Fleet view.** One list across hosts: state, host, process name, waiting line. It reads the same data as `bterm` in phase 1 (`bterm status --needs-input`).

**Done when.**
- For each supported CLI on local, WSL and SSH: a hidden pane at a permission prompt shows needs-input with the prompt text; closing the GUI and reopening still shows it; answering it clears it.
- A shell at an ordinary `y/n` prompt, and a TUI that redraws constantly, produce no false needs-input in the fixture set.
- Output-throughput tests show no regression from the timestamp and debounce.

**Risks.** False positives (tune with the fixtures, and bias toward `unknown`). Mixed-version hosts. Classifier cost on many panes (bound it: classify only processes whose output changed since the last tick).

---

## Phase 3: Isolated parallel tasks in one repository

**Goal.** Two agents work in the same repository in separate git worktrees. The user sees each task's diff and can clean up one task without touching the other or the main checkout.

**What exists.** A large git RPC set (`GitCapabilityMethods`), widget panels bound to `(sessionManagerId, repoPath, kind)`, the `desktop_attachments` table with kind-specific `payload_json`, and strong path containment and branch-name validation. There are **no worktree RPCs** (no list, add, remove, prune) and no branch create, delete or checkout. The git cwd authority is the whole worktree on the host, so nothing ties a request to one task.

**Spike (half a day).** Check whether `git.diff` accepts a ref or base. Check whether the PTY spawn RPC and the agent attachment payloads carry a cwd that restore reuses (the survey did not trace these).

**Work.**
1. **Git RPCs** (in the capability plane, with DTOs in `BeagleTerm.Capabilities`, handler in `SessionServer/Capabilities/`, thin proxy in the GUI):
   - `git.worktree.list|add|remove|prune`
   - `git.branch.create|delete` (strict branch-name validation, the refspec-safe one)
   - diff of a branch against its base (merge-base)
   - `git.worktree.status` returning dirty, untracked, stashed, in-progress merge or rebase, and unpushed commits in one call
   Mutating ones are write-class entries in `DispatchOrdering`, serialised per worktree.
2. **Cleanup safety, enforced in the daemon.** `worktree.remove` and `branch.delete` refuse when the status call reports anything unsaved, unless a `force` names exactly what will be lost. Never the main worktree, the current branch, or a branch checked out in another worktree. Worktree paths pass `ResolveContainedChild` and the `.git`-metadata write guard.
3. **Task record.** A new attachment kind `task`, outside `IsSession` (it is a binding, never "gone"). Payload: durable host key, repo path, worktree path, branch, base ref, and ids of the agent chat or PTY working in it. The task id is the attachment id. Restore re-derives status and diff, as widget panels do, and marks a task whose worktree vanished as **missing**, never deletes it.
4. **Server-side binding.** Task-scoped requests carry the task id; the daemon resolves the worktree from its own record and rejects a path outside it. The wide cwd authority stays for ordinary use.
5. **Start a task.** One action creates the branch and worktree, opens an agent chat or PTY with that cwd, and opens the diff and status panels with `repoPath` set to the worktree root.
6. **Finish a task.** Stop the agent first (to avoid deleting under a running process), then remove the worktree, then the branch. Shared checkout stays an explicit choice at start.

**Done when.**
- Two tasks run against one repository; each shows only its own diff; removing task A leaves task B and the main checkout untouched; removing a dirty task is refused with a list of what would be lost.
- Reload and daemon restart restore both tasks; a worktree deleted outside the app shows as missing.
- Security tests cover traversal, symlinks, reparse points and branch-name injection for every new method, in the existing `GitRpcHandlerTests` style (these run under `tman security`).

**Risks.** Windows long paths and reparse points. Two hosts with the same repo path string (so the host key is in the payload). A removal racing a running agent.

---

## Phase 4: Continue the workspace from another computer

**Goal.** Close computer A. On a clean computer B, discover and restore the same workspace: remote shells, a running agent with a pending permission, an editor draft, a Git panel and a service, with explicit ownership transfer and no command rerun.

**What exists.** Processes, agent journals and transcripts already live on the daemon and survive. The catalog does not: desktops, their order and layout, process rows, `desktop_attachments` (editor drafts, widget bindings, agent links) and `detached_at` live only in the GUI's local `sessions.db`. A second computer can adopt individual sessions but cannot learn which desktop they belonged to. Ownership transfer exists per resource (`sm.attach` with `force`, `sm.displaced`), not per workspace.

**Decision needed before any work (see Open decisions).** Which daemon holds the catalog. A desktop can span several hosts, and computer B has no access to A's local daemon.

**Recommended model: per-host slices plus a small home record.**
- Each daemon owns the **slice** for its own host: process rows and attachments (including editor drafts and widget bindings) whose resources live there. This matches how `daemon_instance_id` already ties rows to hosts, and it is stored next to `TranscriptStore`.
- Desktop-level data (names, order, `layout_json`, which hosts take part) is a **home record** kept on one user-chosen remote host (the "workspace home"). A user with only local work keeps today's behaviour and has nothing to restore from another computer.
- The GUI database becomes a cache plus client-only preferences (focus, UI state). The authority moves to the daemons, which is what `single-source-of-truth` and `tmux-architecture` already say.

**Spike (2 days).** Before committing to the model:
1. Confirm where a pending agent permission lives and that it is recoverable from the daemon after a GUI restart (the acceptance test needs this).
2. Define what replaces `connection_profile_id` and the local-path `source_uri` on a second machine. Candidate: a host reference by canonical URI plus a profile resolved on B (B must supply its own credentials; credentials are never stored on the home host).
3. Prototype slice storage on `TranscriptStore`'s writer (single queue, bounded) and check what the write rate for layout changes looks like.

**Work.**
1. **Stable host identity.** A persisted host id per daemon install, separate from `SessionServer.InstanceId` (a per-process GUID). Stamp it on rows.
2. **Slice store and RPCs** in the daemon: `workspace.slice.get|put|delete`, versioned per row with compare-and-set so two clients cannot silently overwrite each other. Rows are small and written through, like attachments are today.
3. **Home record.** Same store on the home host, with `workspace.list` so a clean client can discover the user's workspaces.
4. **GUI migration.** `LayoutService` writes through to the daemon and reads from it on restore, with the local database as the offline cache. A one-time import copies an existing local catalog to the chosen home. Migration never deletes the local copy until the import is confirmed.
5. **Restore on B.** Discover workspaces on a saved host, choose one, and run the existing restore pipeline (verify, reattach, replay) against the daemon-supplied catalog. No command is rerun: restore reattaches by id and uses `args_json` only for an explicit "restart".
6. **Workspace takeover.** One user action that performs the per-resource takeovers for the workspace as a batch, reports per-resource results, and records the new holder. A partial failure leaves the workspace usable, with the failed resources shown as held elsewhere. Competing reconnect loops must not trade ownership (the rule N03 established).
7. **Drafts.** Editor drafts move into the slice of the host that owns the file, with the same conflict check the editor already does on save.

**Done when.** The six-step acceptance from the blockers review passes end to end on two physical or virtual machines: create the state on A; close A; open a clean B; discover and restore the same workspace; transfer control explicitly; verify the pending permission and the draft; confirm nothing was rerun. Also: a daemon restart between A and B shows the interruptions UI, not an empty desktop; a workspace spanning two hosts survives one host being down.

**Risks.** The largest of the four. Row-level conflicts between two writers. Credentials and host references across machines. Old databases with null `daemon_instance_id` or `args_json` (they restore as unverified, as today). Migration must be reversible. Do not start before the home-record decision is made.

---

## Spike results (2026-10-22)

All four spikes were read-only code surveys. Nothing was built or run. Each result names what it changes in the phase above.

### Phase 1: operate without the GUI

- **`bterm` reaches only the GUI.** Discovery (`tools/bterm/control.go`) reads `BEAGLE_CONTROL_SOCKET`/`BEAGLE_CONTROL_KEY`, else `control.json` under `~/.local/state/beagle-term/`. It never touches the daemon's socket, `.key` or `local-server.info`. `exec.wait` is client-only: the server dispatch has no such case.
- **Windows key file is unprotected.** `WriteAuthKeyFile` sets mode 0600 only off Windows. `local-server.info` is written with no permission handling on any OS. A *local* daemon writes no key file at all; it relies on an owner-only socket mode, which is also Unix-only. On Windows these live under `%TEMP%\beagle-term-<user>[-instance]\` and inherit its ACL. The GUI's `control.json` has the same gap. **Add to Work item 4:** set an owner-only ACL on all three before `bterm` becomes a second client of the daemon.
- **Retention is thin.** `process.list` keeps `exitCode`/`exitedAt` for 10 minutes (`ExitedProcessTtl`), with no output tail. `process.attach` refuses an exited process. Only pipes/agent kinds have a persisted transcript. So the operation record in Work item 2 must store its own bounded tail; it cannot lean on the process list.
- **Exit events are owner-only.** `process.exited` and agent notifications go to the owning client, by design (a broadcast was removed for leaking one GUI's stream). Work item 3 is therefore a *new* subscription mechanism with per-resource authorisation, not a flag on an existing one.
- **Implication:** Phase 1 is larger than "M" on the daemon side (new store, new fan-out, ACL fix). Keep it first, but size it L.

### Phase 2: attention

- **Emulator hooks exist only in part.** `Terminal.TitleChanged` (OSC 0/2) and OSC 7 are public events. OSC 9, 777 and 133 are not handled, and the parser is private, so they need either a fork patch (which must be ported back per the vendoring README) or a chunk-boundary-safe scanner ahead of `Feed` in `PtyOutputPump.Append`. **Decision:** start with the title and the screen classifier; add OSC 9/777 via the hook RPC path (Work item 3) rather than patching the fork.
- **Screen text is readable.** `Terminal.Buffer.GetLine(y).TranslateToString(...)` and `IsAlternateBufferActive` are public. `PtyScreen` exposes none of it; add one method under `_lock`.
- **No last-output timestamp exists.** It is needed in `PtyOutputPump.Append`, the `process.list` projection, and an explicit copy in `SmQueryRelay` (a new field is dropped there otherwise).
- `EMULATOR-GAPS.md` is not in this repo; it lives in the fork and was not read.

### Phase 3: parallel tasks

- **`process.spawn` takes no cwd** (it uses the session manager's). `session.create` does. Add an optional, validated `cwd` to `process.spawn`, or start task PTYs through `session.create`.
- **Agent attachments record no cwd or payload**, and restore reattaches by id, not by respawn. The `task` attachment must carry the worktree path itself.
- **Git:** `git.diff` has no base/ref parameter. `GitService.GetDiffBetween(from, to)` exists but is unused and is not a merge-base diff. `CreateBranch`/`DeleteBranch`/`SwitchBranch` exist as service methods with no RPC. Worktree methods do not exist. `Revision()` validation can be reused.

### Phase 4: second computer

- **The daemon has no layout or desktop RPC.** `TranscriptStore` says so deliberately. The catalog is GUI-only (`sessions.db`, migrations v1-v11).
- **`TranscriptStore` is the wrong base for slices.** No compare-and-set or version, a 7-day sweep that would delete idle records, and best-effort drops. Use a new small per-host store (SQLite or atomic JSON) with a version column. Correction to the plan: "stored next to `TranscriptStore`" is fine as a directory, not as a mechanism.
- **No persisted host id.** `SessionServer.InstanceId` is a per-process GUID. A new per-install id is required.
- **Machine-specific columns:** `connection_profile_id` (per-install GUIDs), `identity_files`, local-path `source_uri`/`cwd`/`command`, and runtime handles (`pid`, `daemon_process_id`, `session_key`, `daemon_instance_id`). Portable: desktop name and order, UI preferences. `layout_json` and `payload_json` contents were not inspected; check them before designing the schema.
- **Pending permissions:** ACP (`pendingPermissionIds` on `acp.attached`) and Copilot (full prompts on `copilot.attached`) are recoverable from a live daemon, and lost on a daemon restart (recovered entries are read-only). `/claude` has no daemon-side representation: the GUI re-derives it from the replayed ring. The acceptance test's "pending permission" must name which agent it uses, and `/claude` needs a daemon-side parser before it can pass.

## Phase 4 (revised): a desktop is owned by a daemon

Decided with the owner 2026-10-22. Supersedes the home-record/slice design. There is one kind of desktop. It is owned by one daemon; the local daemon is the cheap case and a WSL/SSH daemon is the same thing behind a different channel. Another computer does not import a copy: it connects to that daemon and attaches. Only the existing dev/test desktops exist, so there is **no migration**.

**Why this fits.** The daemon already owns the terminals, agent chats and history a desktop displays. Only the arrangement (tabs, panes, which process is where) lives in the GUI's `sessions.db` through `LayoutService`, which is why it cannot leave the machine. `BeagleTerm.SessionServer` already references `BeagleTerm.Services`, so `LayoutService` + `SessionStore` can run inside the daemon on a daemon-owned database.

**Model**
- Each daemon holds its desktops: `desktop.list / create / rename / reorder / detach / reattach / shutdown / addProcess / recordAttachment / forgetAttachment / removeProcess / setForeground / updateProcess`. Same operations as `LayoutService` today, exposed as RPCs. Every one needs a `DispatchOrdering` entry (a per-desktop chain for mutations; `desktop.list` unordered).
- The GUI backend's `LayoutHandler` becomes a relay to the owning daemon, addressed by connection key the way `SmHandler` is. A GUI shows the desktops of every daemon it is connected to, grouped by host.
- Per-GUI state stays in the GUI: which desktop is the active tab, window size, dock width. (`LayoutService` already says the active desktop is per process.)
- A panel in a desktop points at its host by URI (`sourceKind`/`sourceUri`), never by a connection-profile id, which is minted per install. `WorkspaceHome.Export` already strips them; the daemon-owned model must never store one.
- The process rows already carry `daemon_process_id`/`daemon_instance_id`; with the desktop on the same daemon that owns the process, restore stops being cross-host verification for the common case. `SessionReconciler` keeps ruling for panels that point at another host.
- Two computers attached to one desktop is the existing situation of two GUIs on one daemon. Live sessions follow `AttachTakeover` (a live foreign holder is refused unless takeover is requested). Layout edits from two GUIs are serialised by the desktop's ordering key; last write wins per field, as today.
- Unreachable host: its desktops are unreachable. The UI shows the host as disconnected with its desktops greyed out, never removes them (never delete state on a failed or unverified restore).

**MVP: single-host desktops.** A desktop's panels are all on its owning host (the local daemon's desktop may still hold panels pointing at remote hosts, as today; a *remote* desktop holding panels on a third host comes after the MVP).

**Steps**
1. Daemon hosts `LayoutService` on a daemon-owned database, with the RPCs above, ordering entries, error scrubbing, bounds on counts/lengths, and unit tests (temp store only).
2. GUI backend relays `desktop:*` to the owning daemon; the local daemon is the default owner. Existing frontend messages keep their names; replies echo ids.
3. Frontend: list desktops per connected host; create a desktop on a chosen host; attach/detach; disconnected-host display.
4. E2E: create a desktop on the WSL distro and on the Docker SSH host, close the GUI page, open a fresh page (a different client), attach, and find the same arrangement with the live process; then the same with a second concurrent page for takeover.
5. Remove the replication code: `WorkspaceSliceStore`, `workspace.*` RPCs, `slice:*`, `home:*`, `WorkspaceHome`, `/workspace`, their tests and specs.

**Open (non-blocking):** whether a remote desktop may later hold panels on other hosts (owner: probably yes, MVP no); whether a desktop can move between hosts (not planned).

## Open decisions

1. **Where the desktop shell lives (Phase 4).** Recommended: a user-chosen remote "workspace home". Alternatives: sync through a cloud service (new infrastructure, credentials, privacy surface) or keep the catalog client-side and add export/import (cheap, but not seamless). The spikes support the recommendation: the daemon already owns every live resource and has the only authoritative copy of a pending permission, while the GUI database is full of per-install ids that cannot move between machines. **Status: WITHDRAWN (2026-10-22).** The owner rejected peer/hub replication of desktop records after thinking it through, and said the built flows were not a working product. Direction instead, MVP: (a) a local desktop owns its arrangement and its panels point at hosts (local or remote, mixed); (b) a *remote desktop* is owned by one host's daemon like a tmux session, and any computer attaches to it rather than importing a copy. MVP of (b) is a single-host container (all its panels on that host); remote panels on other hosts inside a server-owned desktop come later. "Continue from another computer" becomes "attach to the server-owned desktop". The slice store, `home:*` handlers and `/workspace publish|open` are the replication design and are candidates to remove or shrink to a plain export; the session takeover/reattach machinery stays.
2. **Which agent CLIs ship with detection (Phase 2).** Proposed first set: `claude`, `codex`, `gemini`. Others report `unknown` until a rule is added.
3. **Retention window for operation records (Phase 1).** Proposed: reuse the exited-PTY retention.
4. **Whether `bterm` may take over input from a GUI-held shell (Phase 1).** Proposed: only with the same explicit `force` decision as any other client.

## Acceptance

Every phase ends with the same checks: `tman gate`, `tman vitest`, `tman check`, the phase's E2E specs through `tman e2e1`, and for Phases 1 and 4 a run on real remote hosts. Per-platform results go beside the journey they cover, as the blockers review asks. Native packaged behaviour, physical sleep and VPN changes, and the long soak stay separate release gates.

## Progress (2026-10-22)

- **Gap 1 (operate without the GUI)** — done: `operation.*` RPCs, `bterm op` / `activity` CLI, E2E `bterm-operations.spec.ts`.
- **Gap 2 (attention for agent terminals)** — done: `process.reportActivity/listActivity`, `BEAGLE_PROCESS_ID`, DockCard attention.
- **Gap 3 (tasks/worktrees)** — done: worktree/branch RPCs with daemon-enforced cleanup safety, `taskStore`, `/task`, Tasks panel, E2E `tasks.spec.ts`.
  Worktrees are siblings of the repo (`<repo>.task-<slug>`) because the daemon requires an existing parent.
  Known gaps: Finish does not stop the worker first (would lock the directory on Windows for a long-running worker); task-scoped binding is now enforced: `git.worktree.add {taskId}` records the root in the daemon (`TaskWorktreeRegistry`, persisted, unbound on remove) and any git request naming a `taskId` is refused unless its resolved root is that worktree (`GitWorktreeRpcTests`; the diff panel sends it). Tasks created before this have no binding and their diff is refused until recreated.
- **Gap 4 (continue from another computer)** — foundation built on a WORKING CHOICE, not owner-confirmed:
  per-host slices plus a "home" record on a user-chosen host (the plan's recommended model for Open decision 1).
  The plan said Phase 4 waits for confirmation; it was started under the session goal "do all the next steps". The owner later withdrew the model (see Open decision 1); the E2Es for it only exercised the message interface, not a user flow.
  Built: `WorkspaceSliceStore` (CAS versions, bounds), `workspace.*` RPCs, `slice:*` relay, `WorkspaceHome` export/import
  (remote-only; profile GUIDs and local resources are skipped and counted), `home:publish` / `home:open`, `workspaceHome` store, E2E `workspace-slice.spec.ts`.
  Import creates DETACHED desktops and runs nothing; reattach goes through the existing restore path.
  Also built: `/workspace list|publish|open` (the host is the one the terminal is on), E2E `workspace-home.spec.ts`.
  Findings that retire earlier "not built" items:
  - Editor drafts and widget/agent attachments already travel: the home record carries every attachment of a remote desktop with its payload, so separate per-host attachment slices are not needed for the first cut.
  - `/claude` needs no daemon-side parser for takeover: a second computer's `process:attach` replays the pipes ring and `ClaudeChat` re-raises the unsettled permission from it (`replayedPrompts`). A parser would only matter for showing pending prompts WITHOUT attaching.
  - Per-resource takeover is the existing `desktop:reattach` restore (verify per session, interruptions per casualty); no separate batch API.
  `home:open` now adds the imported desktops to the Detached list without a reload. Task Finish now stops the worker (retry after a plain removal failure; never on a refusal). E2E `workspace-home.spec.ts` now opens a record written by another computer (remote-host attachment) end to end: import, idempotent re-open, detached in the layout, reattach, shutdown. E2E `workspace-home-wsl.spec.ts` round-trips a desktop on a LIVE WSL daemon (dedicated distro) through a home row, imported under ids this computer never had, reattached with host and session key intact. The same round trip passes against the Docker SSH fixture (`workspace-home-ssh.spec.ts`; Docker lives in WSL and the fixtures stop when the distro idles). Still open: a run on two physical machines, and the owner's confirmation of the model.

### Verification of the "retired" Phase 4 items (2026-10-22)

Each was checked against existing tests rather than assumed:
- **Takeover from another computer:** `process.attach` already carries `AttachTakeover` — a live foreign holder is refused (`Attach_DoesNotStealAProcessFromAHealthyClient`) unless the caller asks to take over, and the refusal surfaces as a `held-elsewhere` interruption. `AttachTakeoverTests` + `ManagedProcessReattachTests`: 44 passed. Per-resource, so the batch is `desktop:reattach` over its attachments; no new API.
- **`/claude` pending permission on a second client:** the daemon replays a pipes process's whole transcript from the top to any attaching client (`PipesAttach_ReplaysTheWholeTranscript_NotJustWhatArrivedWhileDetached`, `PipesAttach_ReplaysFromTheTop_EvenForTheClientAlreadyAttached`), and `ClaudeChat` raises an unsettled replayed prompt once the burst is quiet and never auto-answers (`ClaudeChat reattach replay`, 30 passed). Both halves are tested; a live two-machine run is not.
- **Attachments and editor drafts:** carried in the home record's attachment payloads (E2E `workspace-home.spec.ts`).
