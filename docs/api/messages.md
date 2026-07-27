---
id: messages
title: Message Protocol
sidebar_label: Message Protocol
sidebar_position: 2
description: Complete reference of all frontend/backend message types exchanged over the WebSocket transport.
---

# Message Protocol

BeagleTerm communicates between the Svelte 5 frontend and .NET backend via a WebSocket transport. Every message is a JSON object with a `type` string and optional `payload` object:

```json
{ "type": "execute", "payload": { "command": "Get-Process" } }
```

Responses from the backend follow the same shape. Error responses use `type: "error"` with `{ message: string }`.

## Terminal / Command Execution

Core command execution in the PowerShell SDK session.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `execute` | `{ command: string, sessionId?: string }` | Execute a PowerShell command |
| `cancel` | `{ sessionId?: string }` | Cancel the running command in a session |
| `getEnvironment` | *(none)* | Request environment info (cwd, git branch, etc.) |
| `getHistory` | `{ sessionId?: string }` | Get command history for a session |
| `getCompletions` | `{ input: string, cursorPosition: number, requestId?: string, sessionId?: string }` | Request tab completions |
| `getChildren` | `{ path: string, requestId?: string, sessionId?: string }` | Get child items at a filesystem path |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `terminal:started` | `{ executionId: string, command: string, sessionId: string }` | Command execution began |
| `terminal:output` | `{ executionId: string, output: OutputBlock }` | Text output block from execution |
| `terminal:object` | `{ executionId: string, obj: ObjectData }` | Rich object output from execution |
| `terminal:error` | `{ executionId: string, error: string }` | Error output from execution |
| `terminal:complete` | `{ executionId: string, exitCode: number, cancelled?: boolean }` | Execution finished |
| `terminal:cancelled` | `{ sessionId: string }` | Cancellation acknowledged |
| `terminal:clear` | `{}` | Terminal should clear its display |
| `terminal:backgrounded` | `{ executionId: string, processId: string }` | Execution moved to background |
| `environment:info` | `EnvironmentInfo` | Environment state update |
| `completions:result` | `{ requestId: string, result: CompletionResult[] }` | Tab completion results |
| `children:result` | `{ requestId: string, path: string, children: ChildItem[] }` | Filesystem children |
| `history:list` | `{ sessionId: string, history: string[] }` | Command history |

#### EnvironmentInfo Shape

```typescript
{
  user: string;
  hostname: string;
  cwd: string;
  home: string;
  gitBranch?: string;
  gitRepo?: string;
  pythonVersion?: string;
  platform: string;
  powerShellVersion: string;
}
```

## Session Management

PowerShell session lifecycle.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `createSession` | `{ name?: string }` | Create a new PowerShell session |
| `closeSession` | `{ sessionId: string }` | Close a PowerShell session |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `session:created` | `{ sessionId: string, name: string }` | Session was created |
| `session:closed` | `{ sessionId: string }` | Session was closed |

## Background Processes

Long-running command management.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `backgroundExecution` | `{ executionId: string, command: string, sessionId?: string, existingOutputs?: Output[] }` | Move a running execution to background |
| `listBackgroundProcesses` | *(none)* | List all background processes |
| `getBackgroundOutput` | `{ processId: string }` | Get buffered output for a background process |
| `killBackgroundProcess` | `{ processId: string }` | Kill a background process |
| `removeBackgroundProcess` | `{ processId: string }` | Remove a completed background process |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `background:created` | `{ processId: string, executionId: string, command: string, sessionId: string }` | Background process created |
| `background:list` | `{ processes: BackgroundProcess[] }` | List of background processes |
| `background:output` | `{ processId: string, outputs: Output[], isRunning: boolean, exitCode?: number }` | Buffered output for a process |
| `background:output:stream` | `{ processId: string, output: Output }` | Real-time output from a running process |
| `background:completed` | `{ processId: string, exitCode: number, cancelled: boolean }` | Background process finished |
| `background:killed` | `{ processId: string }` | Background process was killed |
| `background:removed` | `{ processId: string, success: boolean }` | Background process was removed |

## PowerShell Jobs

