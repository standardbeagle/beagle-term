# BeagleTerm production blockers and remote workspace review

Date: 2026-10-19  
Source revision: `cc8867ff5fc6db266fc968e8d1df9bd78ddfd75d`

> **Status, 2026-10-22 (HEAD after `93944a0`): N01–N06 are fixed** in `7e835cd`.
> `tman gate` passes (4,283 passed, 0 failed, 44 skipped). The defect descriptions below describe the audited revision, not the current one.
>
> | ID | Resolution |
> | --- | --- |
> | N01 | `SetCurrentDirectory` uses `-LiteralPath` and returns the failure; `ExecuteAsync` refuses the command with `CwdSyncException`; `sm.connect` returns a warning |
> | N02 | `SshConfigReader` follows `Include`, so an included `ProxyJump` applies |
> | N03 | `sm.connect` applies the `sm.attach` ownership guard; the displaced holder receives `sm.displaced` |
> | N04 | The installer passes `--only-pids` and re-checks process identity before killing |
> | N05 | `FindReuseConflict` raises `ConnectionPolicyConflictException` instead of reusing a connection made under another authentication policy |
> | N06 | A bare native command absent from the pane's PATH fails lookup |
>
> Transcript persistence is now visible: the daemon `health` reply carries `persistence { enabled, droppedWrites }`.
> `docs/getting-started/installation.md` no longer advertises MSI/DMG/AppImage or `--version`, and states the supported platforms.
>
> **Still open (acceptance, not code):** a full E2E pass at HEAD; the bastion, two-client and two-install-root scenarios in each finding's "Required outcome"; a clean-machine install; physical sleep/VPN transitions; a working-week soak; and the product gaps in the second half of this document (second-computer workspace recovery, ordinary agent-terminal attention, headless control, task-isolated worktrees).

**Hold general production release of the affected execution, SSH, handoff, and Windows update paths.** This review identifies four P1 defects and two P2 defects in the current source. Five were reproduced with production classes in disposable diagnostic probes; the installer finding is established by tracing its shutdown command through daemon discovery. No real installation, user SSH configuration, or working daemon was changed to reproduce a finding.

The larger competitive blocker is workspace authority. BeagleTerm persists substantial remote work, but the complete workspace still depends on the originating computer. A product promising that users can leave work running and return from another computer needs server-owned workspace discovery, reliable ownership transfer, and attention across ordinary agent terminals.

The review maps the [66 original session stories](plans/2026-03-31-session-user-stories.md) and [31 additional production stories](plans/2026-10-18-production-user-journeys.md) to implementation, tests, and release risks. This is coverage of the documented journeys, not certification that all 97 stories passed end-to-end acceptance. The October 18 reviews describe older revisions: fixes for B01–B10 and R1–R5 are present in HEAD. The findings below distinguish remaining failures from those historical reports.

## Current defects

P1 means fix before general release of the affected feature. P2 means a significant correctness or policy defect; its severity can increase when a supported workflow relies on that behavior.

| ID | Priority | User-visible failure | Evidence |
| --- | --- | --- | --- |
| N01 | P1 | A failed directory change is swallowed and the next command writes in the old directory | Production session manager and execution engine reproduced; valid bracketed directory and missing-directory cases |
| N02 | P1 | An alias whose jump host comes from an Include contacts the target directly | OpenSSH configuration evaluation compared with the production SSH builder and two loopback listeners |
| N03 | P1 for multiple clients and handoff | Reconnect takes control of a live shell without the takeover decision required by Attach | Production RPC handler, registry, two clients, and real runspace reproduced |
| N04 | P1 | Updating one installation can stop unrelated local instances and their work | Installer command and daemon-discovery source trace; destructive execution deliberately avoided |
| N05 | P2 | A newly selected authentication policy reuses the earlier policy's live connection | Production connection-manager cache reproduced with a simulated transport |
| N06 | P2 | A native command absent from the pane's PATH still runs from the daemon's PATH | Production environment binder and real native child reproduced on Windows |

### N01 Directory failures do not stop or warn the command

**Story:** I change or restore the directory for a command; it must affect the directory I intended, or explain the failure before performing the operation.

