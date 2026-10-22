# BeagleTerm production readiness followup

Date: 2026-10-18  
Source revision: `c0a2a9979f670ade99f225d4117882e30321f0b6`

> **Status, 2026-10-22: historical.** R1–R4 were fixed in commits after this review (`c316438`, `ad85302` and neighbours), and R5 is fixed: `ServerDeployment.IsDotNetCompatible` now takes the runtime list and requires major version 10 exactly. The residual SSH issue (an `Include`d ProxyJump) was N02 in the [2026-10-19 review](production-blockers-2026-10-19.md), which also carries the current status. The product gaps below remain open.

**Hold general production release of the affected remote, background-job, and upgrade paths.** Four defects remain reproducible after the earlier production fixes: distinct SSH destinations can share a connection, an alias can lose its jump host, background jobs bypass session environment isolation, and a failed Windows upgrade destroys the previous installation. A fifth deployment defect is established by source and the .NET runtime selection rules.

The strongest competitive opportunity is a persistent workspace that combines remote processes, structured output, agents, files, and services. Achieving it requires whole-workspace recovery from another computer. Process persistence already has substantial implementation and coverage; workspace portability remains incomplete.

This review covers the [66 original stories](plans/2026-03-31-session-user-stories.md) and the [expanded journey catalog](plans/2026-10-18-production-user-journeys.md). The existing [earlier review](production-readiness-review-2026-10-18.md) describes revision `21ca8d4`; its ten findings must not be treated as ten unchanged defects at this revision. Fix commits for B01–B10 are present. The results below distinguish current evidence from historical findings.

## Release findings

P1 means fix before general release of the affected path. Reproductions used disposable files, isolated managers, or loopback sockets. No actual production host, user SSH configuration, or installed application was modified.

| ID | Priority | User impact | Evidence |
| --- | --- | --- | --- |
| R1 | P1 | Selecting SSH destination B can reuse destination A's live connection | Production parser, config preprocessor, and manager cache reproduced; simulated transport |
| R2 | P1 | An SSH alias with ProxyJump connects directly to its target | Production SSH client builder reproduced against two loopback listeners |
| R3 | P1 | Background work runs with a different environment and can change other sessions' environment | Real session managers and real background job reproduced |
| R4 | P1 | A failed Windows upgrade leaves the old application removed and the replacement incomplete | Actual installer reproduced under a disposable USERPROFILE |
| R5 | P1 when claiming automatic deployment on newer SDK hosts | A newer SDK is mistaken for the runtime required by the daemon | Source confirmed and checked against Microsoft runtime documentation; newer-only host not exercised |

### R1 Distinct SSH destinations share a cache key

**Story:** I have two SSH aliases that resolve to the same address but use different SSH ports. Opening the second must reach its own server.

The initial parser reads Host blocks but does not resolve Match or Include. A port found only by the later SSH config evaluation remains the placeholder 22. `WorkspaceTransportConfig.ConnectionKey` combines the parsed username, hostname, and that placeholder, omitting alias provenance. `RemoteConnectionManagerBase.GetOrCreateAsync` returns a usable cached connection immediately for that key, without evaluating the second destination.

The reproduction config was:

```sshconfig
Host alpha beta
  HostName 127.0.0.1
  User audit
Match originalhost alpha
  Port 2201
Match originalhost beta
  Port 2202
```

The production preprocessor produced different matching port blocks for alpha and beta. Both parsed configs nevertheless had key `audit@127.0.0.1:22`. Two calls through the production manager's get-or-create implementation returned the same connection, whose config still named alpha; only one bootstrap occurred. The transport was simulated, so this establishes the cache/routing error without claiming a complete authenticated SSH session reproduction.

This can route shell commands, files, agents, and port forwards to the first destination. A misleading host identity is particularly serious in a product intended to manage development and production machines together.