Native PowerShell job management.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `listJobs` | *(none)* | List all PowerShell jobs |
| `getJobOutput` | `{ instanceId: string }` | Get output for a job |
| `stopJob` | `{ instanceId: string }` | Stop a running job |
| `removeJob` | `{ instanceId: string }` | Remove a completed job |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `job:list` | `{ jobs: JobInfo[] }` | List of all jobs |
| `job:discovered` | `{ id: number, instanceId: string, name: string, state: string, hasMoreData: boolean, command: string, startTime: string, endTime?: string }` | New job detected |
| `job:stateChanged` | `{ instanceId: string, state: string, hasMoreData: boolean, endTime?: string }` | Job state changed |
| `job:removed` | `{ instanceId: string }` | Job removed |
| `job:outputAvailable` | `{ id: number, instanceId: string }` | New output available |
| `job:output` | `{ instanceId: string, outputs: Output[], hasMoreData: boolean, state: string }` | Job output data |
| `job:stopped` | `{ instanceId: string, success: boolean }` | Job stop acknowledged |

## PTY Sessions

Pseudo-terminal sessions for interactive programs.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `pty:create` | `{ command?: string, args?: string[], cwd?: string, cols?: number, rows?: number, sessionId?: string, environment?: Record<string, string> }` | Create a PTY session |
| `pty:input` | `{ sessionId: string, input: string }` | Send input to a PTY session |
| `pty:resize` | `{ sessionId: string, cols: number, rows: number }` | Resize a PTY session |
| `pty:background` | `{ sessionId: string }` | Background a PTY session |
| `pty:foreground` | `{ sessionId: string }` | Foreground a PTY session |
| `pty:close` | `{ sessionId: string }` | Close a PTY session |
| `pty:closeAll` | *(none)* | Close all PTY sessions |
| `pty:list` | *(none)* | List all PTY sessions |
| `pty:analyzeCommand` | `{ command: string, requestId?: string }` | Analyze whether a command needs PTY mode |
| `pty:iframe:postMessage` | `{ sessionId: string, data: any }` | Forward a postMessage to a terminal socket client |
| `pty:iframe:release` | `{ sessionId: string }` | Release iframe from frontend side |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `pty:created` | `{ sessionId: string, command: string, pid: number, cols: number, rows: number, cwd: string }` | PTY session created |
| `pty:sessionCreated` | `{ sessionId: string, command: string, pid: number }` | PTY session created (event-driven) |
| `pty:output` | `{ sessionId: string, data: string }` | Raw PTY output data |
| `pty:richOutput` | `{ sessionId: string, data: string }` | ANSI-stripped output for hybrid rendering |
| `pty:exited` | `{ sessionId: string, exitCode: number }` | PTY session exited |
| `pty:resized` | `{ sessionId: string, cols: number, rows: number }` | Resize acknowledged |
| `pty:backgrounded` | `{ sessionId: string, command: string, pid: number, isRunning: boolean }` | PTY session backgrounded |
| `pty:foregrounded` | `{ sessionId: string, command: string, pid: number, isRunning: boolean }` | PTY session foregrounded |
| `pty:closed` | `{ sessionId: string }` | PTY session closed |
| `pty:allClosed` | `{}` | All PTY sessions closed |
| `pty:modeChanged` | `{ sessionId: string, mode: string, reason: string }` | Terminal mode changed (e.g., "raw", "hybrid") |
| `pty:list` | `{ sessions: PtySessionInfo[] }` | List of PTY sessions |
| `pty:analyzeCommand:result` | `{ requestId: string, command: string, requiresInteraction: boolean, recommendPty: boolean, reason: string, commandName: string, missingParameters: string[], canBypassWithConfirm: boolean }` | Command analysis result |
| `pty:iframe:request` | `{ sessionId: string, mode: string, content?: string, url?: string, title?: string }` | Terminal socket client requests iframe |
| `pty:iframe:release` | `{ sessionId: string }` | Iframe released |
| `pty:iframe:message` | `{ sessionId: string, data: any }` | PostMessage from terminal socket client |

## Claude CLI

