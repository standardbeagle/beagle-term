# User Stories: Session Lifecycle & Thin-Client Architecture

**Status:** Draft
**Date:** 2026-03-31
**Goal:** Define all standard terminal use cases, validate that session state lives on the server (not the GUI), and generate testable acceptance criteria for each story.

---

## Architecture Invariant

Every story below must satisfy the **tmux invariant**: all session state is owned by the session server (local or remote) via `ISessionBridge`. The GUI is a thin attach/detach client. If the GUI process dies mid-operation, no session data is lost on the server.

State that must survive GUI restart:
- PTY session buffers and processes
- PowerShell runspace state (variables, functions, cwd)
- AI chat session processes and history
- Desktop layout (which processes on which desktop)
- Execution history
- Connection profiles and history

---

## 1. Local PowerShell Sessions

### US-1.1: Create a local PowerShell session on a new desktop

**As a** user opening a new desktop tab,
**I want** a PowerShell session created on the local session server,
**so that** my shell state persists even if the GUI crashes.

**Flow:**
1. User clicks "+" tab button -> empty desktop created (frontend `createDesktop()`)
2. User selects "Local" from connection picker or types a command
3. Frontend sends `createSession { sessionId, desktopId }` message
4. `TerminalExecutionHandler` routes through `SessionContextManager` -> `LocalSessionBridge` -> `SessionServer.ps.execute`
5. `SessionServer` creates a `PowerShellHost` runspace, returns session metadata
6. Frontend receives `sessionCreated` with sessionId, adds process to desktop

**Acceptance criteria:**
- [ ] `SessionServer` holds the `PowerShellHost` instance (not `MessageRouter`)
- [ ] `SessionStore.UpsertDesktopProcess()` persists the process record
- [ ] Session survives `MessageRouter.Dispose()` + reconnect
- [ ] `session.list` RPC returns the session as alive after GUI detach

**Test anchors:**
- Backend: `SessionContextIntegrationTests`, `LocalTcpSessionServerTests`
- E2E: `session-lifecycle.spec.ts` — "variables persist across commands"
- E2E: `desktop-lifecycle.spec.ts`

---

### US-1.2: Execute a PowerShell command in an existing session

**As a** user with an active PowerShell session,
**I want** to run commands that stream rich output back to my desktop,
**so that** I see structured objects (tables, widgets) rendered in real time.

**Flow:**
1. User types command, presses Enter
2. Frontend sends `execute { command, sessionId, executionId }` message
3. `TerminalExecutionHandler` enqueues on the per-session `Channel<Func<Task>>`
4. Handler calls `ISessionContext.ExecuteAsync()` -> bridge -> `SessionServer.ps.execute`
5. Server streams `ps.output` notifications (typed objects, text, errors)
6. Bridge forwards as `terminal:output`, `terminal:object`, `terminal:error` messages
7. Frontend appends to `desktop.outputStream` as rich `OutputBlock`s
8. Server sends `ps.complete` -> frontend receives `terminal:complete`

**Acceptance criteria:**
- [ ] Commands are serialized per-session (no concurrent runspace access)
- [ ] Output objects carry `__BeagleWidget` PSTypeName for widget routing
- [ ] Execution history is persisted on the server (not GUI)
- [ ] `executionId` correlates all output with the originating command
- [ ] Cancel (`cancel { executionId }`) stops the running pipeline

**Test anchors:**
- Backend: `PowerShellHostTests`, `PsRpcHandler` tests
- E2E: `execute.spec.ts`, `rich-output.spec.ts`
- Frontend unit: `desktop.test.ts`

---

### US-1.3: Tab completion in a PowerShell session

**As a** user typing a partial command,
**I want** context-aware completions (cmdlets, paths, parameters, variables),
**so that** I can discover commands and reduce typing.

**Flow:**
1. User presses Tab or triggers completion
2. Frontend sends `getCompletions { input, cursorPosition, sessionId }`
3. Routes to `SessionServer.ps.getCompletions` via bridge
4. Server runs `CommandCompletion.CompleteInput()` in the session's runspace
5. Returns completions list; frontend renders dropdown

**Acceptance criteria:**
- [ ] Completions run in the same runspace as execution (share state)
- [ ] Concurrent completion requests cancel the previous one (`_completionCtsMap`)
- [ ] Path completions resolve on the server filesystem (not GUI filesystem)
- [ ] Completions serialize with the execution queue (no runspace contention)

**Test anchors:**
- Backend: `SmartCompletionProviderTests`, `HistoryCompletionProviderTests`
- E2E: `completion.spec.ts`

---

### US-1.4: Close a PowerShell session

**As a** user done with a session,
**I want** to close it cleanly, disposing the runspace on the server,
**so that** resources are freed.

**Flow:**
1. User closes the desktop tab or sends `closeSession { sessionId }`
2. `TerminalExecutionHandler` calls `SessionContextManager.CloseSession()`
3. Bridge sends `ps.close` or session dispose to server
4. Server disposes `PowerShellHost`, removes from `_psHosts`
5. Frontend removes process from desktop, persists layout change

**Acceptance criteria:**
- [ ] Server-side `PowerShellHost` is disposed (runspace closed)
- [ ] `SessionStore.DeleteDesktopProcess()` removes persistence record
- [ ] Closing last process on a desktop does not destroy the desktop
- [ ] Multiple closes are idempotent (no double-dispose errors)

**Test anchors:**
- Backend: `SessionRobustnessTests`
- E2E: `session-lifecycle.spec.ts`

---

## 2. Local PTY Sessions

### US-2.1: Launch a TUI app in a local PTY

**As a** user running a TUI command (vim, htop, claude),
**I want** the terminal to switch to a full-screen xterm.js view backed by a server-side PTY,
**so that** the TUI app works correctly with cursor addressing and alternate screen.

**Flow:**
1. User types `/x vim file.txt` or backend detects TUI command via `ps.resolveCommand`
2. Frontend sends `pty:create { command, host, cwd, correlationId, cols, rows }`
3. `PtyMessageHandler` determines transport (local -> `LocalSessionBridge`)
4. Bridge sends `session.create { command, cols, rows }` to `SessionServer`
5. Server spawns PTY process via `Porta.Pty`, returns `{ sessionId, pid }`
6. Frontend receives `pty:created { sessionId, correlationId }`, mounts xterm.js
7. Server streams `session.output` notifications -> frontend writes to xterm
8. User input -> `pty:input { sessionId, data }` -> `session.input`

**Acceptance criteria:**
- [ ] PTY process lives on `SessionServer` (survives GUI restart)
- [ ] `correlationId` prevents cross-session output leaks
- [ ] `PtyStreamMonitor` detects rich/raw mode transitions
- [ ] `SessionStore.UpsertPtySession()` persists the session record
- [ ] Terminal resize (`pty:resize`) propagates to server PTY fd
- [ ] Exit captures xterm buffer as `XtermSnapshot` in the output stream

**Test anchors:**
- Backend: `PtySessionIntegrationTests`, `SessionBridgeTests`
- E2E: `pty.spec.ts` — "/x pwsh launches PTY"
- Frontend unit: `pty-setup.test.ts`

---

### US-2.2: Background and foreground a PTY session

**As a** user running multiple processes in one desktop,
**I want** to background a PTY (Ctrl+Z or UI button) and foreground it later,
**so that** I can multitask within a single workspace.

**Flow:**
1. User backgrounds: frontend sends `pty:background { sessionId }`
2. `PtyMessageHandler` marks session as backgrounded
3. Desktop process state changes to `backgrounded`, xterm view hides
4. User foregrounds: `pty:foreground { sessionId }`
5. Frontend re-attaches xterm, sets `foregroundProcessId`

**Acceptance criteria:**
- [ ] Backgrounding does NOT kill the server-side PTY process
- [ ] Output continues to accumulate on the server while backgrounded
- [ ] Re-foregrounding replays buffered output
- [ ] Desktop `foregroundProcessId` updates correctly in both directions
- [ ] `_backgroundedPtySessions` tracking is consistent

**Test anchors:**
- E2E: `pty-desktop-switch.spec.ts`
- E2E: `background.spec.ts`
- Backend: `PtySessionManager.SessionDetached` event tests

---

### US-2.3: Detach and reattach a PTY session

**As a** user who wants sessions to survive GUI restarts,
**I want** to detach from a PTY session and reattach later,
**so that** long-running processes continue uninterrupted.

**Flow:**
1. User closes desktop or GUI shuts down -> `pty:detach { sessionId }`
2. `PtySessionManager.DetachAllSessions()` on `MessageRouter.Dispose()`
3. Sessions saved to `SessionStore.UpsertPtySession()` with state=detached
4. On restart, `session:list` shows detached sessions
5. User reattaches: `pty:create { attach: sessionId }` or `connection:attach`
6. Bridge sends `session.attach` -> server re-streams output from buffer

**Acceptance criteria:**
- [ ] Detached sessions are persisted in SQLite (`pty_sessions` table)
- [ ] Server-side PTY process continues running after GUI disconnect
- [ ] Reattach replays scroll buffer from server
- [ ] `session.list` RPC returns detached sessions with correct state
- [ ] Session reconciliation (`session:reconciled`) identifies alive/lost/exited sessions

**Test anchors:**
- Backend: `SessionReconciliationTests`, `RemoteSessionParityTests`
- Backend: `WslDaemonSurvivalTests`
- E2E: `session-lifecycle.spec.ts`
- Frontend unit: `connection.test.ts`

---

### US-2.4: PTY session exits

**As a** user whose TUI app has finished (exit, process complete),
**I want** the terminal to return to the command prompt and show an exit summary,
**so that** I can see the exit code and continue working.

**Flow:**
1. PTY process exits -> server sends `session.exited { sessionId, exitCode }` notification
2. Bridge forwards as `pty:exited { sessionId, exitCode }`
3. Frontend captures terminal buffer as `XtermSnapshot` in output stream
4. PTY view hides, command input reappears
5. Desktop process state set to `exited`

**Acceptance criteria:**
- [ ] Deferred exit handling if `pty:exited` arrives before `pty:created` is sent
- [ ] `XtermSnapshot` includes command name, duration, exit code, ANSI buffer
- [ ] Output stream block is collapsible (shows summary, expandable to full capture)
- [ ] Desktop process list removes the exited entry (or marks it)
- [ ] Non-zero exit code shown prominently

**Test anchors:**
- E2E: `pty.spec.ts` — "/x pwsh then exit returns to main command input"
- Frontend unit: `desktop.test.ts`
- Backend: `PtyExitEventArgs`, `_deferredPtyExits` handling

---

## 3. Remote Sessions (SSH)

### US-3.1: Connect to a remote host via SSH

**As a** user wanting to work on a remote machine,
**I want** to connect via SSH and get a session that behaves identically to local,
**so that** I can use the same terminal features on remote hosts.

**Flow:**
1. User selects an SSH profile or types `ssh://user@host` in connection picker
2. Frontend sends `workspace:connect { host: "workspace://user@host", correlationId }`
3. `WorkspaceMessageHandler` parses URI into `TransportConfig`
4. `WorkspaceConnectionManager` establishes SSH connection
5. Auto-deploys `SessionServer` binary to remote if needed
6. Creates remote `SessionBridge` over SSH exec channel (stdin/stdout)
7. Bridge health check (`health` RPC) validates server is running
8. Frontend receives `workspace:connected { connectionKey, sessionId }`
9. Remote `SessionServer` handles all ps.*, session.*, file.* RPCs

**Acceptance criteria:**
- [ ] All RPC methods work identically over SSH bridge (ps.execute, session.create, etc.)
- [ ] File operations (`/view`, `/edit`) use remote filesystem via `file.read`/`file.write`
- [ ] Tab completion resolves remote paths (not local paths)
- [ ] Environment info (`getEnvironment`) reflects remote host
- [ ] Connection profile saved in `SessionStore.UpsertConnectionProfile()`
- [ ] Connection history entry added on successful connect

**Test anchors:**
- Backend: `SshBridgeDisconnectTests`, `SshConnectionReproTest`
- Backend: `SshPasswordAuthTests`, `SshEd25519AuthTests`, `SshMultiAuthTests`
- Backend: `SshFilesystemTests`, `SshClaudePathIntegrationTests`
- Backend: `WorkspaceMessageHandlerTests`
- E2E: `connections.spec.ts`, `ssh-configs.spec.ts`

---

### US-3.2: SSH connection drops and auto-reconnects

**As a** user whose network connection is unstable,
**I want** the terminal to auto-reconnect to SSH and reattach my sessions,
**so that** I don't lose work when the VPN drops.

**Flow:**
1. SSH transport detects disconnect -> `Disconnected` event fires
2. `WorkspaceConnectionManager` enters reconnect loop
3. Frontend receives `connection:state-changed { state: "reconnecting", attempt, maxAttempts }`
4. Connection store updates UI (reconnecting indicator)
5. On reconnect success: bridge re-established
6. `ReconcileSessionsAsync()` queries remote `session.list`
7. Alive sessions: re-attached; exited sessions: `pty:exited` sent; lost: marked lost
8. Frontend receives `session:reconciled { alive, lost, exited }`

