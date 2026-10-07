# BeagleTerm codebase review

Review date: 2026-10-05  
Document created: 2026-10-06  
Reviewed commit: `db9657b19319ec98732d11b268bc7cc6e15b1094`

> **Status (2026-10-07):** F001–F056 and D005 were remediated on `main` after this review (F045 partially: tunnel half-close and per-watcher reply routing are not exercised end to end; module install still lands on the GUI machine for remote hosts). D001–D004 remain open pending product/architecture decisions. The body below is the review as written and is not updated.

## Scope and evidence

This document preserves all 56 findings and five design concerns from the read-only review of the frontend, GUI/backend, session server, shared services, tests, and build/deployment paths. No fixes were implemented. The worktree was clean when the review finished.

The largest risks are lost agent conversations, commands routed to the wrong host, unsafe file previews, unbounded daemon memory growth, and stale or incomplete release payloads.

Unless marked reproduced, findings are supported by source inspection; not every trigger was reproduced in a running desktop app. Findings and line numbers refer to the reviewed snapshot, not a fresh audit of subsequent changes. Links are relative to this document, with reviewed line numbers in their labels.

- **P1:** high-priority security, data-loss, availability, or core-feature defect.
- **P2:** correctness, lifecycle, operational, or incomplete-contract defect.
- **Design concern:** a risk or contract gap requiring an explicit product/architecture decision, not an unconditional runtime failure.

## High-priority findings

### F001 — P1: HTML/SVG previews execute with the application's origin

The iframe combines `allow-scripts` and `allow-same-origin`. In browser/dev mode, `/session-file` shares the app's origin, allowing a malicious preview to access the parent app. Remove unnecessary script execution or use an isolated origin and appropriate CSP. An installed-desktop exploit was not reproduced.

