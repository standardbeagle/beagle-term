# Old code audit

Read at commit `be26cb89d`, 29 December 2026, and repeated at `79ca9eb24` with the same result. Nothing was
removed by this report. Each group of findings became its own piece of work; this page is their evidence.

## Verdicts

| Verdict | Meaning | What happens |
|---|---|---|
| A | nothing in the product reaches it, or something newer replaced it completely | removed, by area |
| B | a person can still reach it, but it belongs to an older idea of the product | the product owner decided, see below |
| C | looks old, is needed | stays, with the reason below |

## How a finding was proven

1. An index of every word in every tracked text file, split into product, test and doc. It gave the names
   with no use outside their own definition, and, repeated, the names only used by those.
2. The message names each side registers, sends and listens to: window to window backend (`domain:action`),
   and any client to the session server (`domain.action`). Names built from templates were read by hand
   (`` `service:${action}` ``, `` `desktop:${method}` ``).
3. Reading from what a person can open: menus, the leader key, key bindings, slash commands, settings.
4. A second check of each A name over the whole tree, scripts and SDKs included, once with comments removed
   and once without. Only a definition, or a definition and its own store's return list, may remain:

   ```bash
   git grep -nw <name> -- . ':!tests' ':!*.test.ts' ':!*_test.go'
   ```

5. For requests to the session server, the same search in the tags `v1.1.0` to `v1.2.0-beta.3`. A window of
   a released version can connect to a newer session server, so a request it sends is not dead yet.

The second check changed verdicts. `importSshConfig` is called by the demo tool. `GetCredential` is called by
.NET. `LiveUpgradeOkMarker`, `VersionCheckSeconds` and `MissingMessage` are written into the scripts sent to a
host. `pty:background` has a sender. `ClaudeTurnMapper` waits for a planned follow-up. All of these stay.

## A: remove

Line counts are of the files as they stand, tests listed apart. They are estimates of the removal, not results.

### A1. Session server: the first agent chat requests

`ai.create`, `ai.input`, `ai.close`, `ai.list`, `ai.attach`, `ai.detach`. Agent chats use `acp.*` and
`process.*`.

| What | Lines |
|---|---|
| `src/BeagleTerm.SessionServer/AiRpcHandler.cs`, `AiSessionManager.cs` | 620 |
| wiring in `SessionServer.cs`, `DispatchOrdering.cs`, `LiveUpgrade/HandoverPolicy.cs`, the event subscription allowlist | about 20 |
| only this: `AiSessionManagerTests.cs`, `AiOwnershipAndBoundsTests.cs`, `Fixtures/mock-ai.*` | 312 and the fixtures |

- Evidence: `git grep -nE '"ai\.(create|input|close|list|attach|detach)"' -- src tools sdk scripts` finds only
  the session server itself. The window's last sender went in `4c88af08a` (2026-10-16).
- No released window sends them either. `v1.1.0` still has the wrapper (`BridgeSessionContext.CreateAiSessionAsync`,
  `SendAiInputAsync`, `CloseAiSessionAsync`), but nothing in that version calls it. The 1.2.0 betas do not have it.
- Mixed test files keep their other tests: `AgentDetachTests`, `RequiredParamValidationTests`,
  `RpcErrorDisclosureTests`, `DrainPolicyTests`.
- Stays: `AiCliOverride` (four live callers) and `AgentSessionJournal` (shared with `acp.*`).

Unused members in the same project: `SpareRunspaceHost`,
`SessionManagerInstance.TryTransitionState`, `HostedRunspace.ResumeExecutionAsync` and `ReadInfo`,
`SessionManagerRegistry.ClientSessionIds`, `TaskWorktreeRegistry.Unbind`, `UnheardAnswers.RemoveSurface`.

### A2. The `sessions.kdl` list of sessions

`SessionRegistry` (229 lines) is marked obsolete, "retained for one-time migration only". No migration reads it:
the session server only calls `Save` (`SessionServer.cs`), and `ValidateSessions` and `Load` run in tests alone.
`SessionStore` and the transcripts replaced it. The user's existing file is left on the disk.
Tests: `SessionRegistryTests.cs`, `SessionRegistrySaveRetryTests.cs` (378). `InProcessDaemonIsolationTests`
uses its path and needs another proof of isolation.

### A3. Window backend: messages nobody sends