Claude Code CLI session management.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `claude:create` | `{ args?: string[], cwd?: string, sessionId?: string, initialPrompt?: string }` | Create a Claude CLI session |
| `claude:input` | `{ sessionId: string, content: string }` | Send input to a Claude session |
| `claude:close` | `{ sessionId: string }` | Close a Claude session |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `claude:created` | `{ sessionId: string, pid: number }` | Claude session created |
| `claude:output` | `{ sessionId: string, data: string }` | Output from Claude session |
| `claude:exited` | `{ sessionId: string, exitCode: number }` | Claude session exited |
| `claude:closed` | `{ sessionId: string }` | Claude session closed |

## GitHub Copilot

Copilot SDK integration (StreamJsonRpc over stdio).

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `copilot:create` | `{ initialPrompt?: string, model?: string }` | Create a Copilot session |
| `copilot:input` | `{ sessionId: string, content: string }` | Send a message to Copilot |
| `copilot:close` | `{ sessionId: string }` | Close a Copilot session |
| `copilot:abort` | `{ sessionId: string }` | Abort current Copilot request |
| `copilot:listModels` | *(none)* | List available Copilot models |
| `copilot:authStatus` | *(none)* | Check Copilot authentication status |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `copilot:created` | `{ sessionId: string }` | Copilot session created |
| `copilot:delta` | `{ sessionId: string, content: string }` | Streaming text delta from Copilot |
| `copilot:reasoning` | `{ sessionId: string, content: string }` | Reasoning/thinking delta |
| `copilot:idle` | `{ sessionId: string }` | Copilot finished processing (idle) |
| `copilot:exited` | `{ sessionId: string }` | Copilot session exited |
| `copilot:closed` | `{ sessionId: string }` | Copilot session closed |
| `copilot:error` | `{ sessionId: string, error: string }` | Error in Copilot session |
| `copilot:toolStart` | `{ sessionId: string, toolCallId: string, toolName: string, args: string }` | Tool execution started |
| `copilot:toolComplete` | `{ sessionId: string, toolCallId: string, toolName: string, result: string }` | Tool execution completed |
| `copilot:compactionStart` | `{ sessionId: string }` | Context compaction started |
| `copilot:compactionComplete` | `{ sessionId: string }` | Context compaction completed |
| `copilot:inputRequest` | `{ sessionId: string, question: string }` | Copilot is requesting user input |
| `copilot:models` | `{ models: { id: string, name: string }[] }` | Available models list |
| `copilot:authStatus` | `{ status: string, isAuthenticated: boolean }` | Authentication status |

## Git Operations

Git staging, stash, tags, blame, bisect, and more.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `git:stage` | `{ paths?: string[], path?: string }` | Stage files |
| `git:unstage` | `{ paths?: string[], path?: string }` | Unstage files |
| `git:stageHunk` | `{ patch: string }` | Stage a specific diff hunk |
| `git:commit` | `{ message: string, amend?: boolean }` | Create a commit |
| `git:statusRefresh` | `{}` | Refresh git status |
| `git:diff` | `{ path?: string, staged?: boolean }` | Get diff for file(s) |
| `git:blame` | `{ path: string, startLine?: number, endLine?: number }` | Get git blame |
| `git:stash:list` | `{}` | List stash entries |
| `git:stash:show` | `{ index?: number }` | Show stash diff |
| `git:stash:push` | `{ message?: string, includeUntracked?: boolean }` | Push to stash |
| `git:stash:pop` | `{ index?: number }` | Pop from stash |
| `git:stash:drop` | `{ index?: number }` | Drop a stash entry |
| `git:stash:apply` | `{ index?: number }` | Apply a stash entry |
| `git:reflog` | `{ count?: number }` | Get reflog entries (default: 50) |
| `git:tag:list` | `{}` | List tags |
| `git:tag:create` | `{ name: string, message?: string, hash?: string }` | Create a tag |
| `git:tag:delete` | `{ name: string }` | Delete a tag |
| `git:commitDetail` | `{ hash: string }` | Get commit detail |
| `git:bisect:start` | `{ bad: string, good: string }` | Start git bisect |
| `git:bisect:good` | `{}` | Mark current commit as good |
| `git:bisect:bad` | `{}` | Mark current commit as bad |
| `git:bisect:skip` | `{}` | Skip current commit |
| `git:bisect:reset` | `{}` | Reset bisect |
| `git:bisect:status` | `{}` | Get bisect status |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `git:stage:result` | `{ success: boolean, error?: string }` | Stage operation result |
| `git:unstage:result` | `{ success: boolean, error?: string }` | Unstage operation result |
| `git:stageHunk:result` | `{ success: boolean, error?: string }` | Stage hunk result |
| `git:commit:result` | `{ success: boolean, output?: string, error?: string }` | Commit result |
| `git:statusRefresh:result` | `{ branch: string, trackingBranch?: string, ahead: number, behind: number, staged: FileStatus[], unstaged: FileStatus[], untracked: string[], hasConflicts: boolean }` | Git status |
| `git:diff:result` | `{ files: DiffFile[], stats: DiffStats }` | Diff result |
| `git:blame:result` | `{ path: string, lines: BlameLine[], authors: string[] }` | Blame result |
| `git:stash:list:result` | `{ entries: StashEntry[] }` | Stash entries |
| `git:stash:show:result` | `{ files: DiffFile[], stats: DiffStats }` | Stash diff |
| `git:stash:push:result` | `{ success: boolean, error?: string }` | Stash push result |
| `git:stash:pop:result` | `{ success: boolean, error?: string }` | Stash pop result |
| `git:stash:drop:result` | `{ success: boolean, error?: string }` | Stash drop result |
| `git:stash:apply:result` | `{ success: boolean, error?: string }` | Stash apply result |
| `git:reflog:result` | `{ entries: ReflogEntry[] }` | Reflog entries |
| `git:tag:list:result` | `{ tags: Tag[] }` | Tag list |
| `git:tag:create:result` | `{ success: boolean, error?: string }` | Tag create result |
| `git:tag:delete:result` | `{ success: boolean, error?: string }` | Tag delete result |
| `git:commitDetailData` | `{ hash: string, author: string, date: string, message: string, diff: DiffResult, error?: string }` | Commit detail |
| `git:bisect:result` | `{ state?: string, log?: string, success?: boolean, error?: string }` | Bisect operation result |

