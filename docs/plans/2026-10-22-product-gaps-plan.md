# Plan: the four product gaps

Date: 2026-10-22
Basis: [production blockers review](../production-blockers-2026-10-19.md) ("Product gaps against the intended remote experience"), stories US-29.1–29.4 in the [production user journeys](2026-10-18-production-user-journeys.md), and a code survey of each area on 2026-10-22.

The survey was read-only and did not read every file it touches. Each phase therefore starts with a **spike** that checks the survey's open items.

> **Status, 2026-11-06: all four phases are built.** The text below is the plan as written on 2026-10-22 and is kept for the reasoning; **Progress (2026-10-22)** at the end records what shipped and how it was verified. Where the two disagree, Progress wins. Known leftovers: `bterm wait <id>` (a GUI execution id on a control-socket method the server never implemented) was removed in favour of `bterm op wait <operation-id>`; the 2026-10-23 full E2E run was on commit `8dd0de1`, so re-run it at HEAD before relying on it; the two-computer takeover and `/claude` pending-permission checks were verified by unit tests, not by a live two-machine run.

## Summary and order

| Order | Gap | Size | Why here |
| --- | --- | --- | --- |
| 1 | Operate work without the GUI | L | Fixes daemon addressing, durable exit state and "wait". Gaps 2 and 4 expose their results through it. |
| 2 | Know which agent terminal needs attention | M | The daemon classifies state. The fleet view and `bterm wait` consume it. |
| 3 | Parallel agents in one repository | M | Needs only daemon git RPCs plus a task binding. Independent of 1 and 2, but its acceptance test is nicer with `bterm`. |
| 4 | A desktop is owned by a daemon (attach from another computer) | L | The largest change and the only one with an architectural decision. Do it last, on top of the daemon APIs from 1–3. |

Gaps 1–3 can overlap once the spikes are done. Gap 4's spike can run in parallel with them.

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

## Phase 4: A desktop is owned by a daemon

**Goal.** Close computer A. On a clean computer B, connect to the host and attach to the same desktop, with its live processes, a running agent with a pending permission, an editor draft and a Git panel, with explicit ownership transfer and no command rerun.

**Decision (owner, 2026-10-22).** There is one kind of desktop. It is owned by one daemon. The local daemon is the cheapest case, and a WSL or SSH daemon is the same thing behind a different channel. A second computer connects to that daemon and attaches. Only dev and test desktops exist today, so there is **no migration**.

**What exists.** Processes, agent journals and transcripts already live on the daemon and survive. The arrangement (desktops, their order and layout, process rows, `desktop_attachments` such as editor drafts, widget bindings and agent links, and `detached_at`) lives only in the GUI's local `sessions.db` through `LayoutService`. That is why a second computer can adopt individual sessions but cannot learn which desktop they belonged to. `BeagleTerm.SessionServer` already references `BeagleTerm.Services`, so `LayoutService` and `SessionStore` can run inside the daemon on a daemon-owned database. Ownership transfer already exists per resource (`sm.attach` with `force`, `sm.displaced`, `AttachTakeover`).

**Model**
- Each daemon holds its desktops: `desktop.list / create / rename / reorder / detach / reattach / shutdown / addProcess / recordAttachment / forgetAttachment / removeProcess / setForeground / updateProcess`. These are the operations `LayoutService` has today, exposed as RPCs. Every one needs a `DispatchOrdering` entry (a per-desktop chain for mutations; `desktop.list` unordered).
- The GUI backend's `LayoutHandler` becomes a relay to the owning daemon, addressed by connection key the way `SmHandler` is. A GUI shows the desktops of every daemon it is connected to, grouped by host.
- Per-GUI state stays in the GUI: which desktop is the active tab, window size, dock width. (`LayoutService` already treats the active desktop as per process.)
- A panel in a desktop points at its host by URI (`sourceKind`/`sourceUri`), never by a connection-profile id, which is minted per install. The daemon-owned model must never store one.
- The process rows already carry `daemon_process_id` and `daemon_instance_id`. With the desktop on the same daemon that owns the process, restore stops being cross-host verification in the common case. `SessionReconciler` keeps ruling for panels that point at another host.
- Two computers attached to one desktop is the situation of two GUIs on one daemon. Live sessions follow `AttachTakeover` (a live foreign holder is refused unless takeover is requested). Layout edits from two GUIs are serialised by the desktop's ordering key; last write wins per field, as today.
- If a host is unreachable, its desktops are unreachable. The UI shows the host as disconnected with its desktops greyed out and never removes them (never delete state on a failed or unverified restore).