| Message | Replaced by |
|---|---|
| `addon:enable`, `addon:disable`, `addon:restart` | `addon:switch` and `service:start`, `stop`, `restart` |
| `service:add`, `service:remove` | `bctl service add` and `remove`; one Playwright spec uses the message and must move |
| `action:get` | `bctl` asks `action.get` itself |
| `profile:get` | `profile:list` |
| `sm:mark-cleared`, `sm:mark-executions-cleared` | clearing removes the finished output itself since `9aba0982b` |
| `ui:pref:delete`, `ui:pref:list`, `ui:pref:rekey` | never got a sender; planned in the left rail design, see C |
| `secret:status`, `http:saveCollection`, `git:rebaseState` | no sender found |
| `workspace:connect`, `workspace:attach` | `workspace:openTab` and the console's machines |

`ui:pref:*` is listed for completeness and stays for now. Only the window's relays go. The session server's
`sm.markCleared` stays: the windows of `v1.2.0-beta.2` and `beta.3` send it.

Messages the window backend sends and no page, phone or test listens to: `background:killed`,
`terminal:backgrounded`, `job:stopped`, `notification:dismissed`, `process:backgrounded`,
`process:foregrounded`, `process:watching`, `pty:closed`, `pty:detached`, `pty:sessionCreated`,
`session:renamed`. Check that none is the awaited reply of a request before removing it.
In the page: the listener for `slash:unknown`, which nothing sends.

### A4. The window's own background commands

`BackgroundExecutionHandler.cs` (245), `BackgroundProcessManager.cs` (121), `background-commands.svelte.ts`
(184), the dock's `command` entries, and `bg.list` on the control socket with `bctl list bg`.

- Evidence: `BackgroundProcessManager.Create` has two callers. One is the `backgroundExecution` message, sent
  only by a Playwright spec. The other is an event of the terminal socket, which nothing opens any more (A5).
  The list is therefore always empty.
- Replaced by operations and jobs in the session server. The dock's `job` entries are separate and stay.

### A5. Terminals run by the window itself

`PtySessionManager.CreateSessionAsync`, `PtySession.StartAsync`, `TerminalSocketEnvironment`, the terminal socket
(`src/BeagleTerm.Core/Terminal/TerminalSocket*.cs`) and the page overlay that a program could open through it
(`IframeView.svelte`, `iframe-routing.ts`, `pty:iframe:*`): about 1,100 lines.

- Evidence: `git grep -nE '\bCreateSessionAsync\(' -- src/BeagleTerm` finds the definition and an agent chat
  method of the same name. `docs/features/terminal-socket-protocol.md` says the app creates none.
- `TerminalSocketAuth` stays: the session server uses it. The attach path in the same classes depends on B1,
  and the socket on B5; both are decided, and the dialog goes first.

### A6. Page: functions, types and styles with no user

- The old workspace functions in `pty.svelte.ts` (`connectWorkspace`, `attachWorkspaceSession`,
  `getWorkspaceConnection`, `disconnectWorkspace`). `/workspace` with no address can only answer "No workspace
  connections".
- `terminal-output-batcher.ts` and its test.
- 56 functions and values and 33 types, about 570 lines. The list is in the appendix.
- Two chat properties no caller sets: `inputEnabledDuringProcessing`, `processingPlaceholder`.
- `persistDesktops`, an empty function that is still called.
- Unused colours in `global.css`: `--focus-glow`, `--git-added`, `--git-conflict`, `--git-deleted`,
  `--obj-generic`, `--state-done`, `--term-cursor`, `--term-cursor-accent`, and `--fl-gap` in `file-listing.css`.

### A7. Shared .NET code

`TileTreeOps` (120 lines and its tests), `CommandAliasResolver.ShouldUsePty` and `IsKnownAlias`,
`GitService.StageAll`, `GetConflictFile`, `EditRebaseTodo`, `ConnectionProfileService.DetectWslDistrosAsync` with
`WslCli.ListDistrosAsync` and `ParseDistroList`, `DesktopStopNames.IsJournalAttachment`, `PathDialect.PathEquals`,
`LocalServerDiscovery.StopRunning`, `PowerShellHost.HasRemoteRunspace`, `ConsolePrompt.HasSecureField`, and the
window backend members in the appendix.

`LocalDesktopBackend` is built only by two constructors that only tests call. Removing it means a test double in
those tests, so it is worth doing only if the tests get simpler.

The window also writes its old terminals to the table `pty_sessions` when it closes; no product code reads them.
The writing can go. The table and what is stored in it stay.

### A8. Command line tool, scripts, pictures and fixtures