Sources: [config identity](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L411), [partial config enrichment](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L223), [connection reuse](../src/BeagleTerm/Pty/Transport/RemoteConnectionManagerBase.cs#L657), [SSH manager key](../src/BeagleTerm/Pty/Transport/WorkspaceConnectionManager.cs#L550).

Required outcome: define connection identity from the effective destination and relevant route, or conservatively preserve distinct alias identities until equivalence is proven. Do not substitute a resolved socket label for a destination whose config has not been resolved. Acceptance needs two real SSH servers, aliases with ports supplied by Match and Include, different config-selected users, both connection orders, reconnect, and port forwarding. Each command should return an unmistakable host marker.

### R2 SSH alias options disappear before connection

**Story:** I select a saved SSH alias that uses a bastion. BeagleTerm must use the same route as `ssh alias`, or explicitly refuse the unsupported configuration.

`SshDestinationBuilder` intentionally passes the resolved HostName rather than the alias to Tmds.Ssh. Its comment explains that this avoids applying alias-scoped directives the library cannot implement. The partial parser copies HostName, Port, User, and IdentityFile; it does not copy ProxyJump. The preprocessor handles originalhost conditions but leaves ordinary Host blocks scoped to their original alias. As a result, a normal alias-scoped ProxyJump is silently skipped.

The reproduction assigned two loopback ports to a target and a jump host, then created a real SSH client through `SshSettingsBuilder.CreateClientAsync` from an alias containing ProxyJump. The target listener accepted the TCP connection; the jump listener received none:

```text
alias=audit-target; destination=audit@127.0.0.1:<target-port>
directTargetAccepted=True; jumpWasContacted=False
```

No authentication or remote command was attempted. The observed defect is route selection. On a private host this prevents connection; on a directly reachable host it bypasses the route the user configured. Other skipped alias directives require their own validation; this probe establishes ProxyJump specifically.

Sources: [destination construction and rationale](../src/BeagleTerm/Pty/Transport/SshPtyTransport.cs#L775), [production client creation](../src/BeagleTerm/Pty/Transport/SshPtyTransport.cs#L495), [fields copied from config](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L239).

Required outcome: evaluate the original alias through a supported SSH configuration path, preserve its routing settings, and surface unsupported directives precisely. Do not silently bypass a block to obtain a connection. Acceptance needs a target unreachable without its bastion, custom ports, encrypted keys, imported profiles, and ordinary Host blocks as well as Match/Include. A direct-IP happy path does not establish alias compatibility.

### R3 Background jobs bypass the session environment

**Story:** I set a tool path, account, region, proxy, or credential variable in one pane and start background work there. It must inherit that pane's environment and remain isolated from other panes.

The B10 fix connects ordinary shell execution and native children to `SessionEnvironment`. Background jobs use another construction path. `BeagleJobManager.StartJob` supplies only the script and cwd to `BeagleJob`. That job opens `InitialSessionState.CreateDefault()`, retaining PowerShell's process-global Env provider. It receives neither a snapshot of its owner's environment nor the replacement provider/native-command binding.

The reproduction created two real managers. Manager A's environment API set a marker to `pane-value`. A background job started through A's own JobManager read no marker, then assigned a second environment variable. Manager B and the daemon process both saw that assignment:

```text
panel=pane-value; job=seen=[]; otherSession=job-value; daemon=job-value
```

The ordinary user-facing `Start-Job` function invokes this same manager method. A background tool can therefore select another account or executable than the foreground shell. A job's changes can also affect later work in unrelated sessions. This is a correctness/isolation defect within one authenticated user's daemon, not a claim of cross-user privilege escalation.

Sources: [job runspace](../src/BeagleTerm.Core/PowerShell/BeagleJobManager.cs#L94), [job construction](../src/BeagleTerm.Core/PowerShell/BeagleJobManager.cs#L457), [Start-Job wrapper](../src/BeagleTerm.Core/PowerShell/Scripts/JobFunctions.ps1#L15), [per-session environment contract](../src/BeagleTerm.Core/PowerShell/SessionEnvironment.cs#L5).

Required outcome: snapshot the owner's effective environment when launching a job and isolate subsequent job writes. The job's native children must inherit that environment too. Cover panel-to-job, shell-to-job, unset variables, PATH resolution, two jobs with different account values, native child processes, cancellation, and detach/reconnect. Apply the same review to Start-Process, thread/runspace jobs, and modules that create processes; those additional paths were not reproduced here. Swapping the daemon's environment around execution would reintroduce races.

### R4 Windows installation replaces files before it can succeed

**Story:** An update fails because a file cannot be read or copied. I can still run my previously working version.

The installer checks for an executable and index.html, stops matching daemons, deletes the destination's contents, and only then copies the new package. It has no complete staging directory or rollback. A copy error leaves the prior version gone.

The actual installer was run with a temporary USERPROFILE, NoShortcut, a disposable existing installation, and a replacement package containing a source file held with FileShare.None. The copy failed at that file. The old installation sentinel was gone and the old executable had already been replaced:

```text
installerExit=1; oldInstallSentinelExists=False; installedExe=new-version
```

The source and old executable were marker files because this tests installer transactionality; neither executable was launched. No real installation or session daemon was stopped.

Sources: [destination deletion and copy](../scripts/install-windows.ps1#L84), [preflight checks](../scripts/install-windows.ps1#L25).

Required outcome: validate and copy the complete package to a sibling staging directory before retiring the old install. Preserve a rollback version until activation succeeds. If Windows locks prevent activation, keep the current version usable and report a retry path. Cover a locked source file, insufficient space, interrupted copy, locked destination, missing daemon/frontend assets, and activation failure. The existing package verification should run before any destructive replacement.

### R5 SDK version is not runtime compatibility

**Story:** A remote development host has a newer .NET SDK installed. Automatic bootstrap must still select a daemon payload that can run there.

The host probe runs `dotnet --version`, which reports an SDK version. `ServerDeployment.IsDotNetCompatible` accepts any parsed major version of at least 10. When the FD payload exists, the selector prefers it. The session server targets net10.0, and the generated runtimeconfig requests Microsoft.NETCore.App 10.0.0 without enabling major-version roll-forward.

A host with an 11.x SDK and only an 11.x runtime satisfies this predicate but cannot run this net10.0 payload under the default runtime policy. Microsoft documents that SDK selection and runtime selection are separate, and that default runtime roll-forward stays within the requested major version. This is a source-confirmed conditional failure, not a reproduction on an 11-only host. [Microsoft version-selection documentation](https://learn.microsoft.com/en-us/dotnet/core/versions/selection).

Sources: [SDK probe](../src/BeagleTerm/Pty/Transport/RemoteConnectionBase.cs#L905), [compatibility predicate and FD selection](../src/BeagleTerm.Core/Utilities/ServerDeployment.cs#L64), [daemon target](../src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj#L5).

Required outcome: inspect the actual compatible runtimes, or perform a bounded launchability check of the required framework, and select SC when FD cannot run. Cover no dotnet, runtime-only 10.x, SDK 10.x, a newer SDK with runtime 10.x present, a newer-only runtime/SDK, preview versions, and global.json affecting SDK selection. Enabling major roll-forward is a separate compatibility decision, not a substitute for proving the probe correct.

## Product gaps against the intended experience

These gaps are separate from the reproduced defects. They block specific product promises rather than every useful release of BeagleTerm.

### Continue the whole workspace from another machine

The current GUI composition root creates its own SessionStore and LayoutService. The database path belongs to that client machine. The remote SessionServer owns processes and transcripts but exposes no equivalent desktop/layout catalog. A second computer can discover/adopt sessions; it cannot obtain the first computer's complete desktop composition, agent linkage, editor drafts, and related panels from that remote host.

Sources: [GUI service ownership](../src/BeagleTerm/App/ServiceContainer.cs#L41), [layout ownership](../src/BeagleTerm.Services/Layout/LayoutService.cs#L5), [client database path](../src/BeagleTerm.Core/Utilities/BeagleTermPaths.cs#L87).

Make remote workspace identity and recoverable bindings available independently of the originating GUI. Keep client preferences and focus distinct from authoritative resource ownership, especially because a desktop can combine hosts. Acceptance: create a remote shell, running agent, file draft, and service; close computer A; open a clean client on B; discover and restore that exact workspace; explicitly transfer control; verify its state and permission prompts. This is US-29.1 in the expanded catalog.

Herdr already documents one window spanning saved machines, a combined agent list, and independent reconnects. Its state documentation also distinguishes surviving processes from reconstruction after server restart. Those are useful minimum contracts for this product promise. [Connecting machines](https://herdr.dev/docs/connecting-machines/), [Session state and restore](https://herdr.dev/docs/session-state/).

### Make unattended work observable across agents and hosts

BeagleTerm has a useful shared activity vocabulary and attention handling for its managed chat surfaces. Extend that contract to the ordinary agent CLIs users run in terminal panes. Starting a CLI successfully does not by itself establish working/blocked/idle detection, completion notification, or safe automation.

Acceptance: launch supported agent CLIs on local, WSL, and SSH hosts; put one at a permission prompt in a hidden pane; disconnect the GUI; return; identify the waiting action and its host without scanning terminals. Expose the evidence behind a state and preserve an unknown state when detection is uncertain. Herdr documents both terminal-screen detection and explicit agent reporting; that capability is part of its current positioning. [Herdr agents](https://herdr.dev/docs/agents/).

### Operate the workspace while the GUI is absent

The public bterm control socket is created and wired by MessageRouter in the GUI backend, then disposed with that router. The persistent daemon has RPC surfaces, but the GUI's control socket and remote workspace catalog are not a complete daemon-owned replacement for the user-facing automation path.

Sources: [control-socket API](../src/BeagleTerm.Core/Terminal/ControlSocket.cs#L9), [GUI socket startup](../src/BeagleTerm/App/MessageRouter.cs#L85), [control handlers](../src/BeagleTerm/App/ControlSocketHandler.cs#L10).

Acceptance: with the GUI closed, an authenticated CLI on the appropriate host can list workspaces and agents, inspect status/output, start work, and wait for a particular operation without depending on a selected pane. Mutating operations with unknown outcomes require reconciliation rather than blind retry. Herdr exposes workspace, pane, agent, and event controls through its CLI/socket surface, including a server-owned agent wait. [Herdr socket API](https://herdr.dev/docs/socket-api/).

### Ship a truthful supported product

The installation guide advertises MSI, DMG, AppImage, and a `beagle-term --version` response that the checked-in GUI argument dispatch does not implement. The current release workflows do not establish a clean-machine native-package acceptance run. The documented remote payloads currently target Linux x64; Linux ARM64 requires additional artifacts. [Installation guide](getting-started/installation.md), [GUI entry point](../src/BeagleTerm/Program.cs#L137), [remote payload support](features/session-server-deployment.md).

Define the client OS, remote OS/architecture, shell, SSH directives, authentication methods, and prerequisite runtime/WebView matrix before release. Run the package on a clean machine without the checkout, SDK, Node, or previous daemon. Exercise lazy chunks, plugins, previews, local/WSL/SSH sessions, clipboard, close/reopen, DPI, and IME in Photino. Browser E2E validates a different host boundary. Physical sleep/VPN transitions, a working-week soak without backend resets, backup/restore, privacy/retention controls, and rollback belong in release acceptance.

## Coverage of the original stories

All 66 story identifiers are covered below. An anchor identifies existing relevant tests or implementation; it does not certify that every acceptance criterion was executed during this audit. The March draft's gap list and coverage table are historical, and several of their gaps now have tests.

| Story area and identifiers | Current evidence or implementation anchor | Release implication |
| --- | --- | --- |
| Local PowerShell, US-1.1–1.4 | gate; execute/cancel/completion/session-lifecycle specs | R3 affects jobs launched from a shell |
| Local PTY, US-2.1–2.4 | pty-contract-all-channels, inline-pty-and-detach-survival, PTY replay tests | Keep native signals, fast exit, and replay in package acceptance |
| SSH, US-3.1–3.3 | connection, SSH config and PTY specs; R1/R2 probes | Blocked by R1, R2, conditional R5 |
| WSL, US-4.1–4.2 | WSL bootstrap/PTY specs; six WSL slash-command tests passed here | Conditional R5; physical WSL/laptop lifecycle still needs acceptance |
| AI chats, US-5.1–5.4 | ACP/Copilot lifecycle/permission tests; Claude streaming and WSL tests | Use real provider smoke in addition to mocks; workspace portability remains open |
| Desktop layout, US-6.1–6.4 | desktop-persistence, layout lifecycle and restore suites | Same-client durability is distinct from cross-machine recovery |
| Profiles/history, US-7.1–7.2 | 12 profile E2E tests passed here; profile policy tests | CRUD success does not prove full SSH alias semantics; R1/R2 |
| Background execution, US-8.1 | background specs; R3 reproduction | Blocked by R3 for environment-dependent jobs |
| File viewing/editing, US-9.1 | three editor safety E2E tests plus WSL editor tests passed here | Fixed conflict/path behavior has evidence; native preview isolation remains a package gate |
| Transfers, US-10.1 | drop-upload specs, tree-upload and download tests | Preserve binary integrity, cancellation, conflict and unknown-outcome coverage |
| Environment information, US-11.1 | two environment E2E tests and contract tests | Main-shell behavior works; background job boundary fails R3 |
| Watches/notifications, US-12.1 | process-watch, watch-rule and attention tests | Validate real OS attention and hidden remote work |
| Plugins, US-13.1 | plugin handler/asset and packaged-resource tests | Require native dynamic-load/disable/remove acceptance |
| Isolation/authentication, US-14.1–14.2 | ownership/attach tests, SSH auth fixtures | R3 violates environment isolation; R2 violates configured routing |
| Shell/cwd/environment/history, US-15.1, US-15.1a, US-15.2–15.10 | cwd-isolation, shell-TUI, bash-transpile, history and keyboard specs | Cover alternate launch APIs and failed restore cwd; R3 |
| Remote shell defaults, US-16.1–16.3 | shell resolver and SSH/WSL PTY tests | Full SSH config compatibility and runtime selection remain R2/R5 |
| Sleep/reconnect, US-17.1–17.6 | reconnect/cancel/timeout and robustness specs | Browser reconnects do not establish physical sleep/VPN/host reboot behavior |
| Tab state/visibility, US-18.1–18.3 | persistence-reload, PTY switch and per-desktop state tests | Include many hidden panes in a prolonged soak |
| Background lifecycle, US-19.1–19.4 | daemon/journal/retention and background suites | R3; verify completion/permission state after long absence |
| Overview/controls, US-20.1–20.2 | sidebar, dock and process-control tests | Extend attention to ordinary agent CLIs and fleet views |
| Process state machine, US-21.1–21.2 | process-state, ownership and shared-sm-kill-survival tests | Preserve explicit live/exited/lost/unverified outcomes |
| Sizing, US-22.1–22.4 | resize, xterm edge-case and PTY-switch suites | Native DPI, IME and differing client sizes need explicit acceptance |

The expanded catalog adds installation and repair (US-23), absence/handoff/upgrade (US-24), file/Git/database/API operations (US-25), agent decisions and review (US-26), multi-host operation and ports (US-27), maintenance/accessibility/soak (US-28), and competitive workspace/automation stories (US-29). R1/R2 affect US-23.2–23.3 and US-27; R3 affects US-24.1, US-25.8, and concurrent operations; R4/R5 affect US-23.1 and US-24.4. The product gaps above map directly to US-29.1, US-29.2, and US-29.4.

## Verification

| Check at this source revision | Result |
| --- | --- |
| tman gate | 4,261 passed, 44 skipped, 0 failed |
| tman check | 0 errors, 0 warnings |
| tman vitest | 2,902 passed across 131 files |
| SessionEnvironmentContractTests | 10 passed, including Windows batch-command/native-child behavior |
| Focused lifecycle, permission, attach, file safety, environment and retention suites | 101 passed, 0 skipped; explicitly includes suites omitted by the fast gate |
| Targeted browser E2E | 24 passed across attach-session-adopt, editor-file-safety, session-environment-isolation, session-profiles, slash-commands-wsl |
| Diagnostic reproduction harnesses | Four observed defects reproduced; assertions intentionally check the observed bad behavior |

The most recent pre-existing full E2E journal, `20261018-180954`, recorded 474 passes, 16 skips, and one WSL editor-test failure at revision `9476ef0` with a dirty tree. HEAD contains a subsequent test correction; the affected WSL editor test passed in this audit's targeted run. That is useful followup evidence, not a full-suite pass at HEAD. The browser agents use fixtures/mocks; native packaged behavior, real-provider end-to-end operation, physical sleep/VPN changes, and an uninterrupted soak were not certified here.

Evidence is retained locally under `test-results/production-audit-followup/`: `probes.log`, `ProductionReadinessAuditProbes.cs.txt`, `ssh-jump-probe.log`, and `SshAliasRouteAuditProbe.cs.txt`. These files are gitignored. The temporary C# probes were removed from the test source tree after execution; no production implementation was changed. To rerun, restore the saved C# harness into the test project temporarily and use tman testf with its class name and a detailed console logger. The installer harness confines USERPROFILE and its old/new installations to its own disposable directory.

## Implementation order and release acceptance

1. Correct SSH identity and config evaluation together. Add an authenticated two-target/bastion test that proves the acting host, user, and route before accepting commands. Preserve independent connection recovery.
2. Carry the session environment through every supported job/process launch path. Prove the account/tool environment actually used by native children, not only what the ENV panel displays.
3. Stage, verify, activate, and roll back installations. Correct runtime detection so a newer SDK cannot select an unusable FD payload.
4. Agree on authoritative remote workspace identity and the cross-client ownership protocol. Prove complete recovery on a clean second client before claiming whole-workspace portability.
5. Make attention and headless automation work over that same authority. A user should be able to answer what is running, where it runs, what needs them, and what changed while they were away from one overview.
6. Close the native-package, supported-platform, real-provider, failure-recovery, and soak acceptance gates. A green fast gate alone is insufficient for this product's persistence promise.