## File Operations

File system actions and editor integration.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `file:openInExplorer` | `{ path: string, openParent?: boolean }` | Open path in system file explorer |
| `file:open` | `{ path: string }` | Open file with system default application |
| `file:openTerminal` | `{ path: string }` | Open a terminal at path |
| `file:read` | `{ path: string, requestId: string }` | Read file contents |
| `file:write` | `{ path: string, content: string, requestId: string }` | Write file contents |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `file:openInExplorer:result` | `{ path: string, success: boolean }` | Explorer open result |
| `file:open:result` | `{ path: string, success: boolean }` | File open result |
| `file:openTerminal:result` | `{ path: string, success: boolean }` | Terminal open result |
| `file:read:result` | `{ requestId: string, content?: string, isNew?: boolean, error?: string }` | File content |
| `file:write:result` | `{ requestId: string, success?: boolean, path?: string, error?: string }` | Write result |

## Environment Variables

System environment variable management.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `env:list` | *(none)* | List all environment variables |
| `env:set` | `{ name: string, value: string }` | Set an environment variable |
| `env:delete` | `{ name: string }` | Delete an environment variable |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `env:list:result` | `{ variables: { name: string, value: string }[] }` | All environment variables |
| `env:set:result` | `{ name: string, value: string, success: boolean }` | Set result |
| `env:delete:result` | `{ name: string, success: boolean }` | Delete result |

## Process Watching

Monitor running processes by PID.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `process:viewDetails` | `{ pid: number }` | View process details |
| `process:watch` | `{ pids: number[] }` | Start watching processes |
| `process:unwatch` | `{ pids: number[] }` | Stop watching processes |
| `process:unwatchAll` | *(none)* | Stop watching all processes |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `process:details` | `ProcessDetails` | Detailed process information |
| `process:updated` | `{ pid: number, processName: string, cpuPercent: number, workingSet: number, threadCount: number, handleCount: number }` | Process metrics update |
| `process:exited` | `{ pid: number }` | Watched process exited |
| `process:watching` | `{ pids: number[], watchedCount: number }` | Watch confirmed |
| `process:unwatched` | `{ pids: number[], watchedCount: number }` | Unwatch confirmed |
| `process:unwatchedAll` | `{ watchedCount: number }` | All unwatched |

## PowerShell Modules