- `tools/bctl`: `startOperation`, `pqAskEnv`, and `openSystem`, which only its own comment names.
- `scripts/start-backend.sh`, `scripts/e2e-dev.sh`, `scripts/e2e-dev.ps1`, `start-beagle.sh`, `run.ps1`: replaced by
  `tman`. `scripts/build-e2e.ps1` names the last two in a list.
- `assets/icon/beagle-term-1.jpg` to `-6.jpg` (about 770 KB).
- `tests/BeagleTerm.Tests/Fixtures/claude`, `claude-quick-exit*`, `mock-claude.*`, `WslScripts/Test-Environment.ps1`,
  `tests/playwright/fixtures/ssh/generate-keys.sh`: no test names them.

### A9. Documentation of things that are gone

- `docs/stories/session-user-stories.md` (2,323 lines, on the public site): a draft from March that describes
  messages and classes that no longer exist.
- `docs/api/messages.md`, `docs/api/overview.md`, `docs/features/ui-actions.md`: the messages of A3 and A4, and the
  SDKs described as clients of the control socket.
- `docs/features/terminal-socket-protocol.md` names the wrong protocol file.

## B: decided by the product owner

| | What | How it is reached | The newer way |
|---|---|---|---|
| B1 | The Attach Session dialog, and the old terminal path only it still uses (about 4,000 lines) | right-click on a desktop | the sidebar and the dock |
| B2 | `/sessions`, `/ls`, `/attach`, `/fg`, `/detach`, `/kill`, `/rename`, `/bg` | typed | Go to, the sidebar, the dock |
| B3 | The process picker | Shift+Alt+P, the ⋯ menu | Go to |
| B4 | The Widget plugins panel | the ⋯ menu, the leader key | Settings › Add-ons |
| B5 | The terminal SDKs in `sdk/` (15,361 lines) | published in this repository | `bctl` and its MCP tools |
| B6 | The "Server Ready" notice read from terminal output | cannot appear for a terminal opened today | none |

The product owner decided on 29 December 2026:

| | Decision |
|---|---|
| B1 | remove the dialog, then the terminal path behind it |
| B2 | remove all eight commands |
| B3 | remove the picker |
| B4 | remove the panel; Rescan and the plugin's version move to Settings › Add-ons |
| B5 | remove the SDKs and their pages |
| B6 | drop the notice and the rules that read terminal output for it |

## C: looks old, stays

| What | Why |
|---|---|
| Database migrations, `pty_sessions`, `desktop_pty_sessions` | an upgrade from an older version, and stored user data |
| `LegacyCopilotChat`, `LegacyCopilotTranscripts`, `copilot:transcript` | show chats people have stored |
| Fallbacks for an older session server | a person can keep an older server running, and a host may be behind |
| `sm.markCleared`, `paste.saveImage` in the session server | the windows of the 1.2.0 betas send them |
| `ps.getChildren`, `ps.getCompletions`, `ps.resolveEditor` | the window of 1.1.0 contains them; look again after the next stable release |
| `net.listeners`, `post.wait`, `secret.revoke`, `service.attach`, `operation.subscribe`, `acp.detach`, `fleet.unsubscribe`, `browser.unwatch` | no caller here, but an outside program may use them; `service.attach` and `secret.revoke` are documented |
| `ClaudeTurnMapper` | shipped ahead of the `/claude` turn fold, a follow-up in `docs/design/agent-chat-improvements.md` |
| `ui:pref:delete`, `list`, `rekey` | written for the left rail design; decide when that work ends |
| Window plugins | extended by `docs/design/plugin-architecture.md`, not replaced |
| Fleet code in the core | moves to a plugin under its own plan |
| `/acp gemini`, `/acp goose` | kept on purpose for people who type them |
| `BEAGLE_BRIDGE_FASTPATH` | a switch for finding a fault without a new build |
| The `beaglectl` name and old socket folders | installs and terminals already running |
| `closeAllSessions`, `perf:*`, `telemetry:e2eReset`, `StoreDebug` (`#store-debug`) | the browser tests use them |
| `scripts/dev-build.ps1` | the only build with `-Watch` outside `tman` |
| `SessionStore` readers used by tests only, such as `GetDesktopProcess` | they are how the tests read what was stored |
| The connection picker and the "New session" picker | the planned single command window per desktop decides them |
| The PowerShell and bash selector in the command bar | has its own work |

## Covered