**MVP: single-host desktops.** A desktop's panels are all on its owning host. The local daemon's desktop may still hold panels pointing at remote hosts, as today. A remote desktop holding panels on a third host comes after the MVP.

**Spike (1 day).** Before building:
1. Inspect `layout_json` and `payload_json` contents for machine-specific values.
2. Confirm which `LayoutService` callers assume the GUI's database (`DesktopShutdown`, restore, reconciliation) and list what must move.
3. Confirm where a pending agent permission lives and that a second client can recover it (see the spike notes below).

**Work**
1. Daemon hosts `LayoutService` on a daemon-owned database, with the RPCs above, ordering entries, error scrubbing, bounds on counts and lengths, and unit tests (temp store only).
2. GUI backend relays `desktop:*` to the owning daemon; the local daemon is the default owner. Existing frontend message names stay; replies echo ids.
3. Frontend: list desktops per connected host; create a desktop on a chosen host; attach and detach; show a disconnected host.
4. E2E: create a desktop on the WSL distro and on the Docker SSH host, close the GUI page, open a fresh page (a different client), attach, and find the same arrangement with the live process; then the same with a second concurrent page for takeover.
5. Delete the unused prototype code: `WorkspaceSliceStore`, `WorkspaceRpcHandler`, `SliceMessageHandler`, `WorkspaceHome`, `WorkspaceHomeHandler`, the `workspace-home` store, `/workspace`, and their tests and specs.

**Done when.** From a clean computer B: connect to the host, see the desktop, attach, find the arrangement and live processes, transfer control explicitly, verify a pending permission and an editor draft, and confirm nothing was rerun. Also: a daemon restart between A and B shows the interruptions UI, not an empty desktop; an unreachable host leaves its desktops visible and greyed out; two computers attached at once follow the takeover rules.

**Risks.** Moving layout writes onto the daemon's dispatch path (ordering and latency). Old databases with null `daemon_instance_id` or `args_json` (they restore as unverified, as today). Mixed-version hosts: an older daemon has no desktop RPCs, so the UI must treat "absent" as "this host cannot own desktops yet".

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

### Phase 4: desktops on a daemon

- **The daemon has no layout or desktop RPC.** `TranscriptStore` says so deliberately. The arrangement is GUI-only (`sessions.db`, migrations v1-v11, `LayoutService`).
- **Machine-specific columns:** `connection_profile_id` (per-install GUIDs), `identity_files`, local-path `source_uri`/`cwd`/`command`, and runtime handles (`pid`, `daemon_process_id`, `session_key`, `daemon_instance_id`). Portable: desktop name and order, UI preferences. `layout_json` and `payload_json` contents were not inspected; check them before designing the daemon-side schema.
- **Pending permissions:** ACP (`pendingPermissionIds` on `acp.attached`) and Copilot (full prompts on `copilot.attached`) are recoverable from a live daemon, and lost on a daemon restart (recovered entries are read-only). `/claude` has no daemon-side representation: the GUI re-derives it from the replayed ring. An acceptance test that checks a pending permission must name which agent it uses.



1. **Where a desktop lives (Phase 4).** Decided 2026-10-22: in the daemon that owns it, local or remote, reached over that daemon's transport. A second computer attaches to the desktop. MVP: a desktop's panels are on its owning host.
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
  Finish stops the worker before removing the worktree. Task-scoped binding is enforced: `git.worktree.add {taskId}` records the root in the daemon (`TaskWorktreeRegistry`, persisted, unbound on remove) and any git request naming a `taskId` is refused unless its resolved root is that worktree (`GitWorktreeRpcTests`; the diff panel sends it). Tasks created before this have no binding and their diff is refused until recreated.