**Acceptance criteria:**
- [ ] Reconnect attempts have exponential backoff
- [ ] User can cancel reconnect via `connection:cancelReconnect`
- [ ] Sessions that died during disconnect are properly classified (exited vs lost)
- [ ] Reconnect preserves the same `connectionKey` (no duplicate connections)
- [ ] Desktop processes show connection status indicator during reconnect

**Test anchors:**
- Backend: `ConnectionStateChangedTests`, `SessionReconciliationTests`
- Backend: `SshBridgeDisconnectTests`
- Frontend unit: `connection.test.ts`

---

### US-3.3: Open a new PTY tab on an existing SSH connection

**As a** user connected to a remote host,
**I want** to open additional terminal sessions without re-authenticating,
**so that** I can work in multiple contexts on the same remote.

**Flow:**
1. User sends `workspace:openTab { host: "workspace://user@host", command }`
2. `WorkspaceMessageHandler` reuses existing `WorkspaceConnection` for that host
3. Connection sends `session.create` to remote `SessionServer`
4. New PTY session created on remote, `pty:created` sent to frontend
5. New process added to current desktop

**Acceptance criteria:**
- [ ] Reuses existing SSH connection (no re-auth)
- [ ] Multiple PTY sessions on same remote are independent
- [ ] Closing one remote session does not affect others on same connection
- [ ] `connections:list` shows all sessions grouped by connection

**Test anchors:**
- E2E: `connections.spec.ts`
- Backend: `WorkspaceConnectionTests`

---

## 4. Remote Sessions (WSL)

### US-4.1: Connect to a WSL distribution

**As a** user wanting to work in a Linux environment on Windows,
**I want** to connect to a WSL distro and get a full terminal session,
**so that** I can use Linux tools seamlessly.

**Flow:**
1. User selects WSL profile or types `wsl://Ubuntu`
2. Frontend sends `workspace:connect { host: "wsl://Ubuntu" }`
3. `WorkspaceMessageHandler` routes to `WslConnectionManager`
4. WSL connection spawns `wsl.exe` with stdin/stdout bridge
5. Auto-deploys `SessionServer` linux-x64 binary into WSL
6. Remote `SessionBridge` established over `wsl.exe` pipes
7. All operations route through bridge (same as SSH)

**Acceptance criteria:**
- [ ] WSL connection auto-deploys server from `session-server/linux-x64/`
- [ ] `WslConnectionManager` manages lifecycle (start/stop/reconnect)
- [ ] PowerShell commands use `pwsh` on WSL (not Windows PowerShell)
- [ ] File paths resolve in WSL filesystem
- [ ] `/claude` runs Claude CLI on WSL host, not Windows

**Test anchors:**
- Backend: `WslConnectionIntegrationTests`, `WslDaemonSurvivalTests`
- E2E: `slash-commands-wsl.spec.ts`

---

### US-4.2: WSL daemon survives GUI restart

**As a** user who restarts BeagleTerm,
**I want** my WSL sessions to still be running when I reconnect,
**so that** long-running builds continue uninterrupted.

**Flow:**
1. GUI shuts down -> detaches from WSL bridge
2. `SessionServer` process in WSL continues running (orphaned from GUI)
3. On restart, `WslConnectionManager` reconnects to existing daemon
4. Session reconciliation discovers alive sessions
5. User reattaches to existing PTY sessions

**Acceptance criteria:**
- [ ] WSL `SessionServer` does not exit when GUI disconnects
- [ ] PID file (`session-server.pid`) enables daemon discovery on reconnect
- [ ] `session.list` returns all live sessions from the daemon
- [ ] Reattached sessions show full scroll buffer

**Test anchors:**
- Backend: `WslDaemonSurvivalTests`

---

## 5. AI Chat Sessions

### US-5.1: Start a Claude chat session

**As a** user wanting AI assistance,
**I want** to launch Claude CLI as a chat session within my desktop,
**so that** Claude has access to the same working directory and context.

**Flow:**
1. User types `/claude` or selects Claude from command palette
2. Frontend sends `claude:create { correlationId, cwd, sessionId }`
3. `AiChatMessageHandler` routes through bridge -> `SessionServer.ai.create`
4. Server spawns `claude` process with cwd and pipes
5. Returns `claude:created { sessionId, pid, correlationId }`
6. Desktop gains a new process of type PTY with AI chat UI

**Acceptance criteria:**
- [ ] Claude process runs on the session server (local or remote)
- [ ] For remote sessions, Claude runs on the remote host (not GUI machine)
- [ ] `correlationId` filters creation events to the requesting desktop
- [ ] AI output streams via `ai.output` notifications -> `claude:output` messages
- [ ] Session appears in desktop process list with correct state

**Test anchors:**
- Backend: `ClaudeSessionTests`, `ClaudeSessionManagerTests`
- Backend: `AiSessionManagerTests`
- Backend: `SshClaudePathIntegrationTests`
- E2E: `slash-commands.spec.ts`

---

### US-5.2: Start an ACP agent chat (GitHub Copilot CLI, Antigravity, opencode)