Evidence: [ViewerOverlay.svelte:159](../src/BeagleTerm.Frontend/src/lib/components/viewers/ViewerOverlay.svelte#L159). The same-origin sandbox combination is explicitly unsafe in the [HTML standard](https://html.spec.whatwg.org/multipage/iframe-embed-object.html).

### F002 — P1: Module ZIP extraction allows paths outside the installation directory

Archive entry names are combined with `moduleDir` and extracted with overwrite enabled without rejecting rooted paths or checking normalized containment. Traversal entries can overwrite unrelated files. Download/extraction also lacks aggregate size bounds. Validate archive paths and module/version components; use bounded staging and transactional installation.

Evidence: [ModuleMessageHandler.cs:533](../src/BeagleTerm/App/Handlers/ModuleMessageHandler.cs#L533).

### F003 — P1: Failed file saves can destroy the original

Regular and ACP writes overwrite the destination directly. Disk-full errors, interrupted writes, or crashes can truncate the original even when the operation reports failure. Preserving an editor draft does not preserve the original file. Write a sibling temporary file and atomically replace the destination.

Evidence: [FileRpcHandler.cs:245](../src/BeagleTerm.SessionServer/FileRpcHandler.cs#L245), [AcpService.cs:769](../src/BeagleTerm.Core/Acp/AcpService.cs#L769).

### F004 — P1: Claude parsing loses records split across output chunks

Each chunk gets a fresh decoder and stateless JSONL parsing. Partial records are discarded and split UTF-8 characters decode incorrectly. Initialization, assistant output, results, and permission requests can disappear during live delivery and replay. Use a per-session streaming decoder and newline remainder buffer.

Evidence: [ClaudeChat.svelte:350](../src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte#L350), [claude-pty.ts:104](../src/BeagleTerm.Frontend/src/lib/utils/claude-pty.ts#L104).

### F005 — P1: Claude input can reach the wrong session server

Claude sends input without its session-manager ID; `processStore.sendInput` does not infer it from the process model, and the GUI defaults to another manager. Remote/nondefault prompts and permission answers can reach the wrong daemon. Pass or resolve the owning manager before sending.

Evidence: [ClaudeChat.svelte:213](../src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte#L213), [process.svelte.ts:306](../src/BeagleTerm.Frontend/src/lib/stores/process.svelte.ts#L306), [ProcessHandler.cs:259](../src/BeagleTerm/App/Handlers/ProcessHandler.cs#L259).

### F006 — P1: Transient ACP/Copilot attach errors erase durable linkage

The frontend forgets an attachment on any pre-bind attach error, including backend errors caused by temporarily unavailable bridges. A transient connection failure can permanently remove a recoverable chat from restore. Preserve linkage unless a typed result proves the session is gone.

Evidence: [AcpChat.svelte:506](../src/BeagleTerm.Frontend/src/lib/components/AcpChat.svelte#L506), [CopilotChat.svelte:269](../src/BeagleTerm.Frontend/src/lib/components/CopilotChat.svelte#L269).

### F007 — P1: Unavailable Copilot context is reported as a successful empty list

Missing context produces an empty session list rather than an unavailable result. Restore interprets absence as exit and forgets records: "not verified" becomes "confirmed dead." Wait for context registration or return an explicit error.

Evidence: [AiChatMessageHandler.cs:130](../src/BeagleTerm/App/Handlers/AiChatMessageHandler.cs#L130), [desktop-restore.ts:1040](../src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts#L1040).

### F008 — P1: Shared bridges duplicate Copilot notifications

Each context subscribes to the shared bridge and forwards all Copilot events without session/context filtering. Two desktops sharing a bridge can forward each token twice, and the frontend appends both. Subscribe once per bridge or filter by ownership.

Evidence: [AiChatMessageHandler.cs:410](../src/BeagleTerm/App/Handlers/AiChatMessageHandler.cs#L410), [BridgeSessionContext.cs:885](../src/BeagleTerm/PowerShell/BridgeSessionContext.cs#L885).

### F009 — P1: Detached desktops miss agent events without catch-up

Detach unmounts chat listeners while the GUI bridge stays attached. Warm reattach bypasses cold verification, and already-bound chats do not replay. Output, completion, or permissions arriving while detached can be lost permanently. Ordinary tab switching is not affected. Keep ingress independent of mounting or reconcile with a replay cursor.

Evidence: [App.svelte:459](../src/BeagleTerm.Frontend/src/App.svelte#L459), [desktop-restore.ts:423](../src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts#L423).

### F010 — P1: Modules operate on the GUI runspace instead of the terminal runspace

Module operations use GUI `GetOrCreateDefaultSession`, whereas normal execution is daemon-owned. Imports can succeed in an unrelated local runspace; remote operations also remain local. Complete the capability-plane migration and route through the owning session.

Evidence: [ModuleMessageHandler.cs:130](../src/BeagleTerm/App/Handlers/ModuleMessageHandler.cs#L130).

### F011 — P1: Job controls use a different manager from the displayed jobs

Daemon notifications reach the frontend, but list/output/stop/remove use the GUI's `JobManager`. Jobs can appear yet remain uncontrollable, and list reload can omit them. Carry the owning session manager and use daemon RPCs.

Evidence: [JobMessageHandler.cs:27](../src/BeagleTerm/App/Handlers/JobMessageHandler.cs#L27), [SessionManagerInstance.cs:160](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L160).

### F012 — P1: Previews and plugin widgets depend on dev-only routes

The desktop app loads local `wwwroot/index.html`, but previews use `/session-file` and plugin imports `/plugins/...`. The dev server supplies these routes; the packaged Photino path does not. Provide a packaged resource/custom-scheme implementation or equivalent server. Source-confirmed; installed-package behavior was not runtime-tested.

Evidence: [AppHost.cs:65](../src/BeagleTerm/App/AppHost.cs#L65), [viewer-routing.ts:30](../src/BeagleTerm.Frontend/src/lib/components/viewers/viewer-routing.ts#L30), [PluginsHandler.cs:138](../src/BeagleTerm/App/Handlers/PluginsHandler.cs#L138).

### F013 — P1: The real command queue is unbounded and not FIFO

`sm.exec` acknowledges, launches `Task.Run`, and waits on a semaphore. Scheduler admission ends before execution, allowing unbounded command strings, tasks, cancellation sources, and waiters behind a blocked command. Task scheduling can also reverse semaphore acquisition order. Use a bounded, explicitly FIFO per-manager queue and retain admission until completion.

Evidence: [SmRpcHandler.cs:460](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L460), [ClientDispatchScheduler.cs:165](../src/BeagleTerm.SessionServer/ClientDispatchScheduler.cs#L165).

### F014 — P1: Non-output PowerShell streams retain every record until completion

Normal output is removed from its `PSDataCollection`, but error/warning/verbose/debug/information records are not. Continuous `Write-Host`, warnings, or errors can grow daemon memory indefinitely despite downstream retention limits. Drain these collections after delivery too.

Evidence: [PowerShellExecutionEngine.cs:105](../src/BeagleTerm.Core/PowerShell/PowerShellExecutionEngine.cs#L105).

### F015 — P1: Transcript admission bounds operations, not bytes

The channel can retain tens of thousands of large strings/reset payloads. A stalled writer can consume enormous memory despite per-line/file limits. Add aggregate byte admission, reserve control-operation capacity, and explicitly reject overflow.

Evidence: [TranscriptStore.cs:79](../src/BeagleTerm.SessionServer/TranscriptStore.cs#L79).

### F016 — P1: ACP allocates whole lines before applying read bounds

`ReadLineAsync` materializes a whole line before slice-size checks; skipped lines have the same problem. A single huge line can exhaust memory for a small slice. ACP stderr also has unbounded line reads. Enforce limits during consumption rather than after assembly.

Evidence: [AcpService.cs:785](../src/BeagleTerm.Core/Acp/AcpService.cs#L785), [AcpConnection.cs:405](../src/BeagleTerm.Core/Acp/AcpConnection.cs#L405).

### F017 — P1: API response bodies can grow or stream indefinitely

After `ResponseHeadersRead`, the entire body is buffered. The wrapper passes `CancellationToken.None`, and the client timeout no longer bounds an endless body after headers. History bounds entry count, not bytes. Add body cancellation/deadlines, streaming size caps, and byte-bounded history.

Evidence: [ApiService.cs:167](../src/BeagleTerm.Services/Api/ApiService.cs#L167), [ApiFunctions.ps1:205](../src/BeagleTerm.Core/PowerShell/Scripts/ApiFunctions.ps1#L205).

## State, ownership, and lifecycle

### F018 — P2: Completion metadata can belong to the next command

The execution gate is released before `LastExitCode` and `Cwd` are read for `sm.complete`. The next command can alter them first. Capture both inside the gate.

Evidence: [SmRpcHandler.cs:550](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L550).

### F019 — P2: Execution/cancellation ownership checks are inconsistent

Execution can target another client's manager. Targeted cancellation searches execution IDs globally without validating the supplied manager relationship; untargeted cancellation lacks an owner check. This is a cross-window correctness boundary, not a separate-user privilege boundary. Match stop/disconnect ownership checks and bind executions to managers.

Evidence: [SmRpcHandler.cs:444](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L444), [SmRpcHandler.cs:620](../src/BeagleTerm.SessionServer/SmRpcHandler.cs#L620).

### F020 — P2: Copilot replayed exit events erase recovered-chat linkage

The frontend forgets attachments on exit even during historical replay. A recovered conversation can open once, delete its own linkage, and disappear next reload. Reconcile using the final attach snapshot, not replayed lifecycle events.

Evidence: [CopilotChat.svelte:222](../src/BeagleTerm.Frontend/src/lib/components/CopilotChat.svelte#L222), [CopilotRpcHandler.cs:694](../src/BeagleTerm.SessionServer/CopilotRpcHandler.cs#L694).

### F021 — P2: Attach retries retain old deadlines and reuse Copilot correlation IDs

Copilot/Claude lose deadline disposer references without calling them. Old timers can interfere with new attempts. Copilot reuses correlation IDs, allowing overlapping replies/replays to match the same attempt. Dispose old attempts and mint fresh IDs as ACP does.

Evidence: [CopilotChat.svelte:121](../src/BeagleTerm.Frontend/src/lib/components/CopilotChat.svelte#L121), [ClaudeChat.svelte:193](../src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte#L193).

### F022 — P2: Copilot creation and Claude spawning can stay pending forever

These paths lack the silence-deadline/disconnect settlement used by shared RPCs and ACP. A lost reply leaves the UI stuck in starting. Use the common request lifecycle or equivalent explicit settlement.

Evidence: [CopilotChat.svelte:382](../src/BeagleTerm.Frontend/src/lib/components/CopilotChat.svelte#L382), [ClaudeChat.svelte:431](../src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte#L431).

### F023 — P2: Killing pending connections leaks late-created sessions

Deleting a pending tile does not invalidate completion. Remote completion can open a tab for a removed stub; local completion can find the desktop gone and return without disconnecting the new manager. Validate generations after awaits and clean up stale results.

Evidence: [process-state.svelte.ts:115](../src/BeagleTerm.Frontend/src/lib/stores/process-state.svelte.ts#L115).

### F024 — P2: Closing the final desktop leaves inconsistent topology

The frontend can become empty with a stale active ID. The backend creates a replacement, but the close response does not reconcile it and the frontend does not consume the structural layout update. Return authoritative topology or consistently guard final-desktop removal.

Evidence: [desktop-core.svelte.ts:89](../src/BeagleTerm.Frontend/src/lib/stores/desktop-core.svelte.ts#L89), [LayoutService.cs:173](../src/BeagleTerm.Services/Layout/LayoutService.cs#L173), [LayoutHandler.cs:144](../src/BeagleTerm/App/Handlers/LayoutHandler.cs#L144).

### F025 — P2: Runspace teardown leaves injected services undisposed

Session construction creates disposable API/database services, but `PowerShellHost` closes the runspace without disposing those owned services. Connections/pools can survive until GC; failed construction also needs rollback. Retain and discharge explicit ownership.

Evidence: [SessionManagerInstance.cs:165](../src/BeagleTerm.SessionServer/SessionManagerInstance.cs#L165), [PowerShellHost.cs:806](../src/BeagleTerm.Core/PowerShell/PowerShellHost.cs#L806).

### F026 — P2: Network watcher factories can start duplicate, leaking loops

Side-effectful `GetOrAdd` factories start pollers; competing factories can create multiple loops while only one remains disposable. Watch/unwatch also lacks per-client ordering. Use lazy/non-side-effectful creation with explicit serialized ownership.

Evidence: [NetRpcHandler.cs:69](../src/BeagleTerm.SessionServer/NetRpcHandler.cs#L69), [ClientDispatchScheduler.cs:469](../src/BeagleTerm.SessionServer/ClientDispatchScheduler.cs#L469).

### F027 — P2: Late watcher construction results leak after timeout

If construction succeeds after timeout, its watcher is neither registered nor disposed. The continuation handles faults but not late successful disposable results. Dispose or explicitly adopt them.

Evidence: [FileTreeRpcHandler.cs:235](../src/BeagleTerm.SessionServer/Capabilities/FileTreeRpcHandler.cs#L235).

## Files, frontend, and transfers

### F028 — P2: Tree upload follows destination links outside the chosen directory

Descendant destination components are unchecked, so symlinks/junctions can redirect writes outside the selected directory. Source-root links escape child-link filtering too. Validate the whole traversal, not just lexical top-level paths.

Evidence: [TreeUpload.cs:163](../src/BeagleTerm/Pty/Transport/TreeUpload.cs#L163).

### F029 — P2: Concurrent downloads overwrite each other

The destination name is selected before awaiting remote data. Concurrent transfers can choose the same nonexistent path and overwrite it. Reserve names atomically or publish unique temporary files collision-safely.

Evidence: [TransferMessageHandler.cs:301](../src/BeagleTerm/App/Handlers/TransferMessageHandler.cs#L301).

### F030 — P2: Unknown remote file sessions fall back to local reads

Missing explicit context falls back to the local filesystem. A stale remote preview can show an unrelated local file at the same path. Explicit session identity must fail closed.

Evidence: [ViewFileServer.cs:67](../src/BeagleTerm/App/Handlers/ViewFileServer.cs#L67).

### F031 — P2: Viewers lose owner, correlation, and lifecycle identity

ViewerOverlay uses the active manager rather than its durable owner, matches replies by path alone, and leaves subscriptions alive on destruction. Equal paths on different hosts cross-match. Path changes can reuse a component whose load runs only on mount. TreeViewer has related matching/cancellation gaps. Use owner-bound correlated RPCs, abort-on-destroy, and keyed/retriggered loading.

Evidence: [ViewerOverlay.svelte:33](../src/BeagleTerm.Frontend/src/lib/components/viewers/ViewerOverlay.svelte#L33), [TreeViewer.svelte:115](../src/BeagleTerm.Frontend/src/lib/components/viewers/TreeViewer.svelte#L115), [OverlayStack.svelte:384](../src/BeagleTerm.Frontend/src/lib/components/OverlayStack.svelte#L384).

### F032 — P2: Missing typography settings become minimum values

`Number(null)` yields zero, which clamps to 8px/0.8 rather than the intended 14px/1 defaults. Handle null/blank before numeric conversion.

Evidence: [settings.svelte.ts:63](../src/BeagleTerm.Frontend/src/lib/stores/settings.svelte.ts#L63).

### F033 — P2: One initial preference error disables subsequent writes

`loaded` requires every initial reply. An error only toasts without settling/retrying the missing read, so writes stay silently gated off. Use per-key correlated settlement and explicit recovery.

Evidence: [settings.svelte.ts:174](../src/BeagleTerm.Frontend/src/lib/stores/settings.svelte.ts#L174).

### F034 — P2: Transfer Retry lacks the original operation

Retry retains an ID and filename but omits required source/local paths, target directory, and operation-specific fields. The handler cannot reconstruct the transfer. Retain a complete operation descriptor.

Evidence: [transfer.svelte.ts:133](../src/BeagleTerm.Frontend/src/lib/stores/transfer.svelte.ts#L133), [TransferMessageHandler.cs:185](../src/BeagleTerm/App/Handlers/TransferMessageHandler.cs#L185).

### F035 — P2: Completed single-file transfers show zero bytes

Frontend completion reads `bytesTransferred`; backend replies provide `totalSize`. The missing value becomes zero. Align fields and add shared/generated wire-contract coverage.

Evidence: [transfer.svelte.ts:98](../src/BeagleTerm.Frontend/src/lib/stores/transfer.svelte.ts#L98), [TransferMessageHandler.cs:328](../src/BeagleTerm/App/Handlers/TransferMessageHandler.cs#L328).

### F036 — P2: File-tree root events miss cached root invalidation

Parent calculation returns null for `/foo` and `C:` instead of `C:\` for `C:\foo`; watcher lookup misses the actual root cache. Use host-aware root/path handling.

Evidence: [filetree.svelte.ts:91](../src/BeagleTerm.Frontend/src/lib/stores/filetree.svelte.ts#L91).

### F037 — P2: Plugin widgets require opening the Plugins panel

Registration starts from the panel's list response rather than bootstrap. Widgets see an empty registry until settings opens. Stale async imports can also resurrect disabled/unregistered widgets. Initialize at startup and reject stale generations.

Evidence: [PluginsPanel.svelte:46](../src/BeagleTerm.Frontend/src/lib/components/PluginsPanel.svelte#L46), [plugins.svelte.ts:153](../src/BeagleTerm.Frontend/src/lib/stores/plugins.svelte.ts#L153).

## Protocol, networking, and services

### F038 — P2: Unsupported URI schemes become SSH aliases — reproduced

Unknown schemes fall through to bare aliases; user `Host *` configuration can accept an invalid URI as SSH. Five related tests failed in both runs. Malformed ports silently default, and explicit port 22 is conflated with unspecified port when applying config. Reject schemes before alias resolution, preserve explicit ports, and isolate test SSH configuration.

Evidence: [TransportConfig.cs:113](../src/BeagleTerm.Core/Pty/Transport/TransportConfig.cs#L113).

### F039 — P2: WSL retry misses intended cancellation

The resolver returns from its concrete workspace-manager check before the WSL cancellation branch. Retry can wait behind old bootstrap. Merely making that branch reachable can skip later acquisition, so reconcile both cancellation and acquisition contracts.

Evidence: [TransportResolver.cs:55](../src/BeagleTerm/App/TransportResolver.cs#L55).

### F040 — P2: Non-object JSON escapes normal dispatch rejection

`TryGetProperty` runs without checking root kind. Arrays, null, and scalar JSON throw `InvalidOperationException`, but the handler catches only `JsonException`. This can fault the connection instead of rejecting cleanly. Validate root kind first.

Evidence: [MessageDispatcher.cs:84](../src/BeagleTerm/App/MessageDispatcher.cs#L84).

### F041 — P2: Slow HTTP requests block subsequent accepts

The accept loop awaits HTTP handling inline. Slow file requests/writes block health and new WebSocket connections. Use bounded concurrent dispatch with shutdown tracking.

Evidence: [WebSocketTransport.cs:84](../src/BeagleTerm/App/WebSocketTransport.cs#L84).

### F042 — P2: WebSocket close has no deadline

`CloseAsync` uses `CancellationToken.None`; an unresponsive peer can stall teardown indefinitely. Bound close, then abort, coordinating with the writer.

Evidence: [WebSocketTransport.cs:306](../src/BeagleTerm/App/WebSocketTransport.cs#L306).

### F043 — P2: Terminal-socket failures skip cleanup; input lines are unbounded

Write faults set disposed before cleanup; `DisposeAsync` then returns without releasing stream/socket/semaphore. Inbound `ReadLineAsync` also has no size or pre-authentication silence bound. Separate fault and cleanup states; bound unauthenticated framing.

Evidence: [TerminalSocketClient.cs:78](../src/BeagleTerm.Core/Terminal/TerminalSocketClient.cs#L78), [TerminalSocketClient.cs:133](../src/BeagleTerm.Core/Terminal/TerminalSocketClient.cs#L133).

### F044 — P2: Discovery timeouts happen after potentially endless reads

Docker discovery and shell resolution call `ReadToEnd` before timed `WaitForExit`. A hung process blocks the read, preventing timeout. Read under an asynchronous deadline and kill the process tree on expiry.

Evidence: [ConnectionProfileService.cs:260](../src/BeagleTerm.Services/Store/ConnectionProfileService.cs#L260), [ShellResolver.cs:168](../src/BeagleTerm.Core/Utilities/ShellResolver.cs#L168).

### F045 — P2: SSH forwarding mishandles half-close and shared ownership

Ending either copy disposes both directions, cutting off responses after client upload EOF. Connection-key-shared services retain the first desktop's manager ID, misaddressing later replies. Disposing a losing concurrent candidate can also unwatch the winner. Handle directional EOF independently and explicitly own watches/reply routing.

Evidence: [PortForwardService.cs:388](../src/BeagleTerm/App/Handlers/PortForwardService.cs#L388), [PortForwardMessageHandler.cs:153](../src/BeagleTerm/App/Handlers/PortForwardMessageHandler.cs#L153).

### F046 — P2: API header overrides append rather than replace

Default and request-specific headers both use `TryAddWithoutValidation`; overrides become multiple values. Merge case-insensitively before applying headers.

Evidence: [ApiService.cs:142](../src/BeagleTerm.Services/Api/ApiService.cs#L142).

### F047 — P2: Query timeout is ignored and results fully buffered

`Invoke-BeagleQuery -Timeout` is not carried into execution; calls lack cancellation/invocation command timeout. Large results accumulate every row. Implement actual timeout/cancellation and bounded/streamed results.

Evidence: [DbFunctions.ps1:160](../src/BeagleTerm.Core/PowerShell/Scripts/DbFunctions.ps1#L160), [DbService.cs:116](../src/BeagleTerm.Services/Data/DbService.cs#L116).

### F048 — P2: Transcript size enforcement has encoding/rewrite holes

The UTF-16-length shortcut misses some oversized UTF-8 lines. Compaction does not always recheck the incoming record, and rewrite budgeting differs from escaped JSON bytes written. Bound final serialized bytes on every write path.

Evidence: [TranscriptStore.cs:165](../src/BeagleTerm.SessionServer/TranscriptStore.cs#L165), [TranscriptStore.cs:466](../src/BeagleTerm.SessionServer/TranscriptStore.cs#L466).

## Packaging, verification, and incomplete surfaces

### F049 — P1: Incremental remote publishing omits real inputs

Inputs omit embedded PowerShell scripts, referenced XTerm.NET sources, dependency locks, and shared build configuration. These edits can update local code while remote payloads stay stale. Only two DLL outputs are declared, so incomplete payloads also appear current. Track the full transitive graph and payload completeness.

Evidence: [BeagleTerm.csproj:130](../src/BeagleTerm/BeagleTerm.csproj#L130), [BeagleTerm.Core.csproj:28](../src/BeagleTerm.Core/BeagleTerm.Core.csproj#L28).

### F050 — P1: Alternate publishers share FD/SC intermediates

Playwright setup and `dev-build.ps1` publish both flavors into shared build roots without FD-specific intermediate/output separation or the main target's runtime-pack guard. This recreates the documented contaminated-deps failure mode. Consolidate publishers. These paths were not run to reproduce contamination during review.

Evidence: [global-setup.ts:113](../tests/playwright/global-setup.ts#L113), [dev-build.ps1:118](../scripts/dev-build.ps1#L118).

### F051 — P2: Clean app packages copy from stale payload directories

`build.sh` publishes into persistent top-level session-server directories and copies them into clean app directories. Removed dependencies survive in the sources and ship again. Clean every payload output before publishing.

Evidence: [build.sh:142](../scripts/build.sh#L142).

### F052 — P2: Legacy dev-build stamps failures as success

Publish exit codes are ignored before stamping. Failed unit tests also receive a current stamp without setting failure, allowing "All checks passed" and later skips. This path bypasses supervised tman. Retire it or delegate to authoritative commands; never stamp failed stages.

Evidence: [dev-build.ps1:118](../scripts/dev-build.ps1#L118), [dev-build.ps1:165](../scripts/dev-build.ps1#L165).

### F053 — P2: CLI queries read different state from execution

Execution uses the bridge, but variable/job/widget queries read GUI state; status hardcodes `IsRunning = false`. A variable set with `bt exec` may be absent from `bt var`. Route queries through the same owning session context.

Evidence: [ControlSocketHandler.cs:39](../src/BeagleTerm/App/ControlSocketHandler.cs#L39).

### F054 — P2: Provider selection advertises unimplemented databases

PowerShell accepts SQLite, SQL Server, PostgreSQL, and MySQL, but `DbService` supports only SQLite. Implement providers or remove/reject unsupported choices at the public boundary and document accurately.

Evidence: [DbFunctions.ps1:8](../src/BeagleTerm.Core/PowerShell/Scripts/DbFunctions.ps1#L8), [DbService.cs:23](../src/BeagleTerm.Services/Data/DbService.cs#L23).

### F055 — P2: Build changes bypass CI; E2E bypasses the supported runner

Major workflows trigger on source/tests but omit publishing scripts, shared build props, and vendored emulator-only edits. E2E invokes Playwright directly rather than documented batching/restarts. Expand trigger coverage and share the authoritative runner.

Evidence: [fast-checks.yml:10](../.github/workflows/fast-checks.yml#L10), [dotnet-tests.yml:11](../.github/workflows/dotnet-tests.yml#L11), [e2e.yml:58](../.github/workflows/e2e.yml#L58).

### F056 — P2: AI docs describe a different command surface

Docs advertise `/copilot`, `/cp`, and session subcommands; frontend exposes `/pilot`. Configuration examples also describe another integration model. These are user-visible stale/incomplete surfaces. Reconcile docs with executable definitions.

Evidence: [ai-integration.md:120](features/ai-integration.md#L120), [ai-commands.ts:71](../src/BeagleTerm.Frontend/src/lib/utils/ai-commands.ts#L71).

## Design concerns

### D001 — Agent attach silently transfers ownership

ACP/Copilot attach replaces the journal owner without terminal-style informed takeover. A second GUI can stop first-client delivery and control the conversation. Decide between takeover, shared observation, or refusal.

Evidence: [AgentSessionJournal.cs:550](../src/BeagleTerm.SessionServer/AgentSessionJournal.cs#L550).

### D002 — API credentials are not origin-scoped

Absolute URLs still receive session authentication. Requests to another origin can carry credentials configured for the original service. This may be intentional, but needs an explicit contract and safe default.

Evidence: [ApiService.cs:153](../src/BeagleTerm.Services/Api/ApiService.cs#L153).

### D003 — Timed-out native work outlives admission

Returning the concurrency slot after timeout preserves availability but allows repeated permanently blocked calls to accumulate abandoned workers. Bound abandoned work separately or isolate uninterruptible calls.

Evidence: [FileTreeRpcHandler.cs:255](../src/BeagleTerm.SessionServer/Capabilities/FileTreeRpcHandler.cs#L255).

### D004 — Package verification proves presence, not operational completeness

Files/hashes alone do not establish fresh payload contents, dependency closure, or functional packaged preview/plugin routes. Add installed-package smoke tests and stronger payload validation.

Evidence: [verify-package.ps1:58](../scripts/verify-package.ps1#L58).

### D005 — Tests cover helpers rather than failing lifecycles

Viewer tests do not mount the viewer. Claude parser tests use whole strings and explicitly tolerate dropped fragments. Pending-connect tests never complete the connection after cancellation. Add mounted owner/cancellation tests, multi-chunk Unicode/JSONL tests, and late-completion cleanup tests.

Evidence: [ViewerOverlay.test.ts](../src/BeagleTerm.Frontend/src/lib/components/viewers/ViewerOverlay.test.ts), [claude-pty.test.ts](../src/BeagleTerm.Frontend/src/lib/utils/claude-pty.test.ts), [process-state.test.ts](../src/BeagleTerm.Frontend/src/lib/stores/process-state.test.ts).

## Verification results

These checks ran during the 2026-10-05 review, not during document creation.

| Check | Result |
| --- | --- |
| `tman gate` | 3,149 passed, 29 skipped, **7 failed** |
| Focused failed-case rerun | 2 passed, **6 failed** |
| `tman vitest` | **2,327 passed**, 88 files |
| `tman check` | 0 errors, 0 warnings |
| `tman lint` | Passed; 81 subscription calls checked |

### Persistent invalid-URI failures

Five failures persisted in both runs and support F038:

- `TransportResolverTests.TryParse_InvalidUri_ReturnsFalse`
- `TransportConfigTests.Parse_UnknownScheme_Throws`
- `WorkspaceMessageHandlerTests.Connect_InvalidScheme_SendsError`
- `WorkspaceMessageHandlerTests.Attach_InvalidScheme_SendsError`
- `WorkspaceMessageHandlerTests.OpenTab_InvalidScheme_SendsError`

### Persistent Bash test failure: likely test-contract drift

`BashTranspileTests.ExecuteAsync_BashPipeline_ProducesOutput` failed twice. It calls `PowerShellHost` with raw Bash syntax, whereas daemon execution transpiles before calling the host. This appears to be test-contract drift; it does **not** prove normal daemon-backed Bash execution is broken. Reconcile the test boundary and retain production-path coverage.

### Timing-sensitive credential-deadline failure

`SshSettingsBuilderCancellationTests.CredentialPrompter_SuspendsTheOuterConnectDeadlineToo` failed in the gate but passed alone. Treat it as timing-sensitive pending investigation, not a proven production defect.

### Focused rerun command

```powershell
tman testf "FullyQualifiedName~TryParse_InvalidUri_ReturnsFalse|FullyQualifiedName~Parse_UnknownScheme_Throws|FullyQualifiedName~InvalidScheme_SendsError|FullyQualifiedName~CredentialPrompter_SuspendsTheOuterConnectDeadlineToo|FullyQualifiedName~ExecuteAsync_BashPipeline_ProducesOutput"
```

### Retained artifacts

- [Gate TRX: 20261005-182736-d93f](../test-results/runs/20261005-182736-d93f.trx)
- [Focused rerun TRX: 20261005-183421-f203](../test-results/runs/20261005-183421-f203.trx)
- [Permanent failure journal](../test-results/failures.jsonl)

Artifacts are local and gitignored, so these links may not resolve in another checkout.

## Verification limits

The full excluded integration/security suites, browser E2E, installed-package smoke tests, and cross-platform deployments were not run. Vendored dependencies were not exhaustively audited. Source-confirmed races and resource-limit defects were not all exercised under load. Green frontend tests do not negate these findings, but do not justify calling every finding runtime-reproduced either.

## Recommended remediation order

1. Preview isolation and file-write/extraction safety: F001–F003, F028–F030.
2. Agent framing, linkage, host routing, and catch-up: F004–F009, F020–F023.
3. Bounded execution, streams, transcripts, and responses: F013–F019, F047–F048.
4. Complete daemon ownership of modules, jobs, and CLI queries: F010–F011, F025, F053.
5. Consolidate publishing and verify installed behavior: F012, F049–F052, F055, D004.
6. Resolve remaining frontend, protocol, networking, documentation, and policy contracts with lifecycle-level regression tests.

No fixes, external issue creation, or remediation scheduling were performed.