- **Gap 4 (a desktop is owned by a daemon)** — built (2026-10-23):
  - The daemon hosts `LayoutService` on its own `desktops.db` with `desktop.*` RPCs (`DesktopRpcHandler`, `DesktopRpcTests`).
  - The GUI backend relays `desktop:*` to the owning daemon (`DaemonDesktopBackend`); this computer's daemon is the default owner. `desktop:list` lists a host's desktops.
  - The sidebar lists connected hosts, creates a desktop on one, attaches it, and greys out unreachable or unsupported hosts without emptying them.
  - E2E `host-desktops.spec.ts` passes on the `beagle-e2e` WSL distro and the Docker SSH host: one page creates a desktop on the host and a second, separate page lists and attaches it. The local desktop specs (`desktops`, `desktop-persistence`) also pass with local desktops now stored by the daemon.
  - The rejected prototype (slice store, workspace home, `/workspace`) is deleted with its tests and specs.
  - The same spec also shows an attached host desktop finding its live shell (same transcript, same cwd) on both hosts, and takeover: two pages run commands in one shell at once.
  - A starvation bug found by the first full run is fixed (`3cd8638`): `desktop:list` ran on the single layout queue with no time limit and the sidebar re-requested it in a loop, so an unreachable host left pages on "Loading desktops". It now runs off the queue with an 8s budget, refreshes dedupe per host, and the effect no longer re-triggers itself.
  - **Full E2E suite (run 20261023-173753, commit 3cd8638, 12 batches, about 28 minutes):** every batch finished. Failures, each since traced rather than put down to load: `sidebar-interactions` indicators (a `session-lifecycle` test left a daemon-owned desktop with a cancelled command, which the next reload restored as an error dot; that test now ends its desktop), `tasks` /task Finish (on Windows a running worker makes `git worktree remove` fail after git has dropped the registration, so retries cannot succeed; Finish now stops the worker and lets it exit before the first removal, `d8186dc`), and `attach-session-adopt` (pre-existing since 2026-10-20, order-sensitive, not explained). `slash-commands-remote` `/edit save` closed the editor before the save landed (a disabled Save is also true during a conflict); it now waits for the clean buffer, as its WSL sibling already did.
  - `attach-session-adopt`, the long-standing batch-1 failure, was a test bug: the attach dialog lists every connected host, and after `acp-ssh` an SSH host (`127.0.0.1`) was listed ahead of the distro, so the test's `.first()` picked a host with no sessions. It now picks the distro by name, and its failure message lists the connections offered. Reproduced with batch 1's spec order, then passing.
  - **Final full E2E suite (run 20261023-214432, commit 8dd0de1, clean tree, 11 batches of 86 specs, about 30 minutes): clean, 428 passed, 0 failed in every batch.** An earlier run on the preceding tree (20261023-211047) failed only `attach-session-adopt`, fixed above. Three specs (`workspace-command`, `workspace-home-ssh`, `workspace-home-wsl`) tested the deleted prototype and are removed.

### Verification of takeover and `/claude` (2026-10-22)

Checked against existing tests rather than assumed:
- **Takeover from another computer:** `process.attach` already carries `AttachTakeover`. A live foreign holder is refused (`Attach_DoesNotStealAProcessFromAHealthyClient`) unless the caller asks to take over, and the refusal surfaces as a `held-elsewhere` interruption. `AttachTakeoverTests` + `ManagedProcessReattachTests`: 44 passed. Takeover is per resource.
- **`/claude` pending permission on a second client:** the daemon replays a pipes process's whole transcript from the top to any attaching client (`PipesAttach_ReplaysTheWholeTranscript_NotJustWhatArrivedWhileDetached`, `PipesAttach_ReplaysFromTheTop_EvenForTheClientAlreadyAttached`), and `ClaudeChat` raises an unsettled replayed prompt once the burst is quiet and never auto-answers (`ClaudeChat reattach replay`, 30 passed). Both halves are tested; a live two-machine run is not.