The Svelte page and the phone client, the window backend, the session server, the shared .NET projects, `bctl`
with its MCP tools and skills, the SDKs, scripts, `assets`, tests and fixtures, and `docs`. All database tables were
checked for a reader and a writer.

## Not covered

- Nothing was built or run. Each removal proves itself with a build and its tests.
- Database columns, and the stored preference keys one by one.
- Each `BEAGLE_*` variable. The switches in use were sampled, and none was found stuck on or off except the one in C.
- The settings pages, context menus and phone screens one by one, beyond the checks for unused names and messages.
- `src/BeagleTerm.PtyHost`, `src/BeagleTerm.Web` and `Tbl` beyond unused names; the records passed on in a live upgrade.
- MCP tools that repeat each other; overlap between fleet leases and allocations; `Work` and `Projects`.
- Prose in the docs that names nothing searchable; the workflows in `.github` for jobs nobody needs.
- Component properties: about 45 are never set by a caller. Only the two in A6 were checked by hand.
- About 1,280 exports are used only in their own file. The code is alive; the word `export` is not needed.

## Appendix: unused names in A6 and A7

Page, functions and values:
`getLanguageName`, `phaseLabel`, `cssFetches`, `forgetDevice`, `endSession`, `fingerprintOf`,
`systemNameBehind`, `isHostBusy`, `forgetExitResumeHint`, `recordedDesktopCount`, `DOCK_COLUMN_TYPES`,
`sameColumns`, `dockedInColumn`, `DOCK_COLLAPSED_WIDTH`, `toggleCollapsed`, `postAsker`, `parseCurl`,
`layoutCost`, `selectorKey`, `machineByNumber`, `isReadonly`, `getBindings`, `isDefaultPrompt`,
`getHealthClass`, `shouldUseProcessProtocol`, `parseClaudeOutputLines`, `resolveInputTarget`, `isBisectFound`,
`filterCommandEntries`, `computeProgressPercent`, `getPassBarWidth`, `getTestResultClass`, `getTestResultTitle`,
`isIndeterminate`, `isComplete`, `filterTree`, `clearDiagnostics`, `heldSessionCounts`, `notePlaceOf`,
`anyWaiting`, `connectWorkspace`, `attachWorkspaceSession`, `getWorkspaceConnection`, `disconnectWorkspace`,
`clearHistory`, `detectWslDistros`, `detectDockerContainers`, `getProcessConnectionState`,
`getAffectedProcessIds`, `getAffectedDesktopIds`, `getDesktopWorstState`, `desktopHasRemoteProcesses`,
`activeDesktopConnectionState`, `getCapabilities`, `registeredPluginNames`, `registeredWidgetKinds`.

Page, types:
`PtyCreatePayload`, `PtyClosedPayload`, `PtyListPayload`, `PtySessionIdPayload`, `SessionListResultPayload`,
`PtyAuthRequiredPayload`, `PtyAuthResponsePayload`, `PtyOutputPayload`, `PtyRichOutputPayload`,
`SessionRenamedPayload`, `PtyDetachedPayload`, `PtyModeChangedPayload`, `PtyResizedPayload`, `PtyResizePayload`,
`PtySessionCreatedPayload`, `PtySessionInfo`, `SessionListItem`, `ModuleSearchPayload`, `ModuleUpdatePayload`,
`ModuleImportPayload`, `ModuleRemovePayload`, `ModuleImportResultPayload`, `ModuleInstallPayload`,
`ModuleRemoveResultPayload`, `ProfileErrorPayload`, `WatchRuleListPayload`, `WatchRuleToggledPayload`,
`WatchRuleInfo`, `WidgetProps`, `DesktopModel`, `DatabaseRequestType`, `DatabaseResponseType`,
`IframeReleasePayload`.

Window backend: `AnsiParser.IsTuiIndicator`, `IsNormalModeIndicator`, `SessionReconciler.FromAgentList`,
`ReconcileIdSpace`, `ProfileWire.ConnectionKeyOf`, `ReplyScope.WithErrorType`, `BrowserProxy.ToTargetUrl`,
`SessionRuntimeProxy.AddModulePathAsync`, `RemoteConnectionBase.ShouldForceRestartAsync`,
`WorkspaceConnection.UploadNamePrefix`, `SshLoginKey.PublicKeyPath`, `SessionContextManager.HasLocalBridge`,
`SecretBroker.StoreRelay`, `WatchRuleEngine.RemoveRule`, `InMemoryForwardPolicyStore`,
`TransferMessageHandler.ResolveCollision`.
