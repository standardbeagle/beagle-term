# BeagleTerm production readiness review

Date: 2026-10-18  
Source revision: `21ca8d4`  
Scope: production blockers, the existing 66 session stories, and complete user journeys for a terminal with persistent local and remote work.

> **Status, 2026-10-22: historical.** The fixes for B01–B10 are in HEAD. The release assessment below describes revision `21ca8d4`, not the current one. For current status, see the [2026-10-19 review](production-blockers-2026-10-19.md). The installation-guide finding is also resolved: the guide now describes only what exists.

**Release assessment: do not sign off for general production use yet.** This review identifies eight P1 blockers and two P2 defects. The project has substantial working behavior and test coverage, but several current paths violate the two promises users most need to trust: work remains where they left it, and actions affect the host and files they intended. Copilot also approves tool permissions without a user decision.

The companion [production user journeys](plans/2026-10-18-production-user-journeys.md) extends the existing story set with installation, authorization, handoff, recovery, file safety, operations, and exit criteria. A coverage anchor means a test or implementation exists; it does not mean the entire journey is accepted.

## Confirmed blockers

P1 means resolve before a general release of the affected feature. P2 means a significant defect or incomplete user-facing contract. “Reproduced” below names what was exercised; it does not imply a native desktop reproduction.

| ID | Priority | Finding | Evidence level | Affected journey |
| --- | --- | --- | --- | --- |
| B01 | P1 | Copilot automatically approves every tool permission request | Production callback reproduced; both paths source confirmed | Start an agent and control what it may do |
| B02 | P1 | An idle detached PowerShell session is destroyed after ten minutes | Production sweep reproduced in an isolated host with an aged timestamp | Close the client, return later, retain shell state |
| B03 | P1 | An editor save can target a different file after cwd changes | Live GUI API and daemon reproduction | Open a relative path, keep a draft, reconnect and save |
| B04 | P1 | A stale editor save silently overwrites another actor's changes | Live GUI API and daemon reproduction | Edit while an agent or external editor changes the file |
| B05 | P1 | Saved SSH profiles lose authentication settings before connecting | Live profile payload reproduction and source trace | Connect with a custom key or a required auth policy |
| B06 | P1 for advertised Docker profiles | The saved Docker connection flow selects an unsupported session-manager transport | Live profile and connect reproduction | Detect or save a container, then connect |
| B07 | P1 | Attaching a discovered PowerShell session rebinds the tab to a fresh runspace | Frontend adoption/rebind probe plus daemon identity source | Return from another client and resume the selected shell |
| B08 | P2 | Profile operations report success before acknowledgment and hide failures | Source confirmed; alias-only request rejection reproduced | Save, correct, test, and retry a connection profile |
| B09 | P2 | The editor decodes UTF-16 as UTF-8 and offers a destructive save | Live file-read reproduction and write-path trace | Edit existing Windows scripts without changing their encoding |
| B10 | P1 | Environment state differs between panel and shell, and shell assignments leak across sessions | Isolated production-manager reproduction | Configure independent shell/tool/account environments |

### B01 Copilot bypasses tool authorization

`CopilotRpcHandler.HandleCreate` installs an `OnPermission` callback that returns `Approved` for every request. Both new conversations and resumed conversations use it. The GUI-side fallback does the same. The callback does not inspect the requested action, consult a policy, or ask the user. Copilot's ordinary question UI is a separate `OnUserInputRequest` path and does not provide tool authorization.

This gives an agent the daemon user's authority for permission-gated actions without an explicit choice to grant it. It is especially consequential on a remote production host. An isolated reflection probe invoked the compiled production callback with a `shell` permission request and received `approved`. No tool or destructive action was executed.