`PowerShellExecutionEngine.SetCurrentDirectory` invokes `Set-Location -Path`, ignores PowerShell error records, and catches exceptions without reporting them. `SessionManagerInstance.ExecuteAsync(syncCwd: ...)` then executes the command. A failed directory change therefore looks successful to its caller.

The probe established a disposable directory as the actual cwd, requested a missing child directory, and executed `Set-Content` with a relative filename. The file appeared in the old directory and the command's error callback received nothing. A second case created a real directory named `[project]`: using `-Path` interprets its brackets as wildcard syntax, and `SyncCwdFromClient` silently left the session in its old directory.

```text
existingLiteralCwd=<temp>/[project]; actualCwdAfterSync=<temp>
requestedCwd=<temp>/missing-project; actualCwd=<temp>
errors=; markerInOldDirectory=True
```

The connect handler's catch cannot repair an error that the execution engine swallowed. Its separate missing-directory `warning` also needs a visible consumer: the frontend session-manager store returns that field, but the production connect callers do not use it. Restore currently supplies `undefined` for requested cwd, so preserving a live runspace must also be distinguished from constructing a new shell after daemon loss.

Sources: [directory change](../src/BeagleTerm.Core/PowerShell/PowerShellExecutionEngine.cs#L241), [execution after sync](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L394), [initial directory handling](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L277), [restore connect](../src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts#L623), [warning returned to callers](../src/BeagleTerm.Frontend/src/lib/stores/session-manager.svelte.ts#L191).

Required outcome: use literal directory identity, inspect error records, and return an explicit failed-sync result. Reject execution or require a visible choice of fallback; never silently run a relative write after failed synchronization. Preserve the expected cwd during restore and report whether a shell is reattached or newly constructed. Cover missing, inaccessible, bracketed, renamed, and deleted directories on local and remote hosts. This directly affects US-15.1a, US-15.7, US-24.3, and US-25.8.

### N02 Included SSH route settings are lost after alias resolution

**Story:** My SSH configuration requires a bastion. Connecting through BeagleTerm must follow that route.

The previous R2 fix carries a ProxyJump found directly in a parsed Host block. The lightweight config reader does not expand Include. When HostName is resolved from the main file, the SSH client is handed that resolved address; the original alias's Host block no longer matches during the library's config evaluation. A ProxyJump supplied by an Include inside that block is consequently lost.

The disposable configuration was equivalent to:

```sshconfig
Host audit-target
  HostName 127.0.0.1
  Port <target-listener>
  User audit
  Include "<temporary-route-file>"
Host audit-jump
  HostName 127.0.0.1
  Port <jump-listener>
  User audit
```

The included file contained `ProxyJump audit-jump`. `ssh -G -F <config> audit-target` reported that jump. BeagleTerm parsed `ProxyJump=null`; the production builder connected to the target listener and never contacted the jump listener. This proves route selection, not an authenticated bastion session.

Sources: [single-file alias reader](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L484), [directives carried from matching blocks](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L557), [SSH client construction](../src/BeagleTerm/Pty/Transport/SshPtyTransport.cs#L495), [ProxyJump override](../src/BeagleTerm/Pty/Transport/SshPtyTransport.cs#L653).

Required outcome: evaluate the connection's effective configuration once without losing alias context, including supported Include and Match semantics and each hop's identity settings. If a configuration cannot be honored, refuse with a useful diagnosis. Acceptance needs a target unreachable without its bastion, included route files, custom hop credentials, encrypted keys, and profile reconnect/restore. Direct-Host ProxyJump tests alone do not cover this failure. Affected: US-3, US-7, US-14.2, US-16, US-23.2–23.3, and US-27.1.

### N03 Reconnect bypasses the live holder decision

**Story:** Another client may discover my running shell, but it must explicitly take control before displacing me.

`sm.attach` checks the live holder and requires `force` naming that holder. `sm.connect` finds the manager by its stable key and calls `HandOver` without the equivalent decision. The frontend uses this connect path for restore and rebind.

In the probe, client A connected under a stable pane key and remained attached. Client B's `sm.attach` was refused with A's holder id. B then called `sm.connect` with the same key and no force: the same manager was returned and its owner changed to B. A page restore or reconnect can therefore reclaim a shell another window has deliberately adopted.

Sources: [unconditional connect handover](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L177), [guarded attach](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L803), [owner replacement](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L738), [frontend rebind](../src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts#L623).

Required outcome: distinguish recovery by the same logical client from takeover by a different client. Preserve recovery when an old network connection has not faulted yet, while requiring a current-holder decision for an unrelated live client. Include a displacement notification and prevent competing reconnect loops from repeatedly stealing control. Test two simultaneous clients, an old client's delayed cleanup, explicit takeover, stale takeover approval, and reload after takeover. This is a same-user ownership/concurrency defect, not a cross-user authentication bypass. Affected: US-2.3, US-17, US-21, US-24.2, and US-29.1.

### N04 Installation shutdown reaches beyond the installation being updated

**Story:** Updating my installed app must not stop work running in an unrelated development, test, or separately installed instance.

The installer first filters processes to those using its application directory. Once it finds a matching daemon, however, it invokes `dotnet <installed-server.dll> --stop-local --all-instances`. `LocalServerDiscovery.StopAll(true)` enumerates sibling runtime namespaces and stops every live daemon it can reach; it has no application-directory filter. The initial process filter does not constrain this later scan. The installer also discards the stop command's output.

Consequently, when the installed app's persistent local daemon is present, the update can stop a dev or other instance running entirely different binaries. Graceful shutdown saves durable records but still ends live processes and runspaces. Transactional staging fixed the previous file-replacement defect; it does not make this shutdown scope correct.

Sources: [installer shutdown](../scripts/install-windows.ps1#L117), [cross-namespace stop](../src/BeagleTerm.Core/Utilities/LocalServerDiscovery.cs#L200), [namespace enumeration](../src/BeagleTerm.Core/Utilities/LocalServerDiscovery.cs#L232), [shutdown semantics](../src/BeagleTerm.SessionServer/Program.cs#L363).

Required outcome: stop only the verified processes holding the installation being replaced, with process identity checked again before termination. Surface the scope and consequence for running work. Test two different binary roots and multiple instances within one root: replacing root A must leave root B and its marker process alive. Keep the existing staging and rollback tests. This finding is source-confirmed; no working daemon was stopped during the audit. Affected: US-14.1, US-24.4, US-27.2, and US-28.2.

### N05 The connection cache ignores authentication policy changes

**Story:** Selecting a password-only or custom-key profile must either use that policy or explain that an existing authenticated connection is being reused.

The connection key consists of user, alias/hostname, and port. Authentication method and identity files do not participate. `GetOrCreateAsync` returns the usable cached connection before inspecting the new configuration.

The probe connected a key-file configuration and then a password-only configuration for the same user and destination. Both returned the same connection; only one bootstrap ran, and the second request's actual connection still held the key-file configuration. The transport was simulated; the cache and config types were production implementations.

Sources: [cache identity](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L413), [cached connection return](../src/BeagleTerm/Pty/Transport/RemoteConnectionManagerBase.cs#L657), [profile policy](../src/BeagleTerm/Pty/Transport/TransportConfig.cs#L38).

Required outcome: define which settings allow safe reuse. A distinct authentication policy needs a distinct transport or an explicit reuse contract; changing a profile must not silently retain old credentials on reconnect. Test authenticated connections, profile edits, custom keys, password-only selection, and different authorized-key restrictions. This is separate from the fixed R1 collision between different SSH destinations. Affected: US-7, US-14.2, and US-23.2–23.3.

### N06 Removing a tool from PATH does not remove it from command lookup

**Story:** A pane's environment selects its own toolchain. A bare native command absent from that PATH must fail lookup.

The environment binder starts from PowerShell's application lookup against the daemon's environment. It substitutes a session executable when `ResolveExecutable` finds one, but retains the daemon-resolved executable when the session search returns null.

The Windows probe set a pane's PATH to an empty disposable directory. The session resolver correctly returned no `whoami.exe`. Executing that bare command through a Beagle job nevertheless ran the system executable and returned the account name without errors. Directories explicitly present in a command remain a separate, legitimate way to name an executable.

Source: [lookup rebinding](../src/BeagleTerm.Core/PowerShell/SessionEnvironmentCommandBinder.cs#L125).

Required outcome: when a bare application's lookup uses an overridden search path, absence must remain absence. Preserve PowerShell aliases, functions, cmdlets, and explicit executable paths. Cover removing PATH, replacing PATH, removing one tool directory, and selecting different tool versions in simultaneous panes. This is a toolchain correctness issue; PATH is not a security sandbox. Affected: US-11, US-15.2, US-15.5, and US-25.8.

## Product gaps against the intended remote experience

These gaps block specific promises of a Herdr competitor. They do not mean that the existing same-client terminal workflows have no value. Herdr statements here describe its current published contracts, not an independent benchmark of its implementation.

| Promise | Current boundary | Acceptance that establishes the promise |
| --- | --- | --- |
| Continue an entire workspace from another computer | GUI `ServiceContainer` constructs `SessionStore` and `LayoutService`; the remote daemon owns processes/transcripts but not this complete desktop catalog | On A, create remote shell state, an agent with a pending permission, a draft, a Git panel, and a service. Close A. A clean B discovers and restores the same workspace, with explicit ownership transfer and no rerun of commands |
| Know which ordinary agent terminal needs attention | Rich agent chats share semantic activity handling. Ordinary process cards supply `blockedOnUser: false` and have no output timestamp for stall detection | Run supported CLIs in local/WSL/SSH PTYs, hide the panes, and create a permission prompt. The fleet view identifies the exact waiting action, host, and task; uncertain detection remains unknown |
| Operate work without the GUI | The public control socket is constructed and wired by the GUI backend; daemon RPCs do not yet establish an equivalent public workspace automation contract | With the GUI closed, authenticated host-addressed CLI calls discover work, inspect output, prompt an agent, wait for its particular operation, and cancel it without depending on GUI selection |
| Run parallel agents safely in one repository | Git and worktree operations exist, but a persistent task-to-host/repository/worktree/branch binding is not established by those widgets alone | Two tasks use explicit isolated worktrees; review identifies each task's diff and cleanup affects only that task. A shared checkout is an explicit choice |

Local evidence: [GUI service ownership](../src/BeagleTerm/App/ServiceContainer.cs#L40), [layout service](../src/BeagleTerm.Services/Layout/LayoutService.cs#L17), [database location](../src/BeagleTerm.Core/Utilities/BeagleTermPaths.cs#L87), [ordinary process state](../src/BeagleTerm.Frontend/src/lib/components/DockCard.svelte#L65), [control socket startup](../src/BeagleTerm/App/MessageRouter.cs#L85), [GUI control handlers](../src/BeagleTerm/App/ControlSocketHandler.cs#L39).

Herdr documents remote workspace selection with independent reconnects and host-addressed CLI operations, supported agent state detection/reporting, and server-owned event-driven waits. These are relevant competitive baseline behaviors. [Connecting machines](https://herdr.dev/docs/connecting-machines/), [Agents](https://herdr.dev/docs/agents/), [Socket API](https://herdr.dev/docs/socket-api/).

BeagleTerm's opportunity is to make a recoverable task workspace span terminals, structured output, agents, files, Git review, and services. Its home view should answer: **what is running, where it runs, what needs me, and what changed while I was away**. That depends on durable resource identity and shared authority, beyond arranging more terminal panes.

Do not conflate process survival with restart recovery. Herdr explicitly distinguishes detach, server restart, provider-session resume, and experimental live handoff. BeagleTerm should retain the same honesty: shell variables and arbitrary processes cannot survive a daemon or host restart merely because a transcript and layout return. [Herdr persistence contracts](https://herdr.dev/docs/session-state/).

## Story coverage and release implications

The existing March catalog contains historical API descriptions and unchecked criteria. The October production catalog is a stronger acceptance framework. The table below covers every original story group and every added group; an implementation/test anchor is not a completed release acceptance row.

| Story group | Implementation or test evidence | Current release implication |
| --- | --- | --- |
| US-1 local PowerShell | session lifecycle, execution, cancel, completion | N01 and N06 affect ordinary shell correctness |
| US-2 local PTYs | PTY contract, replay, detach/reattach suites | N03 affects multi-client ownership; retain native signal/TUI acceptance |
| US-3 SSH | SSH config, connection, PTY, deployment suites | N02; N05 for profile policy |
| US-4 WSL | bootstrap, PTY and slash-command suites | Cold install, host shutdown, and physical laptop transitions remain acceptance work |
| US-5 agent chats | ACP/Copilot/Claude lifecycle, permissions, recovery | Permission fixes have tests; real-provider and native-package journeys need separate evidence |
| US-6 desktop layout | persistence, lifecycle, restore, draft bindings | Same-client restoration is implemented; whole-workspace portability is incomplete |
| US-7 profiles/history | profile CRUD and profile-to-config tests | N02 and N05 remain beyond the tested direct-Host policy paths |
| US-8 background execution | job/environment and background suites | Recent job isolation fix is present; N06 affects tool lookup |
| US-9 file viewing/editing | file edit safety, codec, version/conflict tests | Earlier path/conflict/encoding fixes are present; native preview boundary remains a release gate |
| US-10 transfers | upload/download and staged tree placement | Validate actual native drop paths, cancellation, overwrite policy, binary integrity, and ambiguous disconnect outcomes |
| US-11 environment | session environment contract tests | N06; ordinary Start-Process inheritance was tested and worked |
| US-12 watches/notifications | watch rules and shared attention tests | Ordinary agent PTY attention and actual OS notifications need acceptance |
| US-13 plugins | handler/asset and packaged-resource tests | Native dynamic loading, disable/remove, and preview/plugin trust need package acceptance |
| US-14 isolation/auth | instance, ownership, authentication tests | N03/N04 affect ownership/isolation; N02/N05 affect SSH configuration/policy |
| US-15 cwd/environment/shell/history | shell and environment tests; explicit history test | N01 is the safety-story violation; N06 affects per-pane toolchains |
| US-16 remote shell defaults | shell resolver, SSH/WSL PTY tests | Verify effective SSH configuration rather than only direct hosts; N02 |
| US-17 sleep/reconnect | reconnect/cancel/timeout/recovery suites | N03; browser network tests do not certify physical sleep, VPN changes, or host reboot |
| US-18 tab state/visibility | per-desktop state, persistence and PTY switching | Require prolonged hidden-pane and input-latency acceptance |
| US-19 background lifecycle | journals, retention, jobs and process tests | Retention fixes are present; test long absence and bounded output together |
| US-20 overview/controls | sidebar, dock and process controls | Fleet attention must cover ordinary agents and identify host/task |
| US-21 process state machine | process state, ownership and shared-manager tests | N03; reconnect must distinguish recovery from displacement |
| US-22 terminal sizing | resize, xterm and PTY-switch tests | Native DPI, IME, Unicode, accessibility and multiple client sizes remain acceptance gates |
| US-23 install/configure/repair | package verifier, installer and profile policy tests | N02/N05; correct distribution/prerequisite documentation and clean-machine acceptance |
| US-24 absence/handoff/update | retention, attach and daemon-recovery tests | N01/N03/N04; clean second-client workspace recovery remains incomplete |
| US-25 files/Git/DB/API/shell | capability, file safety and environment suites | N01/N06; validate host/repository binding and concurrent modifications across complete journeys |
| US-26 authorize/setup/review agents | chat permissions, provider setup, Git review | Real providers, hidden pending decisions, remote prerequisites and task-linked review need acceptance |
| US-27 multi-host/close/ports | per-host reconnect, desktop shutdown and port-forward suites | N02/N04; isolate host failures and retain explicit tunnel ownership |
| US-28 diagnose/backup/accessibility/soak | diagnostics, transactional store, bounded queues | Native accessibility, migration/restore/rollback, persistence health and uninterrupted soak remain open |
| US-29 competitive workspace promises | session discovery/adoption, activity vocabulary and control socket | Workspace authority, ordinary CLI attention, headless control and task isolation gaps above |

## Release acceptance still needed

1. **Prove the packaged product on clean supported machines.** The existing Windows package passed the repository verifier, including starting its local server and running PowerShell. That does not establish that it was freshly published from this revision or that the Photino UI worked. The Windows publish path is framework-dependent and requires .NET 10; make runtime/WebView/native library prerequisites part of installation. Reconcile the guide's MSI/DMG/AppImage and GUI `--version` claims with the actual distribution and entry point. Explicitly scope remote OS, architecture, libc, SSH directives, and authentication support; ARM64 remote detection does not itself provide an ARM64 payload. [Publish contract](../scripts/publish-windows.ps1#L20), [installation guide](getting-started/installation.md), [remote payload scope](features/session-server-deployment.md).
2. **Prove long-lived operation without infrastructure resets.** Keep local/WSL/SSH shells, jobs, agents, transfers, watches and forwards alive through repeated client detach/reconnect and network churn. Measure managers, processes, handles, memory, queued bytes, hidden-pane CPU, disk growth and input latency. The batch runner's backend restarts are useful test isolation; they cannot prove a working-week session stays healthy.
3. **Make loss of persistence inspectable.** Transcript appends may be dropped under bounded-queue pressure, and append I/O failures are logged. `DroppedWrites` and persistence health are not exposed by the daemon health reply. Surface disabled/unhealthy persistence and loss/truncation where the recovery promise depends on it, with clear retention/export/forget behavior. This is an observability/acceptance gap, not a claim that every current transcript is lost. [Transcript queue](../src/BeagleTerm.SessionServer/TranscriptStore.cs#L420), [writer failures](../src/BeagleTerm.SessionServer/TranscriptStore.cs#L531), [health response](../src/BeagleTerm.SessionServer/SessionServer.cs#L1258).
4. **Exercise the actual failure contracts.** Include disk full, inaccessible/corrupt state, stale cwd, interrupted writes, a host dying during a mutating operation, permission prompts while detached, and update failure with live work. A timeout with an unknown outcome must not invite a blind resend of a deployment or other mutation.

## Verification and retained evidence

| Check in this audit | Result |
| --- | --- |
| Clean-HEAD tman gate | 4,277 passed, 45 skipped, 0 failed |
| tman check | 0 errors, 0 warnings |
| tman vitest | 2,902 passed across 131 files |
| Temporary diagnostic probes | 6 passed: five reproduced defects plus the successful Start-Process control |
| Focused existing regression suites plus probes | 100 passed, 0 skipped, 0 failed; 94 existing tests plus the six probes |
| tman verify-package | Existing Windows package passed; local session server started and executed PowerShell |

The initial gate attempt failed before tests because VBCSCompiler held an output file; the supervised retry passed. Probe development also produced harness compilation failures, an assertion that disproved the suspected Start-Process defect, and an OpenSSH refusal of the sandbox temp directory's inherited ACL. Restricting only the disposable included config allowed the route comparison to run. Those records remain in the append-only failure ledger and must not be counted as application regression failures.

Evidence is retained under `test-results/production-blockers-2026-10-19/`: the diagnostic source as `ProductionBlockerAuditProbes.cs.txt` and the final focused `verification.log` (run `20261019-174617-927f`). Diagnostic assertions check the observed behavior; they are not regression tests asserting the desired fix. To reproduce, temporarily copy the saved source into the test project and run `tman testf 'FullyQualifiedName~ProductionBlockerAuditProbes' --logger 'console;verbosity=detailed'`, then remove that temporary source. The final focused run also explicitly exercised the environment, job, SSH alias/profile, attach, retention, Copilot permission, editor safety, installer, and normally excluded history test. All 100 passed with no skips. The temporary test source is removed from the test project after verification. No production implementation is changed by this review.

The latest pre-existing targeted SSH/deployment E2E journal (`20261019-072908`) records 26 passed and one skipped, at `c0a2a99` with a dirty tree. It is historical evidence, not a full E2E pass at audited HEAD. Native UI behavior, real external providers, clean-machine installation, physical sleep/VPN transitions, and an uninterrupted soak were not certified here.

## Implementation order

Fix wrong-directory execution and effective SSH routing first. Scope installer shutdown to the binary root it owns. Establish logical client recovery and deliberate takeover before expanding multi-client handoff. Correct authentication-policy reuse and PATH lookup, preserving current working environment inheritance.

Then move complete remote workspace identity and recoverable bindings behind a durable server contract, and build fleet attention and headless operations over that same authority. Accept the product through the six decisive journeys: first remote workspace, leave and return, clean second-client handoff, hidden agent permission, isolated parallel tasks with review, and upgrade with work running. Attach a per-platform acceptance result to each before promising the complete remote workspace experience.