Module management (install, import, update, remove, search).

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `modules:list` | *(none)* | List installed modules |
| `modules:import` | `{ name: string }` | Import a module into the session |
| `modules:install` | `{ name: string, version?: string }` | Install a module from PSGallery |
| `modules:update` | `{ name: string }` | Update an installed module |
| `modules:remove` | `{ name: string }` | Remove an installed module |
| `modules:search` | `{ query: string }` | Search PSGallery |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `modules:list:result` | `{ modules: ModuleInfo[], error?: string }` | Installed modules list |
| `modules:import:result` | `{ name: string, success: boolean, error?: string }` | Import result |
| `modules:install:result` | `{ name: string, success: boolean, installedVersion?: string, error?: string }` | Install result |
| `modules:update:result` | `{ name: string, success: boolean, newVersion?: string, error?: string }` | Update result |
| `modules:remove:result` | `{ name: string, success: boolean, error?: string }` | Remove result |
| `modules:search:result` | `{ results: SearchResult[], error?: string }` | Search results |

## Notifications

Toast notifications and watch rule engine.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `notification:dismiss` | `{ id: string }` | Dismiss a notification |
| `notification:dismissAll` | *(none)* | Dismiss all (frontend-only, no-op on backend) |
| `notification:list` | *(none)* | List recent notifications |
| `watchRule:list` | *(none)* | List watch rules |
| `watchRule:toggle` | `{ ruleId: string, enabled: boolean }` | Toggle a watch rule |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `notification:new` | `Notification` | New notification from watch rules |
| `notification:dismissed` | `{ id: string }` | Dismiss acknowledged |
| `notification:list` | `{ notifications: Notification[] }` | Recent notifications |
| `watchRule:list` | `{ rules: WatchRuleInfo[] }` | Watch rules list |
| `watchRule:toggled` | `{ ruleId: string, enabled: boolean }` | Toggle acknowledged |

## Pipe Routes

Route notifications to PTY sessions, Claude, or commands.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `pipeRoute:list` | *(none)* | List pipe routes |
| `pipeRoute:create` | `{ name: string, targetType: "pty"\|"claude"\|"command", targetSessionId?: string, commandTemplate?: string, minSeverity?: string, messageTemplate?: string }` | Create a pipe route |
| `pipeRoute:remove` | `{ routeId: string }` | Remove a pipe route |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `pipeRoute:list` | `{ routes: PipeRouteInfo[] }` | All pipe routes |
| `pipeRoute:created` | `{ id: string, name: string }` | Route created |
| `pipeRoute:removed` | `{ routeId: string }` | Route removed |

## Plugins

Plugin lifecycle management. See also [Plugin API](plugin-api.md) for the frontend widget API.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `plugins:list` | *(none)* | List all discovered plugins |
| `plugins:enable` | `{ name: string }` | Enable a plugin |
| `plugins:disable` | `{ name: string }` | Disable a plugin |
| `plugins:refresh` | *(none)* | Re-scan plugin directories |
| `plugin:<name>:<type>` | *(any)* | Custom plugin message (routed to PowerShell) |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `plugins:list:result` | `{ plugins: PluginInfo[] }` | Discovered plugins with widget metadata |
| `plugins:enable:result` | `{ name: string, success: boolean, error?: string }` | Enable result |
| `plugins:disable:result` | `{ name: string, success: boolean, error?: string }` | Disable result |
| `plugins:refresh:result` | `{ success: boolean, error?: string }` | Refresh result |
| `plugin:<name>:<type>` | *(any)* | Custom plugin response (from PowerShell) |
| `plugin:<name>:error` | `{ error: string, originalType: string }` | Plugin message error |

### Plugin Message Routing

Plugin messages use the format `plugin:<pluginName>:<messageType>`. When the backend receives such a message, it:

1. Validates the plugin exists and is enabled
2. Sets variables in the PowerShell session (`$__PluginName`, `$__PluginMessageType`, `$__PluginPayload`)
3. Fires `BeaglePluginMessage` and `BeaglePluginMessage:<pluginName>` engine events
4. PowerShell scripts respond via `Send-BeaglePluginMessage`

## Global Error

Sent when any message handler encounters an unrecoverable error.

| Type | Payload | Description |
|------|---------|-------------|
| `error` | `{ message: string }` | Error message from backend |