Sources: [daemon permission callback](../src/BeagleTerm.SessionServer/CopilotRpcHandler.cs#L169), [GUI fallback callback](../src/BeagleTerm/Copilot/CopilotService.cs#L96).

Required outcome: a safe default with visible, scoped permission decisions. An unrestricted mode must be a deliberate user choice. Pending decisions must survive detach and attach; historical replay must not approve them. Acceptance must exercise an actual SDK permission callback for approve, deny, cancel, disconnect, and resume, separately from conversational questions.

### B02 Idle shell state expires while the client is away

The daemon sweeps a detached session manager after ten minutes unless `HasLiveWork` is true. That predicate covers processes, executing or queued commands, stopping, and running jobs. Variables, functions, session environment, and an idle console are not live work under this definition. Disposing the manager disposes the runspace that contains them. The sweep runs every two minutes, so loss normally occurs on the first sweep after the ten-minute threshold.

The isolated probe created a real manager, set `AuditUserState` to a marker, registered its reattach key, detached it, advanced its recorded detach time to eleven minutes ago, and invoked the production sweep. Result:

```json
{"before":"valuable-unsaved-shell-state","hasLiveWork":false,"managerRemains":false,"after":"ObjectDisposedException"}
```

This is a contract failure even though the reap is intentional. The existing story explicitly says shell state survives a GUI restart. Returning after lunch must not quietly turn an existing session into a new one.

Sources: [TTL](../src/BeagleTerm.SessionServer/SessionServer.cs#L55), [sweep](../src/BeagleTerm.SessionServer/SessionServer.cs#L365), [live-work predicate](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L784), [original invariant](plans/2026-03-31-session-user-stories.md#architecture-invariant).

Required outcome: distinguish a user-owned detached shell from a disposable unclaimed manager. Retain user-owned runspaces until explicit shutdown, or expose an explicit retention contract and a truthful loss/restart state. Test a detached idle shell across a time interval longer than the retention threshold, then verify variables, functions, cwd, and environment on the same manager.

### B03 Relative editor paths are resolved again on save

The overlay stores the path as supplied. `FileEditor` sends that same path on read and write. The backend resolves relative paths against the owning session's current cwd independently on each operation; the read response does not return a pinned absolute identity. The editor also ignores the write response's resolved path.

Reproduction using disposable directories through the live GUI API:

1. Create `a/same.txt = a-original` and `b/same.txt = b-untouched`.
2. Read `same.txt` with the session in `a`.
3. Change that session's cwd to `b`.
4. Save the buffer originally opened from `a`, still addressed as `same.txt`.
5. The host reports success. `a/same.txt` remains unchanged; **`b/same.txt` contains the edited buffer**.

A restored relative draft has the same exposure when its session returns in a different directory. The existing foreground-switch regression protects the owner process, but does not pin the file within that owner's filesystem.

Sources: [overlay binding](../src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts#L405), [editor read and write](../src/BeagleTerm.Frontend/src/lib/components/FileEditor.svelte#L230), [independent cwd resolution](../src/BeagleTerm/App/Handlers/FileMessageHandler.cs#L88).

Required outcome: resolve the file identity on open and persist `(host, absolute path)` with the draft. Reconnect, foreground changes, cwd changes, and a daemon restart must not retarget it. A missing original target needs an explicit save-as choice.

### B04 File saves have no external-change protection

The file read returns content without a baseline version. A save supplies content without an expected version, and `file.write` atomically replaces the destination. Atomic replacement protects against a partial write; it does not protect a newer file from a stale buffer.

Reproduction: open `baseline`, change the disk file to `external-agent-work`, then save `stale-editor-buffer` through `file:write`. The write reports success and the agent's work is gone. This applies to absolute paths too, independently of B03.

Sources: [read response](../src/BeagleTerm.SessionServer/FileRpcHandler.cs#L203), [replacement](../src/BeagleTerm.SessionServer/FileRpcHandler.cs#L288), [save request](../src/BeagleTerm.Frontend/src/lib/components/FileEditor.svelte#L262).

Required outcome: carry a baseline version and make conflict detection plus replacement atomic with respect to competing writes. On conflict, preserve the draft and offer reload, compare/merge, save-as, or an explicit overwrite. Cover two editors, an agent write, deletion, and changes while disconnected. A watcher notification alone is insufficient.

### B05 SSH profile settings do not reach the connection

The profile factory constructs `AuthMethod` and `IdentityFiles`, but `ProfileMessageHandler` reduces that object to its URI. Its `profile:connecting` reply carries the URI and profile id. The frontend then creates a session using only kind, URI, cwd, and a new session key. `SmConnectHandler` reparses the URI and never receives or resolves the profile id. A URI has no representation for the chosen custom key or auth policy.

The live probe saved a key-file profile with a nondefault key path. The returned stored profile contained those settings. Its connect reply contained only `workspace://audit@audit.invalid:22` as the connection specification. Reparse defaults authentication back to the URI/config-derived settings. A system SSH config or default agent may make a host connect anyway, which masks the defect.

Imported alias provenance is also lost: the factory uses the profile's resolved hostname without preserving `SshConfigHost`. Alias-scoped options and credentials need explicit preservation and testing; a simple host/user/port test does not establish compatibility with a user's full OpenSSH configuration.

Sources: [profile factory](../src/BeagleTerm/Pty/Transport/TransportConfig.cs#L23), [URI reduction](../src/BeagleTerm/App/Handlers/ProfileMessageHandler.cs#L391), [frontend connect](../src/BeagleTerm.Frontend/src/lib/stores/session.svelte.ts#L216), [backend parse](../src/BeagleTerm/App/Handlers/SmConnectHandler.cs#L79).

Required outcome: connect and restore from a canonical profile/config identity that retains the selected policy. Prove a custom key outside the default search paths, password-only policy, imported aliases with a distinct `HostName`, and supported `Include`/`Match`/jump-host cases. Unsupported directives need a clear diagnosis before suggesting the host itself is unavailable.

### B06 Saved Docker profiles cannot connect through their UI path

The connection editor offers Docker and saves a container. `profile:connect` answers with `docker://<container>`. The common profile subscriber passes it to `createSessionManager`. `SmConnectHandler` deliberately rejects Docker because it has no session-server bridge manager. This refusal occurs before Docker is contacted; a running container does not fix it. The profile subscriber's catch writes only to the console.

The live probe observed exactly that sequence and refusal. Raw `/docker` is a separate PTY path; its existence does not complete the saved-profile journey.

Sources: [profile subscriber](../src/BeagleTerm.Frontend/src/lib/stores/session.svelte.ts#L227), [unsupported transport refusal](../src/BeagleTerm/App/Handlers/SmConnectHandler.cs#L90).

Required outcome: either route saved container profiles through a supported PTY flow with accurate capability limits, implement the container session-server path, or remove the unsupported choice from the release UI. A declined/failed connect needs a visible result and retry.

### B07 Selecting a remote shell does not retain its runspace identity

`connection:attach` for a PowerShell session verifies the selected id and replies with that id. `adoptAttachedSession` then creates a new frontend process without a `sessionManagerId` or the original session's stable key, and explicitly calls `rebindProcess`. `connectProcess` connects under the new process id. The daemon indexes by key, so that connect creates a new runspace rather than adopting the selected one.

Consequently, “attach” can produce a usable terminal while failing the user's reason for attaching: the selected shell's variables, functions, and execution context. It also prevents treating the current attach dialog as proof of complete cross-client handoff. The current unit test checks adoption before the asynchronous rebind settles; it does not verify the original shell's state after the next command.

A temporary frontend probe exercised the actual adoption and rebind store code with mocked daemon replies: selecting `original-existing-runspace` issued a connect keyed by a newly generated process id, then bound the process to `new-runspace`. This verifies the frontend transition, not a second-machine browser journey; the daemon's key contract establishes why that new connect does not adopt the original manager.

Sources: [backend attach](../src/BeagleTerm/App/Handlers/ConnectionHandler.cs#L345), [frontend adoption](../src/BeagleTerm.Frontend/src/lib/stores/process-session.ts#L273), [rebind key selection](../src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts#L606), [key identity](../src/BeagleTerm.SessionServer/SessionManagerRegistry.cs#L62), [current test](../src/BeagleTerm.Frontend/src/lib/stores/process-session.test.ts#L130).

Required outcome: adopt the existing manager through an explicit attach operation, preserve its canonical identity, and honor the current holder. End-to-end acceptance must set a marker in a remote shell, leave it, discover it from another client, attach it, and read the same marker before and after a reload. “A prompt is usable” is not sufficient.

### B08 Profile feedback claims more than the operation proves

`handleSave` starts an asynchronous store operation without awaiting it, clears `formDirty`, and immediately displays `Saved`. The store logs failure and returns no success/failure result. Failed profile connection attempts likewise only reach `console.error` in the profile subscriber. `handleTestConnection` performs local field validation and displays `Configuration valid`; it does not test reachability or authentication.

One concrete failure is the SSH Config Host field. Frontend validation accepts an alias in place of Hostname, but backend deserialization omits `SshConfigHost` and service validation rejects the missing hostname. The live probe received `Hostname is required for SSH profiles`. The component still takes its immediate “Saved” branch.

Sources: [save and test](../src/BeagleTerm.Frontend/src/lib/components/ConnectionEditor.svelte#L160), [store error handling](../src/BeagleTerm.Frontend/src/lib/stores/session.svelte.ts#L63), [deserialization](../src/BeagleTerm/App/Handlers/ProfileMessageHandler.cs#L355).

Required outcome: explicit pending/success/failure results; retain dirty fields on refusal; display the error in the form or a persistent notification; make the alias field's contract agree across UI and backend. Rename validation or perform an actual bounded test. Test storage errors, validation errors, cancellation, and unreachable hosts.

### B09 Unsupported encodings are editable as corrupted text

`file.read` always decodes its byte buffer with UTF-8. Text saves always encode UTF-8. A UTF-16LE script with a BOM was returned with two replacement characters and a NUL after each source character. The editor has neither an encoding indicator nor a refusal for this content, so saving damages the file's representation.

Sources: [decode](../src/BeagleTerm.SessionServer/FileRpcHandler.cs#L460), [encode](../src/BeagleTerm.SessionServer/FileRpcHandler.cs#L258).

Required outcome: preserve a supported encoding and newline convention, or clearly refuse unsupported input before it becomes an editable buffer. Cover UTF-8, BOMs, UTF-16LE/BE, non-ASCII text, CRLF/LF, and arbitrary binary input.

### B10 Environment isolation covers the panel overlay but not shell execution

`SessionManagerInstance.SetEnvironmentVariable` writes a per-manager overlay. The environment panel reads that overlay and PTY spawn layers it over the inherited environment. Rich PowerShell execution does not apply the overlay: its ordinary `Env:` provider still reads/writes the daemon process's environment. Each manager has its own command gate, but those gates do not isolate the process-global environment.

An isolated probe created two real managers in one process. Setting `BEAGLE_AUDIT_PANEL_ONLY` through manager A's environment API made A's panel view show `panel-in-A`, while its underlying shell environment still had no value. Executing `$env:BEAGLE_AUDIT_SHELL_LEAK = 'shell-in-A'` in A then made B's environment read return `shell-in-A` too.

This violates ordinary independent-shell expectations. For example, an account/tool configuration changed in one pane can affect a command in another pane. This is an isolation/correctness defect within the same authenticated user's daemon, not a claim of a cross-user privilege boundary.

Sources: [overlay writes](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L568), [rich execution](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L340), [panel handler](../src/BeagleTerm/App/Handlers/EnvironmentHandler.cs#L130), [existing API-only isolation tests](../tests/BeagleTerm.Tests/SessionServer/SessionManagerInstanceTests.cs).

Required outcome: one per-session environment contract shared by panel operations, rich-shell reads/writes, completion/command resolution, and spawned processes. Test a panel write read by a command, a command write read by the panel, deletion, two concurrent managers with distinct values, and child process inheritance. Do not fix this by temporarily swapping the process environment under only a per-manager lock; other managers and asynchronous children can still race it.

## Release verification and remaining investigation

| Check | Current result |
| --- | --- |
| `tman gate` | 4,126 passed, 44 skipped, 0 failed |
| `tman check` | 0 errors, 0 warnings |
| `tman vitest` | 2,819 passed across 129 files |
| Focused excluded lifecycle suites | 44 passed, 1 live-provider test skipped |
| Targeted connection, profile, and prior-regression E2E | 24 passed, including WSL and SSH |
| ACP spec on a fresh backend | All 12 passed; the full-suite failure is sequence dependent |
| Live API probes | Reproduced B03, B04, B05 payload loss, B06, B08 alias rejection, and B09 |
| Isolated production sweep | Reproduced B02 using the real manager and sweep; aged the detach timestamp rather than waiting eleven minutes |
| Isolated permission callback | Production `shell` permission callback returned `approved` without a user decision (B01) |
| Frontend attach/rebind probe | Actual store path selected a fresh manager after adopting an existing session id (B07); daemon replies mocked |
| Isolated environment probe | Panel overlay absent from the rich shell; a shell assignment visible in a second manager (B10) |
| `tman verify-package` | Existing Windows package starts its daemon and executes PowerShell |
| Full supervised E2E | 458 passed, 1 failed, 24 skipped across all 10 batches; no infrastructure stop or void batch |

The inspected existing package reports `1.0.0+461e6c7b409f4d5ce8514c8f98b748234e036bd1`, which predates the reviewed source. Its successful smoke run is not verification of a newly published HEAD package or its native WebView UI.

The full E2E run exercises the available Windows/browser/WSL/Docker fixtures. It does not accept every real credential/provider configuration, physical laptop sleep/wake, clean-machine native installation, other supported operating systems, or a working-week soak. The selected integration tests do not constitute an exhaustive security/dependency audit.

The first batch of the full run repeated `acp.spec.ts > opens ACP chat panel with the ACP header`, also present in the previous clean `21ca8d4` run. Its page snapshot says “The session this agent was asked to run in is not connected” and disables the chat input. Eleven serial successors did not run. A subsequent `tman e2e1 tests/acp.spec.ts` against a fresh backend passed **all 12 tests**, including permissions, abort, cwd, close, and reload.

The failure is therefore sequence dependent, not a universal local ACP startup failure. Earlier specs call global `closeAllSessions` while a worker-scoped local page survives; for example, `acp-ssh.spec.ts` resets sessions in `beforeAll`, whereas `acp.spec.ts` later reuses `localPage` and only calls the UI cleanup helper. Fixture invalidation is the leading explanation, not yet a separately proven root cause. The full suite remains red until that sequence is corrected and verified. Do not count this as an additional confirmed production defect or treat its skipped successors as passing coverage.

Local evidence is retained under `test-results/production-audit/` (`probes.mjs`, `probes.json`, `InternalProbe.cs`, `idle-shell.json`, `copilot-permission.json`, `session-environment.json`, `attach-adoption.test.ts`) and `test-results/e2e/20261018-112519/`. These are gitignored; the findings above include the reproduction steps so they remain useful in another checkout. The temporary frontend test was removed from the source tree after the probe.

## Journey completeness and competitive implications

The [March session stories](plans/2026-03-31-session-user-stories.md) contain 66 stories and 507 unchecked checklist entries. That does **not** mean the features are absent: implementation has moved substantially beyond the draft. It means the document is not an acceptance ledger. Some flows name removed APIs, and its Claude story describes `ai.*` while the actual chat uses a pipes `process.spawn` path. The desktop PRD also calls tiling out of scope despite the current canvas implementation.

The release catalog must be reconciled with current behavior, with evidence attached per journey. The companion catalog preserves all 22 existing areas and adds 31 end-to-end stories, including the newer Git, database, API, structured-output, and port-forwarding surfaces. Particular gaps are:

- **Fresh installation to useful work.** The installation guide advertises MSI/DMG/AppImage steps and a GUI `--version` result that the checked-in release scripts and GUI argument handler do not implement as described. Publish a truthful platform/prerequisite matrix and test a native package on a clean machine.
- **A second client on an existing remote workspace.** Layout and editor drafts are persisted by the GUI-side `LayoutService` in its local store. Remote session discovery exists, but it does not synchronize that desktop metadata or discover all agent-chat attachments. B07 additionally breaks shell identity during manual adoption. Decide which handoff experience is promised and implement it end to end.
- **Agents started as ordinary terminal programs.** Rich Claude/ACP/Copilot chats have semantic activity and attention. A raw PTY CLI is not given equivalent agent-specific blocked/ready detection by the inspected dock path. Do not equate “can run Codex” with “knows Codex needs an answer.”
- **Long absences and maintenance.** Overnight detach, a completed job while away, daemon replacement, host reboot, transcript expiry, and an interrupted update need distinct truthful outcomes. Never imply a transcript is a surviving process or rerun a potentially destructive command automatically.
- **Concurrent actors and operations.** Concurrent editors/agents, permission decisions while detached, agent worktree isolation, backup/migration, privacy/retention controls, native close behavior, and prolonged multi-host resource use need explicit acceptance.

Herdr's published experience combines persistent terminals, machine switching, server-owned workspace state, agent attention, and automation. Its own documentation distinguishes a surviving process from restart recovery and warns that replacing a server stops pane processes. Those are useful comparison contracts, not evidence that every competitor scenario is flawless. Sources: [connecting machines](https://herdr.dev/docs/connecting-machines/), [session state and restore](https://herdr.dev/docs/session-state/), [agent status](https://herdr.dev/docs/agents/).

BeagleTerm's opportunity is a persistent workspace that combines shell output, structured objects, files, Git, databases, ports, and agents across hosts. The launch work should make the transitions between those surfaces trustworthy before adding more surfaces.

## Remediation order and signoff

1. Close B01, the state/file-loss paths B02–B04, and environment isolation B10. Add acceptance that proves preservation, isolation, and denial, not just successful replies.
2. Close B05–B08 so profiles and remote handoff deliver the host, credentials, and session selected by the user.
3. Resolve B09 and the repeated ACP E2E failure; confirm serial successors actually execute.
4. Accept the new journey catalog against the chosen release scope, with honest unsupported-platform and unsupported-transport outcomes.
5. Publish a fresh HEAD package, exercise native installation/launch/local/WSL/SSH/agent/preview/plugin/close/relaunch, and run a long-lived multi-host soak without resetting the backend between ordinary user operations.

No application fixes, commits, external issues, or production deployments were performed by this review.