**As a** user wanting GitHub Copilot (or another ACP agent's) assistance,
**I want** to launch it as a chat session with `/acp <agent>`,
**so that** I can use it within the same terminal workflow.

**Flow:**
1. User types `/acp copilot` (or `/acp agy`, `/acp opencode`, `/acp codex`, `/acp cursor`, bare `/acp`, or any ACP command line)
2. Frontend sends `acp:create { correlationId, command, sessionManagerId }`
3. The session server's `AcpAgentRegistry` adds the agent's ACP flags (`copilot --acp --stdio`)
4. The agent process is spawned on the session server and spoken to over ACP

**Acceptance criteria:**
- [ ] Agent process runs on the session server, not the GUI
- [ ] A built-in agent missing from the host fails with how to install it
- [ ] `/pilot` and `/copilot` are unknown commands (the Copilot SDK chat was removed)

**Test anchors:**
- Backend: `AcpServiceLifecycleTests`
- E2E: `acp.spec.ts`, `acp-builtin-agents.spec.ts`

---

### US-5.3: Send input to an AI chat session

**As a** user chatting with Claude or an ACP agent,
**I want** to send messages and receive streaming responses,
**so that** the conversation flows naturally.

**Flow:**
1. User types message, presses Enter
2. Frontend sends `process:input` (Claude) or `acp:input`
3. Routes via bridge -> `SessionServer.ai.input`
4. Server writes to process stdin
5. Process stdout -> `ai.output` notification -> frontend

**Acceptance criteria:**
- [ ] Input is written to the correct session's stdin
- [ ] Output streams in real time (not buffered until complete)
- [ ] Multiple AI sessions can run concurrently without cross-talk
- [ ] Session isolation: Desktop A's Claude cannot see Desktop B's Claude output

**Test anchors:**
- Backend: `ClaudeProtocolIntegrationTests`
- E2E: `slash-commands.spec.ts`

---

### US-5.4: AI chat session exits

**As a** user finishing an AI conversation,
**I want** the session to close cleanly,
**so that** resources are freed and I can start a new session.

**Flow:**
1. AI process exits (user types `/exit` or process terminates)
2. Server sends `ai.exited { sessionId, exitCode }`
3. Bridge forwards as `process:exited` (Claude) or `acp:exited`
4. Frontend updates desktop process state to `exited`

**Acceptance criteria:**
- [ ] Server-side process is killed and cleaned up
- [ ] Bridge subscription for that session is unsubscribed (`_bridgeSubscriptions`)
- [ ] Desktop process list reflects the exit
- [ ] User can immediately start a new AI session on the same desktop

**Test anchors:**
- Backend: `ClaudeSessionTests.Exited_FiresWhenProcessExitsNaturally`
- Backend: `AiSessionManagerTests`

---

## 6. Desktop Layout Management

### US-6.1: Create and switch between desktops

**As a** user managing multiple workspaces,
**I want** to create, name, and switch between desktop tabs,
**so that** I can organize my work by project or task.

**Flow:**
1. User clicks "+" -> `createDesktop()` creates new desktop
2. Desktop added to `desktops[]` array, becomes active
3. User clicks another tab -> `switchDesktop(id)`
4. `activeDesktopId` changes, frontend renders new desktop's content
5. Layout change persisted via `desktop:layout-changed` message

**Acceptance criteria:**
- [ ] Desktops are persisted in `SessionStore` (survives restart)
- [ ] Switching desktops does not destroy components (state preserved)
- [ ] Empty desktops show connection picker
- [ ] Desktop names are editable
- [ ] Sort order is maintained

**Test anchors:**
- E2E: `desktops.spec.ts`, `desktop-lifecycle.spec.ts`, `desktop-persistence.spec.ts`
- E2E: `multi-desktop.spec.ts`
- Frontend unit: `desktop.test.ts`

---

### US-6.2: Close a desktop

**As a** user done with a workspace,
**I want** to close a desktop tab and have its processes cleaned up,
**so that** I don't accumulate stale sessions.

**Flow:**
1. User clicks close on desktop tab
2. `closeDesktop(id)` in store
3. All processes in desktop are closed (PTY: `pty:close`, PS: `closeSession`)
4. Desktop removed from store and persistence
5. If last desktop, create a fresh empty one

**Acceptance criteria:**
- [ ] All server-side sessions are properly closed/disposed
- [ ] `SessionStore.DeleteDesktop()` and related processes cleaned up
- [ ] Cannot close last desktop (auto-creates replacement)
- [ ] Active desktop switches to nearest neighbor

**Test anchors:**
- E2E: `desktop-lifecycle.spec.ts`
- Frontend unit: `desktop.test.ts`

---

### US-6.3: Multiple processes within a single desktop

**As a** user running several things at once,
**I want** to have multiple processes (PowerShell, PTY, AI) in one desktop,
**so that** I can monitor and switch between them.

**Flow:**
1. User starts with a PowerShell session (foreground)
2. User runs `/x htop` -> PTY session created, becomes foreground
3. PowerShell session backgrounded
4. User backgrounds htop, foregrounds PowerShell
5. Output from all processes appears in the unified output stream

**Acceptance criteria:**
- [ ] Each process has its own `sessionId` and state
- [ ] Only one process is foreground at a time
- [ ] Background processes continue running on the server
- [ ] Process taskbar shows all processes with state indicators
- [ ] Switching foreground updates `Desktop.foregroundProcessId`

**Test anchors:**
- E2E: `pty-desktop-switch.spec.ts`, `background.spec.ts`
- E2E: `desktop-isolation.spec.ts`
- Frontend unit: `desktop.test.ts`, `process-state.svelte.ts`

---

### US-6.4: Desktop layout persists across restarts

**As a** user restarting BeagleTerm,
**I want** my desktop tabs, their names, and process lists restored,
**so that** I can resume exactly where I left off.

**Flow:**
1. GUI shuts down -> `MessageRouter.Dispose()` saves all state
2. Desktop layouts written to `SessionStore` (SQLite)
3. PTY sessions detached and saved with state=detached
4. On restart, desktops loaded from SQLite
5. Detached sessions shown with "reattach" affordance

**Acceptance criteria:**
- [ ] `SessionStore.GetAllDesktops()` returns saved layout
- [ ] `SessionStore.GetProcessesForDesktop()` returns process list
- [ ] Active desktop ID is restored
- [ ] Processes reference correct connection profiles
- [ ] Stale/dead processes are marked (not blindly shown as running)

**Test anchors:**
- E2E: `desktop-persistence.spec.ts`
- Backend: `SessionStoreTests`, `DesktopRegistryTests`

---

## 7. Connection Profiles & History

### US-7.1: CRUD connection profiles

**As a** user who connects to multiple servers,
**I want** to save, edit, and delete connection profiles,
**so that** I don't have to re-enter connection details.

**Flow:**
1. Frontend sends `profile:create`, `profile:update`, `profile:delete`
2. `ProfileMessageHandler` persists via `ConnectionProfileService` -> `SessionStore`
3. Profiles include: name, transport kind, hostname, port, username, auth method, etc.
4. Frontend receives `profile:created`, `profile:updated`, `profile:deleted`

**Acceptance criteria:**
- [ ] All transport kinds supported: ssh, wsl, docker, local
- [ ] SSH profiles parse `~/.ssh/config` via `profile:import-ssh`
- [ ] WSL distros detected via `profile:detect-wsl`
- [ ] Docker containers detected via `profile:detect-docker`
- [ ] Profiles stored in SQLite (`connection_profiles` table)
- [ ] Optimistic delete with rollback on error

**Test anchors:**
- Backend: `ProfileMessageHandlerTests`, `ConnectionProfileServiceTests`
- Backend: `SessionStoreTests`
- E2E: `session-profiles.spec.ts`
- Frontend unit: `session.svelte.ts` store

---

### US-7.2: Connection history for quick reconnect

**As a** user who frequently connects to the same hosts,
**I want** recent connections shown in the connection picker,
**so that** I can reconnect with one click.

**Flow:**
1. Each successful connection adds entry to `connection_history`
2. Connection picker queries `history:recent` -> `SessionStore.GetRecentHistory()`
3. Entries sorted by `usedAt` descending
4. User selects entry -> auto-fills connection parameters -> connects

**Acceptance criteria:**
- [ ] History includes sourceKind, sourceUri, cwd, command
- [ ] Can be linked to a connection profile via `connectionProfileId`
- [ ] Recent connections appear in autocomplete suggestions
- [ ] Duplicate entries are handled (most recent wins)

**Test anchors:**
- Backend: `SessionStoreTests`
- E2E: `connections.spec.ts`
- Frontend unit: `connection-autocomplete.test.ts`

---

## 8. Background Execution

### US-8.1: Background a running command

**As a** user who started a long-running command,
**I want** to background it so I can run other commands,
**so that** I'm not blocked waiting for completion.

**Flow:**
1. User triggers background on an in-flight execution
2. Frontend sends `backgroundExecution { executionId, command, sessionId }`
3. `BackgroundExecutionHandler` creates a `BackgroundProcess` entry
4. Execution continues on server; output buffered by `BackgroundProcessManager`
5. User can check status via `listBackgroundProcesses`
6. Completion triggers notification

**Acceptance criteria:**
- [ ] Background process output is captured and retrievable
- [ ] `getBackgroundOutput { processId }` returns buffered output
- [ ] `killBackgroundProcess { processId }` terminates the server-side process
- [ ] Notification fires when background process completes
- [ ] Background panel in sidebar shows process list with status

**Test anchors:**
- E2E: `background.spec.ts`
- Backend: `BackgroundExecutionHandler` tests

---

## 9. File Operations (via Bridge)

### US-9.1: View and edit files through the session bridge

**As a** user working on remote or local files,
**I want** `/view` and `/edit` to operate on the server's filesystem,
**so that** file operations work identically regardless of connection type.

**Flow:**
1. User types `/view path/to/file`
2. Frontend sends `view:file { path, sessionId }`
3. `ViewMessageHandler` routes through bridge -> `SessionServer.file.read`
4. Server reads file from its local filesystem, returns content
5. Frontend renders in viewer overlay
6. For `/edit`: `file.write` sends modified content back to server

**Acceptance criteria:**
- [ ] File paths resolve on the server (not the GUI machine)
- [ ] No direct `File.*` calls in message handlers (bridge-only rule)
- [ ] Binary files served via `file.serve` for download
- [ ] File size limit enforced (50MB for `file.serve`)
- [ ] View/edit work identically for local, SSH, and WSL sessions

**Test anchors:**
- Backend: `FileMessageHandlerTests`, `ViewMessageHandlerTests`
- Backend: `SshFilesystemTests`
- E2E: `slash-commands.spec.ts`
- Frontend unit: `ViewerOverlay.test.ts`

---

## 10. Transfer Operations

### US-10.1: Upload and download files via session bridge

**As a** user transferring files between local and remote,
**I want** drag-and-drop upload and download commands,
**so that** file transfer is seamless.

**Flow:**
1. User drags file onto terminal or uses `/transfer` command
2. Frontend sends `transfer:upload { localPath, remotePath?, sessionId }`, `transfer:uploadTree` for a folder, or `transfer:download`
3. `TransferMessageHandler` routes through bridge
4. For uploads: the host takes the file in slices and puts it in its place when it is whole; no size cap
5. For downloads: reads from server, sends to GUI for local save
6. Progress updates streamed via `transfer:progress`

**Acceptance criteria:**
- [ ] Upload/download work for all connection types
- [ ] Progress reporting for large files
- [ ] Transfer cancellation supported
- [ ] File integrity maintained (binary-safe)

**Test anchors:**
- Backend: `TransferMessageHandlerTests`
- Frontend unit: `transfer-commands.test.ts`, `drop-upload.test.ts`

---

## 11. Environment & Shell State

### US-11.1: Environment info reflects session context

**As a** user connected to a session,
**I want** the status bar to show the correct user, hostname, cwd, and git branch,
**so that** I know where I am.

**Flow:**
1. After each command, frontend sends `getEnvironment { sessionId }`
2. Routes to `SessionServer.ps.getEnvironment`
3. Server returns user, hostname, cwd, git branch, Python version, etc.
4. Frontend updates `environmentStore`

**Acceptance criteria:**
- [ ] Environment info comes from the server (not the GUI OS)
- [ ] Git branch detection runs on server filesystem
- [ ] cwd updates after `cd` commands
- [ ] Remote sessions show remote hostname, not GUI hostname

**Test anchors:**
- E2E: `execute.spec.ts` (cwd updates)
- Frontend unit: `environment.svelte.ts`

---

## 12. Process Watching & Notifications

### US-12.1: Watch for process events and notify

**As a** user running background tasks,
**I want** notifications when processes complete or fail,
**so that** I can react promptly.

**Flow:**
1. `ProcessWatchHandler` monitors configured process patterns
2. `NotificationService` aggregates events from all managers
3. Desktop notification sent when monitored process completes
4. In-app notification appears in notification area

**Acceptance criteria:**
- [ ] Watch rules configurable via `watch:add { pattern, events }`
- [ ] Notifications include process name, exit code, duration
- [ ] Both OS-level and in-app notifications supported
- [ ] Notification history queryable

**Test anchors:**
- Backend: `NotificationHandler` tests, `ProcessWatchHandler` tests

---

## 13. Plugin System

### US-13.1: Load and execute plugin commands

**As a** user with installed plugins,
**I want** plugin commands to execute within the session context,
**so that** plugins can extend terminal functionality.

**Flow:**
1. `PluginService.ScanPlugins()` discovers installed plugins on startup
2. Plugin manifests (KDL) register commands, widgets, and converters
3. User runs plugin command -> `PluginsHandler` dispatches via `plugin:*` prefix
4. Plugin widget converter (`PluginWidgetConverter`) transforms output for rendering

**Acceptance criteria:**
- [ ] Plugins discovered from standard plugin directories
- [ ] Plugin commands execute in the current session context
- [ ] Plugin widgets render via `OutputTypeRegistry`
- [ ] Plugin errors don't crash the host session

**Test anchors:**
- Backend: `PluginWidgetConverterTests`, `ServiceInjectionTests`
- Frontend unit: various widget tests (plugin-contributed widgets)

---

## 14. Session Isolation & Security

### US-14.1: Desktop sessions are isolated from each other

**As a** user with multiple desktops,
**I want** session state to be strictly isolated between desktops,
**so that** variables, history, and output never cross-contaminate.

**Acceptance criteria:**
- [ ] Variables set in Desktop 1 are NOT accessible in Desktop 2
- [ ] Execution output from one desktop never appears in another
- [ ] PTY output routed only to the correct desktop process
- [ ] `correlationId` prevents session creation cross-talk
- [ ] Connection state changes only affect processes on the matching connection

**Test anchors:**
- E2E: `desktop-isolation.spec.ts`
- E2E: `session-lifecycle.spec.ts` — "variables set in Desktop 1 are NOT visible in Desktop 2"
- Frontend unit: `desktop.test.ts`

---

### US-14.2: SSH authentication handles multiple auth methods

**As a** user connecting to servers with different auth configurations,
**I want** SSH to try password, key, and multi-factor auth as needed,
**so that** I can connect to any server.

**Flow:**
1. `SshAuthBuilder` constructs auth methods from profile/config
2. Key-based auth: tries identity files from profile or `~/.ssh/`
3. Password auth: `CredentialPromptService` prompts user via `auth:request`
4. Multi-factor: chains methods as required
5. Frontend shows auth dialog: `auth:response { requestId, credential }`

**Acceptance criteria:**
- [ ] Ed25519, RSA, ECDSA key types supported
- [ ] Password prompting is secure (credential not logged)
- [ ] Auth cancel (`auth:cancel`) aborts connection attempt
- [ ] SSH config host aliases resolved correctly
- [ ] Multiple identity files tried in order

**Test anchors:**
- Backend: `SshPasswordAuthTests`, `SshEd25519AuthTests`, `SshMultiAuthTests`
- Backend: `SshConfigParserTests`

---

## 15. Shell Environment & Working Directory

These stories cover the fundamental expectations any user has of a terminal session — that `cd` works, that environment variables stick, that their shell profile loads, and that all of this happens on the correct machine.

### US-15.1: cd changes the working directory and it persists

**As a** user navigating the filesystem,
**I want** `cd /some/path` to change where I am, and subsequent commands to run there,
**so that** relative paths, tab completion, and git context all resolve correctly.

**Expected behavior:**
1. User runs `cd /tmp`
2. The session's cwd updates to `/tmp` on the **server side**
3. Next command (`ls`, `Get-ChildItem`, `git status`) runs in `/tmp`
4. Status bar / prompt updates to show `/tmp`
5. Tab completion for paths resolves relative to `/tmp`
6. `cd ~` returns to user's home directory
7. `cd -` returns to the previous directory (if shell supports it)
8. `cd` with no args returns to home
9. `cd` to a nonexistent path shows an error but does NOT change cwd

**SAFETY: cwd must never silently change to an unexpected directory.** If the user thinks they are in `/project/build` but the session is actually in `$HOME`, a command like `rm -rf *` deletes the wrong files. Every cwd transition must be explicit and verified — see US-15.1a.

**Acceptance criteria:**
- [ ] cwd is tracked server-side (in the PowerShellHost runspace or PTY process)
- [ ] After `cd`, the next `ps.execute` / `session.input` runs in the new directory
- [ ] `ps.getEnvironment` returns the updated cwd after each command
- [ ] Frontend prompt/status bar reflects server cwd, not GUI cwd
- [ ] `cd` works identically for local, SSH, and WSL sessions
- [ ] Relative paths (`cd ../sibling`) resolve against current server cwd
- [ ] `cd` to a directory the user lacks permission for shows an error, cwd unchanged
- [ ] cwd persists across GUI restart (session reattach resumes in same directory)

**Tests needed:**
- [ ] Integration: `cd /tmp && pwd` returns `/tmp` via bridge
- [ ] Integration: `cd` then `ls` — files match the target directory
- [ ] Integration: `cd nonexistent` — error returned, cwd unchanged
- [ ] Integration: remote session `cd` resolves on remote filesystem, not local
- [ ] E2E: run `cd`, verify status bar cwd updates
- [ ] E2E: run `cd`, run `Get-ChildItem`, verify output matches target dir
- [ ] Unit: `PowerShellHost.GetCurrentDirectory()` returns updated path after `Set-Location`

---

### US-15.1a: SAFETY — cwd must never silently fall back to an unexpected directory

**As a** user running destructive commands (`rm -rf *`, `git clean -fdx`, `del *`),
**I want** the terminal to NEVER silently change my cwd to a different directory,
**so that** I don't accidentally destroy files in the wrong location.

**This is a safety-critical story.** The most dangerous scenario in a terminal is when the user believes they are in directory A but the session is actually in directory B. Any `rm`, `git clean`, `find -delete`, or bulk write operation then hits the wrong target. This can happen when:

- The session starts and the requested cwd doesn't exist (deleted project, unmounted drive)
- A saved/restored session references a stale cwd from a previous run
- The current directory is deleted by another process while the session is active
- A reconnect/reattach resumes in a cwd that no longer exists
- A `ps.execute` call includes a stale `cwd` parameter that the client cached
- The GUI sends a cwd from its own filesystem that doesn't exist on the remote server

**Required behavior — NEVER silently redirect:**

1. **Session start with missing cwd**: If the requested cwd doesn't exist, the session MUST either:
   - Refuse to start and return an error explaining the directory doesn't exist, OR
   - Start in a clearly communicated fallback (home) with a **prominent warning** that the requested directory was not found — NOT silently
   - The warning must be visible before the user can type any command

2. **Session reattach with stale cwd**: If a detached session's persisted cwd no longer exists:
   - Same as above — warn prominently, don't silently redirect
   - Show the path that was expected vs where the session actually is

3. **cwd deleted while session is running**: If the current directory is removed externally:
   - Next command should error with "current directory does not exist" (this is standard shell behavior)
   - The session should NOT silently fall back to home or root
   - The user must explicitly `cd` to a valid directory

4. **cwd sync from client**: When `ps.execute` receives a `cwd` parameter:
   - Server MUST verify the directory exists before changing to it
   - If it doesn't exist, reject the cwd change and execute in the current directory
   - Log/warn about the mismatch — it indicates a stale client cache

5. **Remote session cwd**: When connecting to SSH/WSL:
   - The cwd must be validated on the remote filesystem, not the local one
   - A local path like `C:\Users\me\project` must not be blindly applied to a Linux remote

**Anti-patterns — NEVER DO THESE:**
- `catch { cwd = Environment.GetFolderPath(Home) }` — silent fallback after cd failure
- `if (!Directory.Exists(cwd)) cwd = "~"` — silent redirect without user notification
- Caching cwd on the frontend and trusting it without server validation
- Using `Directory.GetCurrentDirectory()` (the .NET process cwd) as a fallback

**Acceptance criteria:**
- [ ] Session start with nonexistent cwd: returns error OR starts with visible warning
- [ ] Session start warning is displayed BEFORE the command prompt is active
- [ ] Reattach with stale cwd: same error/warning behavior
- [ ] `ps.execute { cwd: "/deleted/path" }`: cwd not changed, command runs in current dir
- [ ] Frontend shows mismatch when server cwd differs from what it expected
- [ ] No code path in SessionServer, PsRpcHandler, or PowerShellHost silently swallows a cwd failure
- [ ] Remote sessions validate cwd on the remote filesystem

**Tests needed:**
- [ ] Integration: `session.create { cwd: "/nonexistent" }` — verify error or warning in response
- [ ] Integration: `ps.execute { cwd: "/deleted" }` — verify cwd unchanged, command still runs
- [ ] Integration: delete cwd externally, run `pwd` — verify error (not silent fallback)
- [ ] Integration: reattach session with stale cwd — verify warning in session output
- [ ] Unit: `PowerShellHost.SetCurrentDirectory("/nonexistent")` — verify it does NOT silently redirect
- [ ] Unit: `PsRpcHandler` cwd sync — verify directory existence check before `Set-Location`
- [ ] E2E: create session with bad cwd — verify user sees a warning before prompt
- [ ] E2E: session in `/tmp/testdir`, delete it, run `ls` — verify error not silent home listing

---

### US-15.2: Environment variables persist within a session

**As a** user setting environment variables,
**I want** `$env:FOO = "bar"` (PowerShell) or `export FOO=bar` (PTY/bash) to stick for the life of the session,
**so that** child processes and subsequent commands see my variables.

**Expected behavior:**
1. User runs `$env:MY_VAR = "hello"` in a PowerShell session
2. Subsequent `$env:MY_VAR` returns `"hello"`
3. Child processes spawned by that session inherit `MY_VAR`
4. Variable persists until session close or explicit unset
5. In PTY sessions, `export FOO=bar` followed by `echo $FOO` returns `bar`

**Acceptance criteria:**
- [ ] Environment variables live in the server-side runspace/process
- [ ] `ps.getEnvVars` RPC returns all env vars set in the session
- [ ] `ps.setEnvVar` / `ps.deleteEnvVar` RPCs modify the server-side environment
- [ ] Variables set in one session are NOT visible in another session (isolation)
- [ ] Variables survive across multiple commands within the same session
- [ ] Variables are NOT preserved across session close/reopen (they are process state)
- [ ] `$env:PATH` modifications affect which executables are found
- [ ] PTY sessions: env vars set in bash/zsh persist until the shell exits

**Tests needed:**
- [ ] Integration: set env var, read it back, verify match
- [ ] Integration: set env var in session A, verify absent in session B
- [ ] Integration: `ps.setEnvVar` then `ps.getEnvVars` — round-trip verification
- [ ] Integration: `ps.deleteEnvVar` removes the variable
- [ ] E2E: `$env:FOO = "test"; Write-Output $env:FOO` shows "test"

---

### US-15.3: PowerShell variables and functions persist within a session

**As a** user defining variables and functions,
**I want** `$myVar = 42` and `function Get-Thing { ... }` to remain available for subsequent commands,
**so that** I can build up state interactively like any normal shell.

**Expected behavior:**
1. User runs `$myData = Get-Process`
2. Next command `$myData | Where-Object CPU -gt 10` uses the saved data
3. User defines `function greet($name) { "Hello $name" }`
4. `greet "world"` returns "Hello world"
5. All state lives in the PowerShell runspace on the session server

**Acceptance criteria:**
- [ ] PowerShell runspace is long-lived (not recreated per command)
- [ ] Variables ($scalar, @array, %hashtable) persist across commands
- [ ] Function definitions persist across commands
- [ ] Aliases defined by user persist across commands
- [ ] Module imports (`Import-Module`) persist across commands
- [ ] Session variables are isolated per-desktop (different runspace per session)

**Tests needed:**
- [ ] E2E: set variable, read it in next command (already exists: `session-lifecycle.spec.ts`)
- [ ] E2E: define function, call it in next command (already exists)
- [ ] Integration: create two sessions, set var in one, verify absent in other
- [ ] Integration: `Import-Module`, verify module cmdlets available in next command

---

### US-15.4: Shell profile and rc files load on session start

**As a** user with customized shell configuration,
**I want** my `.bashrc`, `.zshrc`, PowerShell `$PROFILE`, and `.profile` to be sourced when a session starts,
**so that** my aliases, functions, PATH additions, and prompt customizations are available.

**Expected behavior — PTY sessions (bash/zsh):**
1. PTY session starts with user's login shell (from `$SHELL` or `/etc/passwd`)
2. Login shell sources `.profile` / `.bash_profile` / `.zprofile` (login shell init)
3. Interactive shell sources `.bashrc` / `.zshrc` (interactive init)
4. User's custom aliases, functions, PATH, prompt (PS1) are all active
5. This applies to local, SSH, and WSL sessions equally

**Expected behavior — PowerShell sessions:**
1. PowerShell runspace initializes with `InitialSessionState.CreateDefault()`
2. `$PROFILE` scripts should be sourced (or explicitly NOT sourced with documentation of why)
3. `PSModulePath` includes standard module locations so `Install-Module` packages work
4. On non-Windows, native aliases (ls, cat, etc.) are re-injected for rich output

**Expected behavior — SSH sessions:**
1. The remote session server spawns shells using the user's login shell
2. `ShellResolver.GetLoginShellPath()` runs the user's shell with `-lic` to source `.profile` + `.bashrc`
3. PATH from login shell is inherited by PowerShell sessions (so `git`, `node`, etc. are found)
4. Remote `.bashrc` guard (`[ -z "$PS1" ] && return`) should not prevent non-interactive PATH setup

**Acceptance criteria:**
- [ ] PTY sessions start with the user's login shell, not hardcoded `/bin/bash`
- [ ] `.bashrc` / `.zshrc` aliases are available in PTY sessions
- [ ] PATH from `.profile` / `.bash_profile` is available (tools like `nvm`, `pyenv`, `rbenv` work)
- [ ] PowerShell `PSModulePath` includes user and system module directories
- [ ] On non-Windows, login shell PATH is extracted and passed to PowerShellHost
- [ ] SSH sessions source the remote user's profile, not the GUI machine's profile
- [ ] WSL sessions source the WSL distro's user profile
- [ ] Custom prompts (PS1, starship, oh-my-zsh) render correctly in PTY mode
- [ ] Profile errors (syntax error in .bashrc) don't prevent session creation — show error, continue

**Tests needed:**
- [ ] Integration: PTY session — verify `$SHELL` matches expected login shell
- [ ] Integration: PTY session — verify a PATH-dependent tool (git) is found
- [ ] Integration: PowerShell session — verify `$env:PSModulePath` contains standard paths
- [ ] Integration: remote session — verify remote PATH includes login shell additions
- [ ] E2E: PTY session — custom alias from `.bashrc` is available
- [ ] E2E: PowerShell — `Get-Module -ListAvailable` finds standard modules

---

### US-15.5: PATH resolution finds the right executables

**As a** user running commands,
**I want** `git`, `node`, `python`, `dotnet`, and other tools to be found,
**so that** I don't have to type full paths to executables.

**Expected behavior:**
1. Session inherits PATH from the user's shell profile (see US-15.4)
2. `which git` / `Get-Command git` returns the correct path
3. Version managers (`nvm`, `pyenv`, `rbenv`, `sdkman`) modify PATH — their shims should work
4. `$env:PATH` modifications within a session take effect immediately
5. On remote sessions, PATH resolves on the remote host

**Acceptance criteria:**
- [ ] `ShellResolver.GetLoginShellPath()` extracts PATH from login shell (`-lic echo $PATH`)
- [ ] Extracted PATH is passed to PowerShellHost via `environmentVariables`
- [ ] PTY sessions inherit PATH directly from the spawned shell process
- [ ] PATH modifications mid-session affect subsequent command resolution
- [ ] `ps.resolveCommand` uses server-side PATH, not GUI PATH
- [ ] Tab completion for executables uses server-side PATH

**Tests needed:**
- [ ] Integration: `ps.resolveCommand("git")` returns a path on the server
- [ ] Integration: remote session — `ps.resolveCommand("git")` returns remote path, not local
- [ ] Integration: `ps.setEnvVar("PATH", ...)` then `ps.resolveCommand` finds new binary
- [ ] E2E: run `git --version` on local, SSH, WSL — all succeed

---

### US-15.6: Environment info updates after every command

**As a** user moving around the filesystem and changing state,
**I want** the prompt / status bar to reflect my current context after every command,
**so that** I always know where I am and what branch I'm on.

**Expected behavior:**
1. After every command completes, the session reports updated environment
2. Status bar shows: `user@hostname:~/project (main)`
3. After `cd`, cwd updates
4. After `git checkout feature`, branch updates
5. After entering a Python virtualenv, Python version updates
6. After SSH to a remote, hostname changes to the remote host

**Acceptance criteria:**
- [ ] `ps.complete` notification includes updated `cwd` after every command
- [ ] `ps.getEnvironment` returns current user, hostname, cwd, git branch, git repo, Python version, PS version, platform
- [ ] Frontend calls `getEnvironment` after each execution and updates the status bar
- [ ] Git branch detection works in subdirectories (walks up to find `.git`)
- [ ] Environment info comes from the session server, not the GUI process
- [ ] Remote sessions show remote user/hostname, not local

**Tests needed:**
- [ ] Integration: run `cd /tmp`, verify `ps.complete` has `cwd: "/tmp"`
- [ ] Integration: in a git repo, verify `ps.getEnvironment` returns branch name
- [ ] Integration: remote session — verify hostname is remote, not local
- [ ] E2E: `cd` then verify status bar shows new path
- [ ] E2E: `git checkout -b test-branch` then verify status bar shows new branch

---

### US-15.7: Working directory initializes correctly

**As a** user opening a new session,
**I want** to start in a sensible directory (home, or the project root if opened from a project),
**so that** I don't start in some random system directory.

**See US-15.1a for the safety constraint: cwd must NEVER silently fall back to an unexpected directory.** All cwd initialization failures must be visible to the user before they can type commands.

**Expected behavior:**
1. New local session starts in `$HOME` (not the .NET process CWD like `C:\Windows`)
2. Session opened from a connection profile starts in the profile's configured cwd (if any)
3. Session opened from connection history starts in the last-used cwd for that connection
4. WSL session starts in the WSL user's home directory
5. SSH session starts in the remote user's home directory
6. PTY session inherits cwd from the creating context (e.g., the PowerShell session's cwd)
7. If any requested cwd doesn't exist: start in home WITH A VISIBLE WARNING (not silently)

**Acceptance criteria:**
- [ ] PowerShellHost sets initial location to `$HOME`, not `Directory.GetCurrentDirectory()`
- [ ] PTY `session.create` accepts optional `cwd` parameter
- [ ] If cwd is specified and exists, session starts there
- [ ] If cwd is specified but doesn't exist: start in home AND emit a warning to the output stream (per US-15.1a — never silent)
- [ ] Connection profile `cwd` field is used when connecting
- [ ] `ps.execute` syncs cwd before execution only if the client's cwd exists on the server
- [ ] Stale cwd from session restore / connection history is validated before use

**Tests needed:**
- [ ] Integration: new session — `GetCurrentDirectory()` returns home, not process cwd
- [ ] Integration: `session.create { cwd: "/tmp" }` — session starts in `/tmp`
- [ ] Integration: `session.create { cwd: "/nonexistent" }` — starts in home, response includes warning
- [ ] Integration: session restore with stale cwd — warning emitted
- [ ] E2E: new desktop — first `pwd` / `Get-Location` shows home directory
- [ ] E2E: session with bad cwd — user sees warning before prompt is active

---

### US-15.8: Signals work correctly in PTY sessions

**As a** user running commands in a PTY,
**I want** Ctrl+C to interrupt, Ctrl+Z to suspend, and Ctrl+D to send EOF,
**so that** process control works like a normal terminal.

**Expected behavior:**
1. Ctrl+C sends SIGINT to the foreground process in the PTY
2. Ctrl+Z sends SIGTSTP to suspend the foreground process (if shell supports job control)
3. Ctrl+D on empty line sends EOF (closes stdin, may exit shell)
4. Ctrl+L clears the screen
5. Ctrl+\ sends SIGQUIT (core dump signal, for emergencies)
6. These work identically for local and remote PTY sessions

**Acceptance criteria:**
- [ ] Raw terminal input is forwarded byte-for-byte to the server PTY fd
- [ ] Server PTY master fd delivers signals to the child process group
- [ ] Ctrl+C during a long `find` or `grep` actually stops it
- [ ] Ctrl+C during a PowerShell command triggers cancellation
- [ ] Suspended processes can be resumed with `fg` (in bash PTY)
- [ ] Signal handling works over SSH transport (no byte mangling)

**Tests needed:**
- [ ] Integration: send Ctrl+C bytes to PTY during `sleep 100`, verify exit code reflects interrupt
- [ ] Integration: send Ctrl+D to PTY shell, verify session exits
- [ ] E2E: run long command in PTY, press Ctrl+C, verify prompt returns
- [ ] E2E: verify Ctrl+C in PowerShell rich mode cancels running command

---

### US-15.9: Terminal dimensions (rows/cols) are correct and responsive

**As a** user resizing the terminal window,
**I want** TUI apps to reflow and redraw correctly,
**so that** vim, htop, and other full-screen apps render properly.

**Expected behavior:**
1. When a PTY session is created, it gets the current terminal dimensions (cols x rows)
2. When the user resizes the window, a SIGWINCH is sent to the PTY
3. TUI apps (vim, htop, less) detect the resize and redraw
4. Line wrapping in the shell adjusts to new width
5. Dimensions are forwarded through the bridge for remote sessions

**Acceptance criteria:**
- [ ] `pty:create` includes `cols` and `rows` from the frontend's measured dimensions
- [ ] `pty:resize { sessionId, cols, rows }` forwards to `session.resize` on the server
- [ ] Server calls `pty.Resize(cols, rows)` which sends SIGWINCH to the child
- [ ] Resize events propagate through SSH/WSL bridge transparently
- [ ] Frontend debounces rapid resize events (window dragging)
- [ ] Initial dimensions are not hardcoded (reflect actual viewport size)

**Tests needed:**
- [ ] Integration: create PTY at 80x24, resize to 120x40, verify `stty size` output matches
- [ ] Integration: remote PTY resize propagates through bridge
- [ ] E2E: resize window during PTY session, verify no rendering artifacts

---

### US-15.10: Command history works within and across sessions

**As a** user pressing up-arrow to recall previous commands,
**I want** history to work the way I expect from a normal terminal,
**so that** I can efficiently recall and re-run commands.

**Expected behavior — PowerShell sessions:**
1. Up/down arrow cycles through commands run in this session
2. History persists across commands within the session
3. `Get-History` shows all commands from the current session
4. History search (Ctrl+R equivalent) works via tab completion provider

**Expected behavior — PTY sessions:**
1. Shell's native history works (bash `~/.bash_history`, zsh `~/.zsh_history`)
2. Up/down arrow handled entirely by the PTY shell (not the frontend)
3. Ctrl+R reverse search works (handled by readline/zsh in the PTY)

**Expected behavior — across sessions:**
1. PowerShell history from previous sessions is available via `ps.getHistory` RPC
2. PTY shell history persists via the shell's own history file (on the server filesystem)
3. Execution history (what commands were run, when, with what output) is queryable

**Acceptance criteria:**
- [ ] PowerShell history tracked per-session in the runspace
- [ ] `ps.getHistory` returns session command history from the server
- [ ] PTY history is the shell's responsibility (not managed by BeagleTerm)
- [ ] Frontend `HistoryHandler` queries server-side history
- [ ] History is not shared across isolated sessions (different desktops)
- [ ] Connection history (which hosts you connected to) is separate from command history

**Tests needed:**
- [ ] Integration: run 3 commands, `ps.getHistory` returns all 3
- [ ] Integration: two sessions, verify history is independent
- [ ] E2E: run command, press up arrow, verify previous command appears
- [ ] E2E: PTY session, up arrow recalls shell history

---

## 16. Remote Shell Defaults & Configuration

### US-16.1: PTY session uses the remote user's login shell

**As a** user connecting to a remote host,
**I want** the PTY session to use my configured login shell on that machine (bash, zsh, fish),
**so that** I get my normal shell experience including prompt, aliases, and keybindings.

**Expected behavior:**
1. `session.create` without an explicit `command` parameter uses the remote user's default shell
2. The default shell comes from `$SHELL` environment variable or `/etc/passwd`
3. The shell is started as a login shell (`-l` flag) so profile files are sourced
4. If the user's login shell is `/usr/bin/zsh`, they get zsh — not hardcoded bash
5. Fish, tcsh, and other shells work (not just bash/zsh)

**What goes wrong without this:**
- User has zsh with oh-my-zsh configured — gets bare bash instead, all their muscle memory breaks
- User has fish — gets bash, fish syntax doesn't work
- User's `.zshrc` has critical PATH setup for `nvm`/`pyenv` — never sourced

**Acceptance criteria:**
- [ ] `ShellResolver.GetDefaultShell()` reads `$SHELL` or falls back to `/bin/sh`
- [ ] `session.create` uses `GetDefaultShell()` when no command is specified
- [ ] Login shell flag (`-l`) is set so `.profile`/`.zprofile` are sourced
- [ ] Interactive flag (`-i`) is set so `.bashrc`/`.zshrc` are sourced
- [ ] Works for local, SSH, and WSL sessions
- [ ] If the login shell binary doesn't exist (e.g., `/usr/bin/zsh` was uninstalled), fall back to `/bin/sh` with a warning

**Tests needed:**
- [ ] Integration: `session.create {}` on a host where `$SHELL=/usr/bin/zsh` — verify zsh prompt
- [ ] Integration: verify login shell sourced `.zprofile` (check a variable only set there)
- [ ] Unit: `ShellResolver.GetDefaultShell()` returns `$SHELL` when set
- [ ] Unit: `ShellResolver.GetDefaultShell()` falls back to `/bin/sh` when `$SHELL` is unset

---

### US-16.2: PowerShell session inherits remote PATH from login shell

**As a** user running PowerShell commands on a remote host,
**I want** tools installed via `nvm`, `pyenv`, `brew`, etc. to be found,
**so that** `git`, `node`, `python` work without full paths.

**Expected behavior:**
1. Before creating a `PowerShellHost`, the server extracts PATH from the user's login shell
2. `ShellResolver.GetLoginShellPath()` runs `$SHELL -lic 'echo $PATH'`
3. The extracted PATH is passed to `PowerShellHost` via `environmentVariables`
4. Commands like `git`, `node`, `python` resolve correctly

**The `.bashrc` guard problem:**
Many `.bashrc` files start with `[ -z "$PS1" ] && return` which skips everything for non-interactive shells. If the user's PATH additions (nvm, pyenv, rbenv, brew) come AFTER this guard, `-lic` won't see them because `-c` makes the shell non-interactive even with `-i`. The `-l` flag sources `.profile`/`.bash_profile` which typically don't have this guard.

**Acceptance criteria:**
- [ ] `GetLoginShellPath()` extracts PATH from login shell
- [ ] PATH includes user-installed tool locations (`~/.nvm/`, `~/.local/bin/`, etc.)
- [ ] If login shell PATH extraction fails, fall back to system PATH (don't fail session creation)
- [ ] PATH extraction runs once per session server lifetime (cached), not per-command
- [ ] Verify that `.profile`/`.bash_profile` PATH additions are captured

**Tests needed:**
- [ ] Integration: on a host with `nvm` installed, verify `ps.resolveCommand("node")` succeeds
- [ ] Integration: verify PATH includes `~/.local/bin/` if it exists
- [ ] Unit: `GetLoginShellPath()` returns a PATH string containing standard dirs

---

### US-16.3: Remote session environment matches what you'd get with `ssh host`

**As a** user expecting BeagleTerm to work like a normal SSH client,
**I want** the remote environment to match what I'd get by running `ssh user@host`,
**so that** there are no surprises about what tools are available or what config is loaded.

**What must match:**
- `$USER`, `$HOME`, `$SHELL` — correct user identity
- `$PATH` — includes login shell additions
- `$LANG`, `$LC_*` — locale settings for correct text rendering
- `$TERM` — set to a reasonable value for TUI apps (`xterm-256color`)
- `$SSH_AUTH_SOCK` — SSH agent forwarding (if configured)
- `$DISPLAY` — X11 forwarding (if configured)
- `umask` — file creation permissions

**What BeagleTerm adds (acceptable differences):**
- `$BEAGLE_CONTROL_SOCKET`, `$BEAGLE_CONTROL_KEY` — control socket access
- `$PSHOME` — PowerShell SDK requirement
- PTY sessions should have `$TERM=xterm-256color` (not `dumb`)

**Acceptance criteria:**
- [ ] `ps.getEnvironment` returns correct `$USER`, `$HOME`, `$SHELL` from remote host
- [ ] PTY sessions have `$TERM=xterm-256color`
- [ ] PowerShell sessions have `$env:TERM` set correctly
- [ ] Locale vars (`$LANG`) inherited from remote system
- [ ] No GUI-machine environment variables leak into remote sessions

**Tests needed:**
- [ ] Integration: remote `ps.getEnvironment` — verify `$USER` matches SSH user
- [ ] Integration: remote `ps.getEnvironment` — verify `$HOME` is remote home
- [ ] Integration: PTY session — `echo $TERM` returns `xterm-256color`
- [ ] Integration: verify no Windows paths in remote `$PATH`

---

## 17. Connection Resilience & Laptop Sleep

### US-17.1: Laptop sleep and wake — local sessions survive

**As a** user who closes their laptop lid,
**I want** local sessions to survive sleep/wake without data loss,
**so that** I can resume where I left off.

**What happens during laptop sleep:**
1. OS suspends all processes (including BeagleTerm GUI and local SessionServer)
2. All processes frozen in place — no data loss, no timeouts
3. On wake, all processes resume exactly where they were
4. Local TCP connection between GUI and SessionServer survives (both processes frozen together)

**Expected behavior:**
1. Close laptop lid -> sleep
2. Open laptop lid -> wake
3. All local sessions immediately responsive — no reconnect needed
4. Running commands resume (they were frozen, not killed)
5. PTY sessions show exactly where they were (no missing output)
6. Status bar shows correct state

**Edge cases:**
- Long sleep (hours/days): local sessions should still be alive (just frozen)
- Hibernate (disk suspend): same behavior — processes restored from disk
- If local SessionServer was killed during sleep (OOM killer, OS update): GUI must detect this on wake

**Acceptance criteria:**
- [ ] Local sessions require no reconnect after sleep/wake
- [ ] No "connection lost" flicker on wake
- [ ] If local SessionServer died during sleep, GUI detects within seconds and shows error
- [ ] Running PTY processes resume output on wake
- [ ] No duplicate output (frozen output doesn't replay)

**Tests needed:**
- [ ] Integration: simulate process freeze/resume, verify session still works
- [ ] Integration: kill local SessionServer, verify GUI detects and reports error
- [ ] Manual test: laptop sleep/wake with running PTY session

---

### US-17.2: Laptop sleep and wake — remote sessions with network

**As a** user with SSH connections who closes their laptop,
**I want** remote sessions to auto-reconnect when I open the laptop back up,
**so that** I can resume remote work seamlessly.

**What happens during laptop sleep with remote connections:**
1. Laptop sleeps -> OS kills TCP keepalive timers
2. SSH connections go stale (remote host may or may not notice)
3. Laptop wakes -> stale SSH sockets detected
4. Auto-reconnect loop triggered for each dead connection
5. Remote SessionServer daemon is still running (it was never affected by local sleep)

**Expected behavior:**
1. Close laptop -> connections die silently
2. Open laptop -> within 1-5 seconds, GUI detects dead connections
3. Each dead connection shows "Reconnecting..." in status bar
4. Reconnect attempts begin with exponential backoff (1s, 2s, 4s, 8s, 16s, max 30s)
5. On successful reconnect:
   - Session reconciliation runs (`session.list` on remote daemon)
   - Alive sessions are reattached — output that accumulated while disconnected is replayed
   - Exited sessions are reported with exit code
   - Lost sessions (daemon restarted) are reported as lost
6. User can continue working with local sessions during reconnect

**Critical: output that accumulated on the remote while sleeping:**
- PTY processes continued running on the remote SessionServer
- Their output accumulated in the server's buffers
- On reattach, the scrollback buffer is replayed so the user doesn't miss anything
- For PowerShell sessions, execution results that completed during sleep must be retrievable

**Acceptance criteria:**
- [ ] Dead SSH connections detected within 5 seconds of wake
- [ ] Auto-reconnect starts without user intervention
- [ ] Reconnect attempts shown in connection state UI (attempt N, with backoff timer)
- [ ] Local sessions remain fully functional during reconnect
- [ ] On reconnect: session reconciliation runs automatically
- [ ] Alive remote PTY sessions: output replayed from server buffer
- [ ] Exited remote PTY sessions: exit code reported
- [ ] Lost sessions (daemon died): clearly reported as "session lost"
- [ ] No orphaned connection attempts (cancel old reconnect before starting new one)

**Tests needed:**
- [ ] Integration: `SessionRobustnessTests` — rapid detach/reattach survives
- [ ] Integration: disconnect bridge, reconnect, verify `session.list` returns alive sessions
- [ ] Integration: disconnect, let PTY produce output, reconnect, verify output received
- [ ] E2E: simulate connection drop, verify reconnect indicator shown
- [ ] E2E: verify local tab still works while remote tab shows "reconnecting"

---

### US-17.3: Laptop sleep and wake — remote sessions without network

**As a** user who opens their laptop on a plane or in a dead zone,
**I want** the terminal to handle the lack of network gracefully,
**so that** I can work locally and reconnect later when I have network again.

**Expected behavior:**
1. Laptop wakes with no network
2. SSH connections detected as dead
3. Reconnect attempts begin but all fail (no network)
4. After several failures, UI shows "Disconnected — no network" (not just spinning forever)
5. User can still use local sessions normally
6. Remote desktop tabs show disconnected state, not a frozen/broken UI
7. When network returns, user can manually trigger reconnect or auto-reconnect resumes

**The key UX question: how long do we keep retrying?**
- Reconnect loop runs with exponential backoff up to 30s intervals
- Reconnect is UNLIMITED (no max attempts) — matches tmux behavior
- But UI must indicate what's happening: "Reconnecting (attempt 15, next retry in 30s)"
- User can cancel reconnect at any time to stop the loop
- User can manually trigger reconnect to reset backoff and try immediately

**Acceptance criteria:**
- [ ] Reconnect loop continues indefinitely (no max attempts — `MaxAttempts: null`)
- [ ] Backoff caps at 30 seconds between attempts
- [ ] UI shows current attempt number and next retry countdown
- [ ] User can cancel reconnect (`connection:cancelReconnect`)
- [ ] User can force immediate retry (`connection:reconnect`)
- [ ] Force retry resets backoff to 0
- [ ] Local sessions are completely unaffected by remote reconnect failures
- [ ] Remote desktop tabs are not frozen — they show disconnected state and are navigable
- [ ] When network returns, next reconnect attempt succeeds and sessions are reconciled

**Tests needed:**
- [ ] Integration: verify reconnect loop uses exponential backoff (1s, 2s, 4s, 8s, 16s, 30s, 30s...)
- [ ] Integration: `CancelReconnect` stops the loop
- [ ] Integration: `TriggerReconnect` after cancel starts fresh
- [ ] Unit: `ReconnectBackoffTests` — verify timing formula
- [ ] E2E: verify cancel/retry UI buttons work

---

### US-17.4: Multiple reconnect attempts — partial success

**As a** user connected to 3 different SSH hosts,
**I want** each connection to reconnect independently,
**so that** a flaky server doesn't block me from reconnecting to healthy ones.

**Scenario:** User has 3 desktops:
- Desktop 1: local (unaffected)
- Desktop 2: SSH to server-a (healthy, reconnects on first try)
- Desktop 3: SSH to server-b (down for maintenance, all attempts fail)
- Desktop 4: SSH to server-c (slow, reconnects on 3rd attempt)

**Expected behavior:**
1. Laptop wakes -> all 3 SSH connections dead
2. All 3 reconnect loops start independently
3. server-a: reconnects in 1s, sessions reconciled, user can work immediately
4. server-b: attempts 1, 2, 3... all fail. UI shows "Reconnecting (attempt N)" with increasing backoff
5. server-c: attempts 1, 2 fail. Attempt 3 succeeds after 4s total. Sessions reconciled.
6. Desktop 1 (local) was never affected
7. Each desktop tab independently shows its connection state

**Acceptance criteria:**
- [ ] Each `connectionKey` has its own independent reconnect loop and CTS
- [ ] Successful reconnect on one connection does not affect others
- [ ] Failed reconnect on one connection does not block others
- [ ] Desktop tabs show per-connection status (not a global "disconnected" state)
- [ ] Process taskbar items show individual connection indicators
- [ ] `connection:state-changed` events are per-connectionKey

**Tests needed:**
- [ ] Integration: 2 connections, one succeeds immediately, other keeps failing — verify independent
- [ ] Unit: `WorkspaceConnectionManager` handles multiple concurrent reconnect loops
- [ ] Frontend unit: `connection.test.ts` — verify per-connection state tracking

---

### US-17.5: Reconnect succeeds but sessions died

**As a** user reconnecting after a long disconnect,
**I want** to know which sessions survived and which died,
**so that** I can restart what I need without confusion.

**Scenario:** User was disconnected for 2 hours. During that time:
- PTY running `htop` — still alive (htop doesn't exit)
- PTY running `make build` — exited with code 0 (build finished)
- PTY running `./dev-server` — exited with code 1 (crashed)
- PowerShell session — still alive (runspace persists)

**Expected behavior:**
1. Reconnect succeeds, `session.list` returns all session statuses
2. `session:reconciled` message sent with `alive`, `exited`, `lost` arrays
3. Alive sessions: reattached, output replayed
4. Exited sessions: `pty:exited` sent with exit code, desktop process marked `exited`
5. Lost sessions (not in server's list at all): marked as `lost` — maybe server restarted
6. User sees a summary: "3 sessions reattached, 1 exited (code 0), 1 exited (code 1)"

**Critical detail — the output gap:**
- `make build` ran for 30 minutes and exited. Its output is in the server's buffer.
- On reattach, the user should be able to see the build output (not just "exited with code 0")
- For PTY sessions, the scrollback buffer captures the last N lines
- For PowerShell sessions, the execution result (objects, errors) should be retrievable

**Acceptance criteria:**
- [ ] `ReconcileSessionsAsync()` queries `session.list` on remote daemon
- [ ] Alive sessions: reattached with output replay
- [ ] Exited sessions: exit code reported, output available
- [ ] Lost sessions (not in daemon's list): clearly distinguished from "exited"
- [ ] Frontend shows reconciliation summary to user
- [ ] Desktop process states updated correctly (running, exited, lost)
- [ ] Exited PTY sessions have their scrollback available for review

**Tests needed:**
- [ ] Integration: `SessionReconciliationTests` — mixed alive/exited/lost
- [ ] Integration: session exits during disconnect, verify output still retrievable after reconnect
- [ ] E2E: reconnect after disconnect with exited session — verify exit code shown

---

### US-17.6: User types during disconnect

**As a** user who doesn't realize the connection dropped,
**I want** my keystrokes to not be silently lost,
**so that** I don't accidentally execute a partial command or lose work.

**Scenario:** User is typing a command when SSH connection drops:
1. Connection drops mid-keystroke
2. User continues typing, unaware of disconnect
3. Keystrokes are sent to the bridge but fail (connection dead)

**Expected behavior:**
1. First failed send triggers connection state change to "disconnected"
2. UI immediately shows disconnect indicator (within 1 frame)
3. Keystrokes typed AFTER disconnect are buffered OR clearly rejected
4. For PowerShell rich mode: input textarea should show a disabled/disconnected state
5. For PTY mode: xterm should show a disconnected overlay (not silently eat keystrokes)
6. On reconnect: buffered keystrokes are NOT auto-sent (dangerous — context may have changed)

**Why not auto-send buffered keystrokes:**
- User may have typed `rm -rf /tmp/build` but the cwd changed during reconnect
- User may have typed a password that shouldn't be replayed
- The safe behavior is to discard and let the user re-type

**Acceptance criteria:**
- [ ] Disconnect detected within 1 second of first failed send
- [ ] UI shows disconnect state before user can type more
- [ ] PTY input during disconnect: either buffered with visible indicator or rejected
- [ ] PowerShell input during disconnect: textarea disabled or shows warning
- [ ] On reconnect: no auto-replay of typed keystrokes
- [ ] No partial command execution (half a command doesn't get sent)

**Tests needed:**
- [ ] Integration: bridge disconnect during send — verify error detected
- [ ] E2E: type during disconnect, reconnect — verify keystrokes NOT replayed
- [ ] E2E: disconnect indicator appears within 2 seconds

---

## 18. Tab State & Visibility

### US-18.1: Switching tabs preserves all state

**As a** user switching between desktop tabs,
**I want** every tab to be exactly as I left it when I switch back,
**so that** switching tabs is instant and lossless.

**What must be preserved when switching away and back:**

**PowerShell rich mode:**
- Scroll position in the output stream
- All execution blocks with their full output
- Command input text (partially typed command)
- Cursor position in the command input
- Completion dropdown state (open/closed, selected item)
- Execution render states (collapsed/expanded blocks, shrunk heights)

**PTY mode:**
- Full terminal buffer content (xterm.js scrollback)
- Scroll position within the terminal
- Cursor position
- Terminal mode (alternate screen, mouse tracking, etc.)
- Running process continues (output accumulates on server)

**AI chat mode:**
- Full conversation history
- Input text
- Scroll position
- Session state (running/exited)

**Desktop-level state:**
- Which process is foreground
- Process list in taskbar
- Connection status indicators
- Overlay state (editor, viewer, chat)

**The Svelte destruction problem:**
Svelte destroys all components when a desktop tab is hidden (`class:hidden`) and recreates them on switch-back. This means:
- DOM state is lost (dataset attributes, inline styles, scroll position)
- xterm.js Terminal instances are destroyed
- Component-local variables are lost
All persistent state MUST live in stores, not in components or DOM.

**Acceptance criteria:**
- [ ] Output scroll position restored on switch-back
- [ ] PTY terminal buffer fully restored (xterm.js serialization/deserialization)
- [ ] Partially typed command preserved in input
- [ ] Execution block collapse/expand state preserved
- [ ] Foreground process unchanged after round-trip
- [ ] No "flash of empty content" on switch-back
- [ ] No output missed during time on other tab (server buffered it)
- [ ] Process state badges (running/exited) are current, not stale

**Tests needed:**
- [ ] E2E: run command on tab 1, switch to tab 2, switch back — output still visible
- [ ] E2E: PTY on tab 1, switch to tab 2, switch back — terminal content intact
- [ ] E2E: type partial command, switch tabs, switch back — text preserved
- [ ] E2E: background PTY produces output while on other tab — output present on switch-back
- [ ] Frontend unit: `ExecutionRenderState` persists across desktop switches

---

### US-18.2: Background tab output accumulates correctly

**As a** user with multiple tabs where processes are running,
**I want** output to keep accumulating even on tabs I'm not looking at,
**so that** I don't miss build results, test output, or errors.

**Expected behavior:**
1. Tab A: running `make build` (PowerShell rich mode)
2. Switch to Tab B
3. Build finishes on Tab A while viewing Tab B
4. Switch back to Tab A: build output is complete, exit code shown

Same for PTY:
1. Tab A: running `htop` in PTY
2. Switch to Tab B
3. htop continues running, screen updates accumulate in server buffer
4. Switch back to Tab A: htop shows current state (not frozen from when you left)

**The server-side buffering contract:**
- PTY output: server buffers scrollback. On tab switch-back, xterm.js reconnects and gets current buffer state.
- PowerShell output: `ps.output` / `ps.object` / `ps.complete` messages arrive via bridge. Frontend must process them even when the target desktop is hidden.
- If the frontend only processes messages for the visible tab, hidden tabs lose output.

**Acceptance criteria:**
- [ ] PowerShell execution completes on hidden tab — output and exit code captured
- [ ] PTY output continues on server while tab is hidden
- [ ] On switch-back, PowerShell shows complete output (not truncated at switch point)
- [ ] On switch-back, PTY shows current terminal state
- [ ] Notification fires when background tab's long-running command completes
- [ ] Output stream ordering is correct (no interleaved/reordered blocks)

**Tests needed:**
- [ ] E2E: `multi-desktop.spec.ts` — run on tab 1, switch to tab 2, switch back, verify output
- [ ] E2E: PTY on tab 1, switch to tab 2, run command on tab 2, switch back — PTY still running
- [ ] Integration: send ps.output for a session, verify frontend captures it regardless of active tab

---

### US-18.3: Hidden tabs don't consume excessive resources

**As a** user with 10+ tabs open,
**I want** hidden tabs to be lightweight,
**so that** the app stays responsive.

**Expected behavior:**
1. Only the active tab has mounted Svelte components (DOM nodes)
2. Hidden tabs have NO DOM — just store state
3. xterm.js instances are destroyed when tab is hidden, recreated on switch-back
4. Server-side: all sessions stay alive regardless of tab visibility
5. Bridge messages are still processed for hidden tabs (just no DOM rendering)

**Resource considerations:**
- xterm.js Terminal instances use significant memory (~2MB per instance with scrollback)
- Destroying them on tab hide and recreating on show keeps memory bounded
- But: recreation must be fast (under 100ms) or tab switching feels laggy
- xterm.js serialization addon can save/restore buffer state efficiently

**Acceptance criteria:**
- [ ] DOM node count does not grow linearly with number of hidden tabs
- [ ] xterm.js instances destroyed on tab hide
- [ ] xterm.js restored from serialized buffer on tab show (not blank)
- [ ] Tab switch latency under 200ms even with 10 hidden tabs
- [ ] Memory usage bounded: 10 tabs shouldn't use 10x the memory of 1 tab
- [ ] Server-side sessions unaffected by tab visibility

**Tests needed:**
- [ ] E2E: open 5 tabs, switch between them — verify no degradation
- [ ] Frontend unit: verify Svelte components unmounted on tab hide
- [ ] Performance: measure tab switch latency with N tabs

---

## 19. Background Process Lifecycle

### US-19.1: Background process completes while user is elsewhere

**As a** user who backgrounded a command and is working on something else,
**I want** to be notified when the background process finishes,
**so that** I can review its output and act on the result.

**Scenario:** User starts `dotnet build` on Tab 1, backgrounds it, switches to Tab 2:
1. Build runs in background on the server
2. Output accumulates in `BackgroundProcessManager`
3. Build completes with exit code 0
4. Notification appears: "dotnet build completed (exit 0)" — visible regardless of which tab is active
5. Background sidebar shows the completed process with output available
6. User clicks the notification or sidebar entry to review full output

**Acceptance criteria:**
- [ ] Background process runs to completion on server even if tab is hidden
- [ ] `BackgroundProcessManager` captures all output (stdout, stderr, objects)
- [ ] Notification fires on completion with process name and exit code
- [ ] Notification is visible from ANY tab (not just the originating tab)
- [ ] Output retrievable via `getBackgroundOutput { processId }`
- [ ] Failed processes (non-zero exit) show error notification style
- [ ] Completed background processes are retained (not auto-cleaned) until user dismisses

**Tests needed:**
- [ ] E2E: background command, switch tabs, verify notification appears
- [ ] E2E: retrieve background output after completion
- [ ] Integration: background process completes, verify output in manager

---

### US-19.2: Multiple background processes from different tabs

**As a** user running builds on multiple projects simultaneously,
**I want** background processes from all tabs tracked in one place,
**so that** I have a unified view of all running work.

**Scenario:** User has 3 tabs, each with a backgrounded build:
- Tab 1: `dotnet build` (running)
- Tab 2: `npm test` (completed, exit 0)
- Tab 3: `cargo build` (failed, exit 1)

**Expected behavior:**
1. Background sidebar shows all 3 processes regardless of which tab is active
2. Each entry shows: command, originating tab/session, state, exit code
3. Running processes show elapsed time
4. Completed processes show duration and exit code
5. User can kill a running background process from the sidebar
6. User can view output of any background process
7. User can remove completed/failed entries from the list

**Acceptance criteria:**
- [ ] Background sidebar aggregates processes from ALL desktops
- [ ] Each process linked to its originating sessionId/desktopId
- [ ] `listBackgroundProcesses` returns all processes with state
- [ ] `killBackgroundProcess` works for running processes
- [ ] `removeBackgroundProcess` works for completed processes
- [ ] Process state updates in real-time (running -> completed)

**Tests needed:**
- [ ] E2E: background processes from 2 tabs, verify both appear in sidebar
- [ ] E2E: kill background process from sidebar
- [ ] E2E: remove completed background process

---

### US-19.3: Background PTY sessions

**As a** user who backgrounded a PTY session (htop, vim, long-running server),
**I want** the PTY to keep running in the background and be foregroundable later,
**so that** I can multitask within a single desktop.

**Expected behavior:**
1. User backgrounds a PTY session (Ctrl+Z or UI button)
2. PTY process keeps running on server (output accumulates in server buffer)
3. Desktop shows the process in the taskbar with "backgrounded" state
4. Another process (or command prompt) becomes the foreground
5. User clicks the backgrounded PTY in the taskbar -> it becomes foreground again
6. xterm.js reconnects and shows the current terminal state (not stale from when it was backgrounded)

**The output gap problem:**
- While backgrounded, the PTY process continued producing output (e.g., htop refreshing)
- The server's scrollback buffer has the current state
- On foreground: xterm.js must get the CURRENT buffer, not a stale snapshot from when it was backgrounded
- This is different from tab switching (US-18.1) because here the PTY was explicitly backgrounded within the same desktop

**Acceptance criteria:**
- [ ] Backgrounded PTY process is NOT killed
- [ ] Server continues buffering output for backgrounded sessions
- [ ] Foreground: xterm.js shows current server buffer state
- [ ] Foreground: terminal size re-synced (SIGWINCH sent if dimensions changed)
- [ ] Multiple backgrounded PTYs can exist on one desktop
- [ ] Backgrounded PTY that exits: desktop is notified, process marked `exited`
- [ ] Backgrounded PTY shows activity indicator if output received while in background

**Tests needed:**
- [ ] E2E: `pty-desktop-switch.spec.ts` — background/foreground cycle
- [ ] E2E: background PTY, run command in PowerShell, foreground PTY — content intact
- [ ] Integration: background PTY, server sends output, foreground — output present

---

### US-19.4: Background processes survive reconnect

**As a** user who had background processes running when the connection dropped,
**I want** them to still be running after reconnect,
**so that** my work wasn't lost.

**Scenario:**
1. User has backgrounded PTY (`make build`) on remote server
2. Connection drops (laptop sleep, network issue)
3. Build continues on remote server (SessionServer daemon keeps running)
4. Connection re-established
5. Session reconciliation discovers the build process
6. If still running: process reappears in background with current output
7. If finished: exit code and output available

**Acceptance criteria:**
- [ ] Remote background PTY processes survive connection drop
- [ ] `session.list` includes backgrounded sessions in reconciliation
- [ ] Running background processes: reattachable after reconnect
- [ ] Completed background processes: exit code and output available
- [ ] No duplicate entries (reconnect doesn't create a second tracker for the same process)
- [ ] Local background processes: unaffected by remote connection issues

**Tests needed:**
- [ ] Integration: background PTY, disconnect bridge, reconnect, verify session alive
- [ ] Integration: background PTY completes during disconnect, verify exit code on reconnect

---

## 20. Desktop Overview & Process Management

### US-20.1: See all processes across all desktops

**As a** user with many things running,
**I want** an overview of all processes across all desktops,
**so that** I can find and jump to what I need quickly.

**Expected behavior:**
1. Desktop overview (Ctrl+Shift+D or menu) shows all desktops as cards
2. Each card shows: desktop name, list of processes with state indicators
3. Process state: running (green), backgrounded (yellow), suspended (gray), exited (red), detached (blue)
4. Click a process -> switch to that desktop and foreground that process
5. Connection status shown per-process (connected, reconnecting, disconnected)

**Acceptance criteria:**
- [ ] Overview shows all desktops and all processes
- [ ] Process state indicators match actual state
- [ ] Connection indicators match actual connection state
- [ ] Click to navigate works
- [ ] Overview updates in real-time (process completes -> state changes)

**Tests needed:**
- [ ] E2E: open overview with 3 desktops, verify all processes shown
- [ ] E2E: process completes while overview is open — verify state updates

---

### US-20.2: Close/kill processes from process taskbar

**As a** user who wants to clean up running processes,
**I want** to close or kill processes from the desktop's process taskbar,
**so that** I can manage resources without switching to each process.

**Expected behavior:**
1. Right-click or hover on process in taskbar shows options: Foreground, Background, Close, Kill
2. Close: sends graceful exit signal (SIGHUP for PTY, pipeline stop for PowerShell)
3. Kill: sends SIGKILL (force kill, no cleanup)
4. Confirmation for Kill (it's destructive)
5. Process removal from desktop after close/kill

**Acceptance criteria:**
- [ ] Graceful close sends appropriate signal per process type
- [ ] Force kill available as fallback
- [ ] Process removed from desktop after exit
- [ ] Close on remote sessions routes through bridge
- [ ] Cannot close/kill a process that's already exited

**Tests needed:**
- [ ] E2E: close a running PTY from taskbar — verify it exits
- [ ] E2E: close a running PowerShell session — verify cleanup
- [ ] Integration: `pty:close` sends SIGHUP, process exits

---

## 21. Process State Machine

### US-21.1: Process state transitions are well-defined and enforced

**As a** developer working on session lifecycle code,
**I want** a clear, enforced state machine for process states,
**so that** impossible transitions don't corrupt desktop state.

**The state machine:**

```
                ┌──────────────────────────────────────────┐
                │                                          │
                ▼                                          │
  [created] ──► running ──► backgrounded ──► running      │
                  │              │                         │
                  │              ├──────────► detached ────┤
                  │              │                         │
                  ├──────────────┼──────────► exited       │
                  │              │              ▲          │
                  ├──► suspended ┘              │          │
                  │                             │          │
                  └──► detached ──► running ────┘          │
                                       │                  │
                                       └──────────────────┘
```

**Valid states:** `running`, `backgrounded`, `suspended`, `detached`, `exited`

**Valid transitions:**
| From | To | Trigger |
|---|---|---|
| running | backgrounded | User backgrounds process (Ctrl+Z, UI button, `pty:background`) |
| running | suspended | OS signal (SIGTSTP) in PTY |
| running | detached | GUI disconnect/shutdown, explicit `pty:detach` |
| running | exited | Process terminates (exit, crash, kill) |
| backgrounded | running | User foregrounds process (UI click, `pty:foreground`) |
| backgrounded | detached | GUI disconnect/shutdown |
| backgrounded | exited | Process terminates while backgrounded |
| suspended | running | `fg` in PTY shell, or foreground action |
| suspended | backgrounded | `bg` in PTY shell |
| suspended | exited | Process killed while suspended |
| detached | running | Reattach after GUI restart (`session.attach`) |
| detached | exited | Process exited while detached (discovered on reconnect) |

**Invalid transitions (must never happen):**
- `exited` -> anything (terminal state, irreversible)
- `detached` -> `backgrounded` (must go through `running` first — reattach then background)
- `suspended` -> `detached` (suspended is a PTY-local state, detach needs explicit action)
- Any state -> `created` (no process rebirth)

**What each state means for the user:**

| State | Server process | Output flowing | User can interact | Visible in desktop |
|---|---|---|---|---|
| running | alive | yes (to frontend) | yes | foreground or output stream |
| backgrounded | alive | yes (buffered on server) | no (no input routing) | taskbar indicator |
| suspended | alive (stopped) | no | no | taskbar indicator |
| detached | alive | yes (buffered on server) | no | "reattach" affordance |
| exited | dead | no | no | exit code in output stream |

**Acceptance criteria:**
- [ ] All state transitions go through `ctx.updateProcess()` — no direct mutation
- [ ] Backend `PtySession.State` mirrors frontend `ProcessState` values
- [ ] State persisted to `SessionStore.DesktopProcess.State`
- [ ] Frontend `ProcessTaskbar` renders correct icon/color per state
- [ ] State survives desktop switch (stored in store, not DOM)
- [ ] Invalid transitions are rejected (or at minimum logged as errors)
- [ ] `session:reconciled` correctly maps remote session states to local process states

**Tests needed:**
- [ ] Unit: state machine transition table — verify every valid transition, reject invalid
- [ ] Unit: `backgroundProcess()` sets state to `backgrounded`, selects next foreground
- [ ] Unit: `foregroundProcess()` sets state to `running`, backgrounds current foreground
- [ ] Unit: `detachPtySession()` sets state to `detached`
- [ ] Integration: PTY exits while backgrounded — verify state becomes `exited`
- [ ] E2E: full cycle — create, background, foreground, detach, reattach, exit

---

### US-21.2: Foreground/background transitions are immediate and correct

**As a** user switching between processes on a desktop,
**I want** foreground/background to happen instantly with no output loss,
**so that** process switching feels as fast as alt-tabbing windows.

**Foreground -> Background transition:**
1. Current foreground process state: `running` -> `backgrounded`
2. For PTY: `pty:background` sent to server (output stops forwarding to frontend, buffers on server)
3. Desktop `foregroundProcessId` changes to next eligible process (prefer PowerShell, then most recent)
4. If no other process: `foregroundProcessId` becomes null (empty desktop, show command input)
5. Environment info refreshes for the new foreground process

**Background -> Foreground transition:**
1. Current foreground process (if any): `running` -> `backgrounded`
2. Target process state: `backgrounded` -> `running`
3. For PTY: `pty:foreground` sent to server (output forwarding resumes, buffer replayed)
4. Desktop `foregroundProcessId` changes to target
5. xterm.js recreated with current server buffer state
6. Terminal dimensions re-synced (SIGWINCH if needed)
7. Environment info refreshes for the new foreground process

**Acceptance criteria:**
- [ ] Background sends `pty:background` to server
- [ ] Foreground sends `pty:foreground` to server
- [ ] Fallback process selection: prefer PowerShell, then most recent non-exited
- [ ] If backgrounding the only process, `foregroundProcessId` becomes null
- [ ] Output produced while backgrounded is available when re-foregrounded
- [ ] No flash of wrong content during transition
- [ ] `environmentStore.refresh()` called after every foreground change
- [ ] Layout persisted after every foreground change

**Tests needed:**
- [ ] Unit: `backgroundProcess()` — selects correct fallback, sends message
- [ ] Unit: `foregroundProcess()` — backgrounds old, foregrounds new, sends messages
- [ ] Unit: background last process — `foregroundProcessId` is null
- [ ] E2E: create PTY, background it, verify command input appears
- [ ] E2E: background then foreground PTY — terminal content intact

---

## 22. Terminal Sizing

### US-22.1: PTY sessions get correct initial dimensions

**As a** user starting a PTY session,
**I want** the terminal to have the correct number of columns and rows from the start,
**so that** TUI apps render correctly on the first frame.

**Expected behavior:**
1. Before sending `pty:create`, frontend measures the available viewport
2. `measureTerminalDimensions()` calculates cols/rows from pixel dimensions and font metrics
3. `pty:create { cols, rows }` sent to server with measured values
4. Server creates PTY with those dimensions: `PtyOptions { Cols, Rows }`
5. `$COLUMNS` and `$LINES` env vars set to match
6. First output from the shell is formatted for the correct width

**What goes wrong with wrong dimensions:**
- cols=80 but viewport is actually 120 chars wide: wasted horizontal space, lines wrap early
- cols=120 but viewport is actually 80: output wraps mid-word, tables misaligned, vim confused
- rows wrong: less/man shows wrong page size, vim has wrong screen area

**The default fallback problem:**
The code defaults to `cols: 80, rows: 24` when no measurement is provided. This is fine as a fallback but the frontend should ALWAYS measure. The fallback should only trigger if the measurement function fails (e.g., container has zero dimensions because it's not mounted yet).

**Acceptance criteria:**
- [ ] `measureTerminalDimensions()` called before every `pty:create`
- [ ] Measured dimensions passed in `pty:create` payload
- [ ] Server uses provided dimensions (not hardcoded defaults)
- [ ] `$COLUMNS` and `$LINES` match initial PTY dimensions
- [ ] Sanity bounds enforced: cols 10-200, rows 2-150 (reject outliers)
- [ ] If measurement fails, use 80x24 fallback and resize once mounted

**Tests needed:**
- [ ] Unit: `measureTerminalDimensions()` returns reasonable values for given pixel dimensions
- [ ] Unit: bounds checking rejects extreme values
- [ ] Integration: `session.create { cols: 120, rows: 40 }` — verify `stty size` returns `40 120`
- [ ] E2E: open PTY, run `stty size` — verify dimensions match viewport

---

### US-22.2: Terminal resize propagates through the full stack

**As a** user resizing the application window,
**I want** the PTY to resize accordingly so TUI apps reflow,
**so that** I get the full terminal area I'm looking at.

**The resize chain:**
1. User resizes window or drags panel divider
2. `ResizeObserver` fires on the xterm.js container
3. `fitTerminal()` recalculates cols/rows from new pixel dimensions
4. xterm.js `terminal.resize(cols, rows)` updates the local terminal
5. Frontend sends `pty:resize { sessionId, cols, rows }`
6. `PtyMessageHandler` forwards to server: `session.resize { sessionId, cols, rows }`
7. Server calls `ManagedSession.Resize(cols, rows)` -> `pty.Resize()` -> SIGWINCH
8. Child process (vim, htop, shell) receives SIGWINCH, queries new size, redraws

**Debouncing:**
Window drag produces dozens of resize events per second. The frontend debounces so:
- xterm.js local resize: immediate (so user sees content reflow)
- `pty:resize` message to server: debounced (max once per ~100ms)
- This means there's a brief period where local and remote dimensions differ
- The final resize message ensures they converge

**Acceptance criteria:**
- [ ] Resize events forwarded for all connection types (local, SSH, WSL)
- [ ] SSH bridge passes resize to remote `SessionServer` transparently
- [ ] No resize events for backgrounded PTY sessions (they resize on foreground)
- [ ] Debouncing prevents message flood during window drag
- [ ] After resize completes: `stty size` on the PTY matches the new dimensions
- [ ] xterm.js local resize is immediate (no visual delay)
- [ ] Extreme resize values rejected (bounds: 10-200 cols, 2-150 rows)

**Tests needed:**
- [ ] Integration: `session.resize { cols: 120, rows: 40 }` then `stty size` — verify match
- [ ] Integration: remote resize through SSH bridge — verify SIGWINCH received
- [ ] E2E: resize window during vim session — verify vim redraws correctly
- [ ] Unit: resize debouncing — verify only final dimensions sent

---

### US-22.3: Backgrounded PTY resizes on foreground

**As a** user who backgrounded a PTY and then resized the window,
**I want** the PTY to get the current dimensions when I foreground it,
**so that** it renders correctly for the current window size.

**Scenario:**
1. User has `htop` running in a PTY at 120x40
2. User backgrounds htop
3. User resizes window to a smaller size (80x24)
4. User foregrounds htop
5. htop should redraw for 80x24, not the stale 120x40

**Expected behavior:**
1. On foreground: frontend measures current viewport dimensions
2. Sends `pty:resize { sessionId, cols, rows }` with current dimensions
3. Server sends SIGWINCH to the PTY process
4. TUI app redraws for new size
5. This happens BEFORE or immediately after the terminal buffer is displayed

**Acceptance criteria:**
- [ ] Foreground action includes dimension re-sync
- [ ] Resize sent even if the PTY session was at different dimensions when backgrounded
- [ ] No flash of incorrectly-sized content (resize before first render, or immediate after)
- [ ] Works for both inline PTY terminals and fullscreen PTY mode

**Tests needed:**
- [ ] E2E: background PTY, resize window, foreground — verify content correctly sized
- [ ] Unit: foreground action sends resize message

---

### US-22.4: Terminal dimensions survive tab switch

**As a** user switching between desktop tabs,
**I want** PTY sessions to have correct dimensions when I switch back,
**so that** TUI apps don't render with stale sizes.

**The problem:** Svelte destroys xterm.js when a tab is hidden. On switch-back, a new xterm.js Terminal is created. Its dimensions may differ from the old one if the window was resized while on another tab.

**Expected behavior:**
1. User has PTY on Tab 1 at 120x40
2. Switch to Tab 2
3. Resize window (now viewport is 100x30)
4. Switch back to Tab 1
5. New xterm.js created, measures 100x30
6. Sends `pty:resize` to server with 100x30
7. Server sends SIGWINCH, TUI redraws for 100x30

**Acceptance criteria:**
- [ ] On tab switch-back: xterm.js recreated with current viewport dimensions
- [ ] Resize sent to server to sync dimensions
- [ ] Terminal content reflects new size (not stale from before switch)
- [ ] If window wasn't resized during switch, no unnecessary resize sent

**Tests needed:**
- [ ] E2E: PTY on tab 1, switch to tab 2, resize window, switch back — verify `stty size` correct
- [ ] Unit: tab mount sends resize if dimensions differ from last known

---

## Test Coverage Matrix

| Story | Backend Unit | Backend Integration | Frontend Unit | E2E |
|-------|:---:|:---:|:---:|:---:|
| US-1.1 Create local PS session | SessionStoreTests | LocalTcpSessionServerTests | desktop.test.ts | session-lifecycle |
| US-1.2 Execute PS command | PowerShellHostTests | PsFeatureIntegrationTests | desktop.test.ts | execute, rich-output |
| US-1.3 Tab completion | SmartCompletionProviderTests | | | completion |
| US-1.4 Close PS session | SessionStoreTests | SessionRobustnessTests | | session-lifecycle |
| US-2.1 Launch local PTY | | PtySessionIntegrationTests | pty-setup.test.ts | pty |
| US-2.2 Background/foreground PTY | | | | pty-desktop-switch, background |
| US-2.3 Detach/reattach PTY | SessionStoreTests | RemoteSessionParityTests | connection.test.ts | session-lifecycle |
| US-2.4 PTY exits | | | desktop.test.ts | pty |
| US-3.1 SSH connect | TransportConfigTests | SshConnectionReproTest | | connections, ssh-configs |
| US-3.2 SSH reconnect | ConnectionStateChangedTests | SshBridgeDisconnectTests | connection.test.ts | |
| US-3.3 SSH new tab | WorkspaceConnectionTests | | | connections |
| US-4.1 WSL connect | WslConnectionTests | WslConnectionIntegrationTests | | slash-commands-wsl |
| US-4.2 WSL daemon survival | | WslDaemonSurvivalTests | | |
| US-5.1 Claude session | ClaudeSessionTests | ClaudeProtocolIntegrationTests | | slash-commands |
| US-5.2 ACP agent session | | AcpServiceLifecycleTests | | acp, acp-builtin-agents |
| US-5.3 AI input/output | | ClaudeProtocolIntegrationTests | | slash-commands |
| US-5.4 AI exit | ClaudeSessionTests | AiSessionManagerTests | | |
| US-6.1 Desktop create/switch | | | desktop.test.ts | desktops, desktop-lifecycle |
| US-6.2 Desktop close | | | desktop.test.ts | desktop-lifecycle |
| US-6.3 Multi-process desktop | | | desktop.test.ts | pty-desktop-switch |
| US-6.4 Desktop persistence | SessionStoreTests | | | desktop-persistence |
| US-7.1 Connection profiles | ConnectionProfileServiceTests | | | session-profiles |
| US-7.2 Connection history | SessionStoreTests | | connection-autocomplete.test.ts | connections |
| US-8.1 Background execution | | | | background |
| US-9.1 File view/edit | FileMessageHandlerTests | SshFilesystemTests | ViewerOverlay.test.ts | slash-commands |
| US-10.1 File transfer | TransferMessageHandlerTests | | transfer-commands.test.ts | |
| US-11.1 Environment info | | | | execute |
| US-12.1 Process notifications | | | | |
| US-13.1 Plugins | PluginWidgetConverterTests | | | |
| US-14.1 Session isolation | | | desktop.test.ts | desktop-isolation |
| US-14.2 SSH auth | SshConfigParserTests | SshMultiAuthTests | | |
| US-15.1 cd / cwd | PowerShellHostTests | RemoteSessionParityTests | | execute |
| US-15.2 Env vars | | RemoteSessionParityTests | | session-lifecycle |
| US-15.3 PS variables/functions | | | | session-lifecycle |
| US-15.4 Shell profile loading | | | | |
| US-15.5 PATH resolution | | RemoteSessionParityTests | | |
| US-15.6 Env info updates | | | | execute |
| US-15.7 Initial cwd | PowerShellHostTests | | | |
| US-15.8 Signals (Ctrl+C etc) | | | | interactive |
| US-15.9 Terminal dimensions | | | | pty |
| US-15.10 Command history | | RemoteSessionParityTests | history.test.ts | history |
| US-16.1 Remote default shell | | | | |
| US-16.2 Remote PATH extraction | | RemoteSessionParityTests | | |
| US-16.3 Remote env matches SSH | | RemoteSessionParityTests | | |
| US-17.1 Sleep/wake local | | | | |
| US-17.2 Sleep/wake remote+net | | SessionRobustnessTests | connection.test.ts | |
| US-17.3 Sleep/wake no network | ConnectionStateChangedTests | | connection.test.ts | |
| US-17.4 Partial reconnect | ConnectionStateChangedTests | | connection.test.ts | |
| US-17.5 Reconnect + dead sessions | | SessionReconciliationTests | | |
| US-17.6 Typing during disconnect | | | | |
| US-18.1 Tab switch state | | | desktop.test.ts | multi-desktop, store-reactivity |
| US-18.2 Hidden tab output | | | | multi-desktop |
| US-18.3 Hidden tab resources | | | | |
| US-19.1 BG process completion | | | | background |
| US-19.2 Multi-tab BG processes | | | | |
| US-19.3 Background PTY | | | | pty-desktop-switch |
| US-19.4 BG process reconnect | | SessionReconciliationTests | | |
| US-20.1 Desktop overview | | | | |
| US-20.2 Process close/kill | | | | |
| US-21.1 Process state machine | | | desktop.test.ts | |
| US-21.2 Foreground/background | | | desktop.test.ts | pty-desktop-switch |
| US-22.1 Initial PTY dimensions | | | pty-setup.test.ts | pty |
| US-22.2 Resize propagation | | | | pty |
| US-22.3 Resize on foreground | | | | |
| US-22.4 Resize on tab switch | | | | |

---

## Gaps Identified

### State not yet on session server (blocked on LocalSessionBridge unification):
1. **Desktop layout** — currently persisted GUI-side in `SessionStore` (SQLite on GUI machine). Should move to session server for the tmux model.
2. **Execution history** — output blocks stored in frontend memory. Should persist on server for replay after GUI restart.
3. **AI chat sessions** — partially migrated. Local `/acp` falls back to `LocalAcpChannel` in-process when there is no bridge.

### Safety issues:
1. **Silent cwd fallback** (US-15.1a) — `SetCurrentDirectory` and `session.create` may silently redirect to home when the target dir doesn't exist. This is a data-loss risk for destructive commands.
2. **`.bashrc` guard blocks PATH extraction** (US-16.2) — `GetLoginShellPath()` may miss nvm/pyenv/rbenv PATH additions that come after `[ -z "$PS1" ] && return` in `.bashrc`.
3. **Typing during disconnect** (US-17.6) — No evidence of input buffering or rejection during disconnect. Keystrokes may be silently lost or partially sent.

### Missing test coverage:
1. No E2E test for multi-process desktop with mixed local + remote processes
2. No E2E test for GUI crash recovery (detach all sessions, restart, reattach)
3. No integration test for `BackgroundExecutionHandler` output retrieval
4. No test for concurrent AI sessions on different desktops
5. Process watch and notification system has no E2E coverage
6. Plugin command execution has no E2E coverage
7. Docker container connections have no integration or E2E tests
8. No laptop sleep/wake tests (local or remote)
9. No test for output accumulation on hidden tabs (does frontend process messages for non-active desktops?)
10. No test for PTY buffer replay after background->foreground transition
11. No test for session reconciliation with mixed alive/exited/lost sessions
12. No test for typing during disconnect (keystrokes lost or replayed?)
13. No test for remote default shell selection (verifying `$SHELL` is used)
14. No test for multiple independent reconnect loops running concurrently
15. No performance test for tab switching with many tabs

### API surface gaps:
1. `session.create` on `SessionServer` handles PTY only — no direct PS session creation via RPC (PS sessions are created implicitly by `ps.execute`)
2. No `desktop.*` RPC namespace on `SessionServer` — desktop layout is GUI-side persistence only
3. No `history.*` RPC for execution history — output stream is frontend memory only
4. `file.serve` has no streaming support for large files (50MB hard cap)
5. No RPC for querying background process output after reconnect (output is in GUI-side `BackgroundProcessManager`)
6. No notification channel for "process completed on hidden tab" that works across reconnect
