---
id: messages
title: Message Protocol
sidebar_label: Message Protocol
sidebar_position: 2
description: Reference of the main frontend/backend message types exchanged over the WebSocket transport.
---

# Message Protocol

BeagleTerm communicates between the Svelte 5 frontend and .NET backend via a WebSocket transport. Every message is a JSON object with a `type` string and optional `payload` object:

```json
{ "type": "sm:exec", "payload": { "command": "Get-Process", "sessionManagerId": "sm-1", "executionId": "exec-1", "correlationId": "c-1" } }
```

Responses from the backend follow the same shape.

**Request/reply convention.** A request may carry a `correlationId` (payload-level); every reply
and every error for that request echoes it, along with any `sessionId`, `sessionManagerId`,
`executionId`, `desktopId` and `processId` the request carried (`RequestIds`). Replies are named
`{method}:result` and failures `{method}:error` carrying `{ error: string }`, except where a
bespoke event name is documented below. The frontend's `lib/stores/rpc.ts` is the one place that
matches replies to requests; see `.claude/rules/correlation-ids.md`. Error text is allowlisted —
a handler never forwards an exception message (AGENTS.md security requirement 3).

**Removed routes.** The following message types no longer exist. Sending one is answered with the
structured `error` (`code: "unknown_type"`, see [Global Error](#global-error)):

| Removed | Replacement |
|---------|-------------|
| `execute` | `sm:exec` |
| `cancel` | `sm:cancel` |
| `getCompletions` | `sm:completions` |
| `getChildren` | `sm:children` |
| `pty:create` | `process:spawn` (the daemon's `process.*` id-space; see [Processes](#processes-pty-and-pipes)) |
| `pty:resize` | `process:resize` |
| `pty:list` | `sm:list-processes` |
| `pty:closeAll` | `closeAllSessions` |
| `pty:analyzeCommand` | `pty:resolveCommand` |
| `session:list` | `sm:list-active` (session managers) / `connection:listSessions` (remote sessions) |
| `desktop:layout-changed` (bulk replace) | granular `desktop:*` commands; `desktop:reattach` is answered by `desktop:reattached` |
| `claude:create` / `claude:input` / `claude:close` | `process:spawn` with `usePty: false` (a pipes process), `process:input`, `process:kill` |
| `watchRule:list` / `watchRule:toggle` | none — watch rules have no frontend surface |
| `pipeRoute:list` / `pipeRoute:create` / `pipeRoute:remove` | none — pipe routes have no frontend surface |

## Session Manager / Command Execution

Command execution runs in a **session manager** owned by the session server (local, WSL or SSH).
The GUI proxies `sm:*` messages to the daemon's `sm.*` RPCs and streams its notifications back.
`sessionManagerId` is assigned by `sm:connect`; on `sm:exec` and friends it may also arrive under
the historical `sessionId` spelling (`RequestIds.RoutingSessionId` accepts either).

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `sm:connect` | `{ connectionKind: "local"\|"wsl"\|"ssh", connectionUri?: string, requestedCwd?: string, sessionKey?: string, correlationId?: string }` | Create or attach a session manager |
| `sm:exec` | `{ command: string, sessionManagerId: string, executionId?: string, cwd?: string, bashMode?: boolean, routePty?: boolean, launchConfirmed?: boolean, enhance?: "enter"\|"other"\|"enhanced", correlationId?: string }` | Execute a command; output streams as `sm:output` / `sm:object`. With `routePty: true` the backend first decides whether it needs a terminal (daemon `sm.execRouted`): if so it is not run and the answer is `sm:exec:routed` instead of `sm:exec:started` — or `sm:exec:confirm` when the user must be asked first. `launchConfirmed: true` is the user's Start on that question. `enhance` names the key the user pressed on a line they typed (`enhanced`: a repeat of an enhanced run): the backend adds the stored rules and the daemon may run a view or another command instead (docs/features/enhanced-commands.md), and `sm:exec:started` / `sm:exec:routed` then carry `enhanced { ruleId, title, view }`. Absent, the line runs as written |
| `sm:enhance-preview` | `{ sessionManagerId: string, command: string, bashMode: boolean, correlationId?: string }` | What the line would do before it runs (daemon `sm.enhancePreview`, cancellable). Answers `sm:enhance-preview:result { match?: { ruleId, title, view, enter, other, unavailable? } }`; absent: no rule covers it |
| `sm:enhance-rules` | `{ sessionManagerId?: string, rules?: string, correlationId?: string }` | The enhanced-command rules as the daemon reads them, from the stored text or from `rules` (daemon `sm.enhanceRules`; nothing is stored). Answers `sm:enhance-rules:result { version, readable, enter, rules, problems, views }` |
| `sm:cancel` | `{ sessionManagerId: string, executionId?: string, force?: boolean, correlationId?: string }` | Cancel the running (or queued) command. Always answered: `sm:cancel:result` / `sm:cancel:error` |
| `sm:prompt-answer` | `{ sessionManagerId: string, promptId: string, values?: { [field: string]: string }, choices?: number[], cancel?: true, correlationId?: string }` | Answer a running command's prompt (`sm:prompt-opened`); `cancel` stops the command ("Cancelled by user at the prompt."). Daemon `sm.promptAnswer`, unordered (the command holds its manager's chain while it waits). Answered `sm:prompt-answer:result { answered, promptId }` or `sm:prompt-answer:error { code: "prompt-gone"\|"not-owner"\|"invalid" }`. Masked values are never logged and never echoed |
| `sm:list-prompts` | `{ sessionManagerId: string, correlationId?: string }` | The prompts still open on that manager's commands (daemon `sm.prompts`), for a page that reloaded while one waited. Answered `sm:prompts { sessionManagerId, prompts }` |
| `sm:completions` | `{ input: string, cursorPosition: number, requestId?: string, sessionManagerId: string }` | Tab completions |
| `sm:launch-check` | `{ sessionManagerId: string, launchConfirmed?: boolean, correlationId?: string }` | A launch that is not a command line (`/claude`, `/acp`, `/x`, `/tile`) asks whether the user must be asked first, by the rule behind `sm:exec:confirm` (daemon `sm.launchCheck`). Answers `sm:launch-check:result { confirm?: { reason, verb, cwd } }`; absent: go ahead |
| `sm:history-search` | `{ sessionManagerId: string, mode: "prefix" \| "reverse", query: string, from?: number, direction?: "backward" \| "forward", shown?: string, correlationId?: string }` | One step of the command bar's history search (↑/↓ with text typed, Ctrl+R) over the session's history, decided on its host by ps-bash's `HistorySearch` (daemon `sm.historySearch`). Answers `sm:history-search:result { count, match: { index, command, matchStart } \| null }`; pass `match.index` back as `from` to go on |
| `sm:command-help` | `{ input: string, cursorPosition: number, sessionManagerId: string, correlationId?: string }` | Schema and help of the command under the caret, read on the session's own runspace (daemon `sm.commandHelp`; cancellable). The command bar's help popup |
| `sm:children` | `{ path: string, requestId?: string, sessionManagerId: string }` | Child items at a filesystem path |
| `sm:get-history` | `{ sessionManagerId: string }` | Execution history recorded by the daemon (restore uses it to rebuild transcripts) |
| `sm:list-processes` | `{ sessionManagerId: string }` | Live `process.*` entries for a session manager |
| `sm:disconnect` | `{ sessionManagerId: string, ending?, keepTerminal? }` | Release the session manager. Ends only what `ending` names; a caller that names nothing does not free a shell or processes it did not name, so the runspace can be kept and `sm:disconnected` may report `retained: true`. The id is required: an unnamed disconnect is refused on `sm:error`, never applied to the default |
| `sm:reconnect` | `{ sessionManagerId: string }` | Re-establish a dropped bridge. Answered `sm:reconnect:result { sessionManagerId, state: "reconnecting" }` once started, `sm:reconnect:error` for an unknown manager or one with no connection key |
| `sm:cancel-reconnect` | `{ sessionManagerId: string }` | Stop a reconnect or connect in progress. Answered `sm:cancel-reconnect:result { sessionManagerId, cancelled: boolean }` |
| `sm:list-active` | *(none)* | Session managers this GUI currently knows |
| `getEnvironment` | `{ sessionId?: string, correlationId?: string }` | Environment info (cwd, git branch, …) for a session; the local one when unnamed |
| `getHistory` | `{ sessionId?: string, correlationId?: string }` | Command history for a session; the local one when unnamed |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `sm:connecting` | `{ correlationId?: string, sessionManagerId?: string, stage: string, message: string }` | Connect progress |
| `sm:connected` | `{ sessionManagerId: string, correlationId?: string, ... }` | Session manager ready |
| `sm:exec:started` | `{ sessionId: string, executionId: string, clientExecutionId?: string, expandedCommand?: string \| null }` | Daemon accepted the command. `expandedCommand`: in bash mode, the line a history reference (`!!`, `!$`, `!n`, `!prefix`, `^old^new`) expanded to — what ran, which the block shows. A reference that names nothing is refused with bash's message (`bash: !x: event not found`, reason `history-expansion`) and runs nothing |
| `sm:exec:routed` | `{ route: "pty", resolvedCommand: string \| null, expandedCommand?: string, sessionId?: string, clientExecutionId?: string, correlationId?: string }` | Answer to an `sm:exec` sent with `routePty: true` whose command needs a terminal: it was NOT run. The frontend replaces the pending block with an inline PTY spawning `resolvedCommand` (an alias's expansion; null = the command as typed) |
| `sm:output` | `{ sessionId: string, executionId: string, ... }` | Text output block |
| `sm:prompt-opened` | `{ sessionId: string, executionId: string, prompt: { promptId, kind: "fields"\|"credential"\|"choice", caption?, message?, fields: { name, label, secure, helpMessage?, defaultValue?, isList? }[], choices?: { label, helpMessage? }[], defaultChoices?: number[], multipleChoice?: boolean, openedAt, expiresAt } }` | The running command asked the user something (`Read-Host`, `Get-Credential`, `-Confirm`, `PromptForChoice`, a missing mandatory parameter). Drawn inline in the block. Sent only for an `sm:exec` from this window (`prompts: true`); every other caller's prompt fails at once. A masked field's default is never sent |
| `sm:prompt-closed` | `{ sessionId: string, executionId: string, promptId: string, outcome: "answered"\|"cancelled"\|"timed-out"\|"stopped", display: string }` | The prompt ended. `display` is what the block (and the transcript a reload rebuilds) shows: a masked field reads `[hidden input]` |
| `sm:object` | `{ sessionId: string, executionId: string, ... }` | Rich object output |
| `sm:complete` | `{ sessionId: string, executionId: string, exitCode: number, commandFailure?: { kind: "folder-change", command: string, cwd: string, exitCode: number } \| { kind: "failed", exitCode: number } \| null, ... }` | Execution finished (daemon `sm.complete`). `commandFailure` is the daemon's verdict (`CommandFailureVerdict`) that the command failed — nonzero exit or a reported error, never a cancel — and, most specifically, that it was a folder change (`cd`, `Set-Location`, `pushd`, `popd`) that left the shell in `cwd`. It carries no command text. The command bar shows it until the session's next command starts |
| `sm:exec:confirm` | `{ route: "confirm", reason: "after-failed-cd", verb: string, cwd: string, sessionId?: string, clientExecutionId?: string, correlationId?: string }` | Answer to an `sm:exec` sent with `routePty: true` whose command needs a terminal, right after a folder change that left the shell where it was (daemon `LaunchAfterFailedCd`): it was NOT run. The bar asks "Last `verb` failed. Start <program> in `cwd` anyway?"; Start resends the exec with `launchConfirmed: true`, Cancel drops the pending block. No command text |
| `sm:exec:complete` | `{ sessionId: string, executionId: string, exitCode: number }` | Completion synthesised by the GUI (e.g. `cls`, handled as a view action) |
| `sm:exec:error` | `{ error: string, executionId?: string, sessionId?: string, ... }` | Execution failed (daemon `sm.error`, or the bridge was unavailable) |
| `sm:error` | `{ error: string, sessionManagerId?: string, correlationId?: string }` | A non-exec `sm:*` request failed — including a reply that carried no result at all (`"The host returned no result for sm.…"`), which used to send nothing and be indistinguishable from a lost reply |
| `sm:cancel:result` | `{ sessionManagerId: string, executionId: string \| null, cancelled: boolean, state: "queued"\|"running"\|"completed"\|"not-found"\|"idle", exitCode?: number \| null, daemonInstanceId?: string, correlationId?: string }` | The daemon's whole answer to `sm.cancel`, plus every id the request carried. `queued`: removed, its `sm:complete` already sent; `running`: stop requested, `sm:complete` follows (with `cancelled`/`abandoned`); `completed`: had finished; `not-found`: unknown execution or manager (carries `daemonInstanceId`); `idle`: nothing was running. Replaces `sm:cancelled`, which nothing subscribed to |
| `sm:cancel:error` | `{ error: string, sessionManagerId?: string, executionId?: string, correlationId?: string }` | `sm:cancel` could not be delivered or was refused: host unreachable, bridge died, daemon refusal, or no result |
| `sm:history` | `{ sessionManagerId: string, entries: [...], recovered?: { previousDaemonInstanceId?: string, lastActivity: string, at: string, throughSeq: number, entries: number } }` | Recorded execution history. `recovered` is present only when the daemon seeded this timeline from a transcript a **previous** daemon persisted; entries with `seq <= throughSeq` ran before the restart, and the frontend badges their executions (`Execution.recovered`) |
| `sm:processes` | `{ sessionManagerId: string, processes: [...], daemonInstanceId?: string, verdicts }` | Live processes and the `verdicts` the frontend acts on. `daemonInstanceId` is forwarded verbatim from the host and **absent** when it reported none: a recorded attachment missing from the list is forgotten only when the id matches the recorded one; a different id is a daemon-restart casualty, and an unknown id on either side yields verdict `unverified` (the record is kept and reported) |
| `sm:disconnected` | `{ sessionManagerId: string, retained?: boolean, shellKept?, keptProcessIds?, ... }` | Released unless `retained: true`, which means the manager was not released (`shellKept`, `keptProcessIds` and other fields report what was kept) |
| `sm:merge-shell` | `{ sessionManagerId: string, into: string, ending, correlationId }` | A console's spare shell into its shell on the same machine (`into`, that shell's session key): the daemon (`sm.mergeShell`) joins its history to the other's and ends its session only when nothing runs in it. Answers `sm:merge-shell:result { merged, busy? }`; `busy` means it was kept, and the window asks again when work ends |
| `sm:state-changed` | `{ sessionManagerId: string, state: string, failureReason?: string }` | Bridge state (reconnecting / failed / …) |
| `sm:daemon-stopped` | `{ sessionId: string, reason: string, instanceId: string, pid: number }` | The daemon on that host answered `server.shutdown` and broadcast `server.shuttingDown` before tearing down — a `tman stop-daemon`, an install, an explicit replace. Relayed verbatim through `SmHandler`'s notification map, so `sessionId` is the bridge's **session manager id** injected by `CorrelationTuple` (read `sessionManagerId` first, then `sessionId`; the two names are interchanged on this path, see `RequestIds.RoutingSessionId`). Distinct from a crash or a dropped link on purpose: the sessions are gone and a retry cannot bring them back, so `lib/stores/interruptions.svelte.ts` records it as a daemon-wide `daemon-stopped` notice — attributed, deduplicated on `instanceId`, and never deleting layout state |
| `sm:active-list` | `{ sessionManagers: { sessionManagerId, connectionKind, connectionUri }[] }` | Reply to `sm:list-active` |
| `terminal:clear` | `{ sessionId: string, executionId?: string }` | Terminal should clear its display. `sessionId` is the session-manager id; `executionId` is the clear block's id and names the process to clear (several processes can ride one manager) |
| `terminal:backgrounded` | `{ executionId: string, processId: string }` | Execution moved to background |
| `environment:info` | `EnvironmentInfo & { sessionId: string \| null }` | Environment state (reply to `getEnvironment`, also pushed after `env:set`/`env:delete`; `fallback: true` when the session server did not answer and it is a guess) |
| `getEnvironment:error` / `getHistory:error` | `{ error: string, correlationId?: string }` | Unknown session, or "No local session available yet" during startup |
| `completions:result` | `{ requestId: string, result: CompletionResult[] \| null }` | Tab completion results |
| `sm:command-help:result` | `{ command: CommandHelpInfo \| null, activeParameter?: string, positionalIndex?: number, correlationId }` | Command help (`types/command-help.ts`): parameter sets with syntax, types, mandatory/position/pipeline, aliases, valid values, synopsis and parameter text. `sm:command-help:error` when the session is busy running a command |
| `children:result` | `{ requestId: string, path: string, children: ChildItem[] }` | Filesystem children |
| `history:list` | `{ sessionId: string, history: HistoryEntry[] }` | Command history |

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

Local PowerShell session lifecycle (GUI-side registration of a session manager).

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `createSession` | `{ name?: string, sessionManagerId?: string, processId?: string, correlationId?: string }` | Create a local session (waits for the local session server) |
| `closeSession` | `{ sessionId: string }` | Close a session |
| `closeAllSessions` | *(none)* | Close every session, including the daemon-side session managers (each bound session gets `sm.disconnect` before the GUI state is cleared — a reset that left them alive leaked their runspaces for the daemon's life). On a test instance (`e2e`, its lanes, `ci`) each daemon is then asked to end every terminal it still has (`sm.resetForTests`), including those no desktop shows; the daemon of any other instance, `default` and `dev` among them, does not have that method. Test-harness only: sent by `tests/playwright/fixtures` (`resetAppState`), never by the app |
| `session:rename` | `{ sessionId: string, name: string }` | Rename a session |
| `session:reconcile` | `{ ... }` | Reconcile GUI process state against the daemon after a reconnect |
| `bashMode:status` | `{ sessionId?: string, correlationId }` | Whether the PsBash module loaded for a session. Answered `bashMode:status:result { loaded, error, sessionId }` or `bashMode:status:error`, both echoing the request's ids |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `session:created` | `{ sessionId: string, name: string, processId?: string, correlationId?: string }` | Session was created |
| `session:error` | `{ error: string, processId?: string, correlationId?: string }` | Creation failed (e.g. local session server unavailable) |
| `session:closed` | `{ sessionId: string }` | Session was closed |
| `sessions:allClosed` | `{}` | All sessions closed |
| `session:reconciled` | *(result)* | Reconcile result |

## Desktop Layout

Desktops (tabs), their processes and attachments are owned by the session server of the host they
run on and persisted in `desktops.db`; the GUI backend relays to it. The frontend renders `desktop:restored` on boot and issues granular
commands; each command is optimistic-local on the frontend and persisted here. The bulk
`desktop:layout-changed` replace has been removed.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `desktop:restore` | `{ correlationId?: string }` | Full layout, restored shape. A correlated request (`rpc.ts`): the reply echoes the ids, and **every** failure is answered on `desktop:restore:error` — a lost restore used to leave an empty window with no error and nothing to retry |
| `desktop:create` | `{ name?: string, id?: string }` | Create and activate a desktop. An existing id is a no-op that activates it only if it is attached; a **detached** id is left detached and not activated (reattaching is `desktop:reattach`, a separate explicit act) |
| `desktop:close` | `{ id: string }` | **Detach** — the desktop stops being a tab but keeps its processes, attachments and sessions |
| `desktop:reattach` | `{ id: string, correlationId?: string }` | Bring a detached desktop back as a tab |
| `desktop:shutdownPreview` | `{ id: string, host?: string, correlationId }` | What a shutdown would end, read fresh from the desktop's owner; answered by `desktop:shutdownPreview:result` `{ known, detached, work: [{ id, kind: "terminal" \| "chat", host: { key, label } \| null }], editors }`. Changes nothing and connects to no other host. `host` is the URI the window listed it from, used when this backend has not met the desktop |
| `desktop:shutdown` | `{ id: string, host?: string, bindings?: [{ id, sessionId?, sessionManagerId? }], seen?: string[], forget?: string[], force?: boolean }` | Stop the desktop's recorded work through its owning hosts, then forget it. `seen`: the record ids the user was shown; a desktop holding more is kept. `forget`: records the user agreed to leave on a host that cannot be reached; everything else is still ended. `force: true` forgets the rows and stops nothing (test reset). A desktop that is kept is answered on `desktop:shutdown:error` `{ error, code: "work-running" \| "owner-unreachable" \| "changed" \| "in-progress" \| "failed", failures: [{ id, kind, host, unreachable }] }` |
| `desktop:rename` | `{ id: string, name: string }` | Rename |
| `desktop:reorder` | `{ fromIndex: number, toIndex: number }` | Reorder among the attached tabs |
| `desktop:setActive` | `{ id: string }` | Make a desktop the active tab (per GUI process) |
| `desktop:addProcess` | `{ desktopId: string, process: DesktopProcess }` | Add or move a process onto a desktop |
| `desktop:removeProcess` | `{ processId: string }` | Remove a process |
| `desktop:setForeground` | `{ desktopId: string, processId: string }` | Set the foreground process |
| `desktop:updateProcess` | `{ processId: string, state?: string, pid?: number, cwd?: string }` | Update mutable process fields |
| `desktop:recordAttachment` | `{ desktopId: string, id: string, kind: string, command?, ownerProcessId?, sourceKind?, sourceUri?, daemonInstanceId?, payload? }` | Record something a desktop displays that is not a process. `kind` is open: session kinds include `pty`, `acp`, `claude`, and `copilot`; other kinds include `widget`, `editor`, `viewer`, `task`, `browser`, `notice`, `panes`, and `agent-detail` |
| `desktop:forgetAttachment` | `{ id: string, reason?: "continued" }` | Drop an attachment's desktop linkage. `reason: "continued"`: its terminal was reopened, so what is kept for reopening it stays |

A change sent with a `correlationId` is answered: `{type}:result`, or `{type}:error` with `error`, a sentence that says why it was not saved ("The command line is too long to keep"). A terminal's command line is kept up to 2,097,152 characters in all, the same bound `process:spawn` refuses at. All command lines and attachment payloads of one desktop together are kept up to 16,777,216 characters.

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `desktop:restored` | `{ desktops: Desktop[], correlationId?: string }` | Reply to `desktop:restore`, echoing the request's ids |
| `desktop:restore:error` | `{ error: "Could not load the saved desktop layout", correlationId?: string }` | The layout could not be read. Retryable: nothing was changed. `BEAGLE_E2E_FAIL_RESTORE=3` on the backend sets the number of restore requests to fail (the frontend makes 3 attempts, so `1` is absorbed and `3` surfaces the error + Retry UI) — the real cause cannot be provoked on demand |
| `desktop:reattached` | `{ id: string, desktops: [Desktop], correlationId?: string }` | Reply to a `desktop:reattach` that actually re-attached; the one desktop in the restored shape |
| `desktop:reattach:error` | `{ error: "Unknown desktop" \| "Desktop is already attached" \| "desktop:reattach requires an id" \| "That host could not be reached", correlationId?: string }` | The reattach did not happen; no tab is rebuilt |

## Background Processes

Long-running command management.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `backgroundExecution` | `{ executionId: string, command: string, sessionId?: string, existingOutputs?: Output[] }` | Move a running execution to background |
| `listBackgroundProcesses` | *(none)* | List all background processes |
| `getBackgroundOutput` | `{ processId: string }` | Get buffered output for a background process |
| `killBackgroundProcess` | `{ processId: string }` | Kill a background process |
| `background:markSeen` | `{ processId: string }` | The user has seen how it ended. Kept with its record and listed as `seen`; ignored while it runs |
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
| `background:seen` | `{ processId: string }` | The user has seen how it ended |
| `background:removed` | `{ processId: string, success: boolean }` | Background process was removed |

## PowerShell Jobs

Native PowerShell job management.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `listJobs` | *(none)* | List all PowerShell jobs |
| `getJobOutput` | `{ instanceId: string, sessionManagerId: string, after?: { output, errors, warnings }, keep?: boolean, correlationId }` | Read a job's output. With `after` (a cursor) the reply holds only what is past it and nothing is consumed; without it, `keep` peeks at everything retained and its absence consumes. Answered by `job:output`, or `getJobOutput:error`, both echoing `correlationId` |
| `stopJob` | `{ instanceId: string, sessionManagerId?: string }` | Stop a running job. Without `sessionManagerId`, targets the default session |
| `job:markSeen` | `{ instanceId: string, sessionManagerId: string }` | The user has seen how the job ended. Kept with the job and listed as `seen`; ignored while it runs |
| `removeJob` | `{ instanceId: string, sessionManagerId?: string, force? }` | Remove a completed job. Without `sessionManagerId`, targets the default session |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `job:list` | `{ jobs: JobInfo[] }` | List of all jobs |
| `job:discovered` | `{ id: number, instanceId: string, name: string, state: string, hasMoreData: boolean, command: string, startTime: string, endTime?: string }` | New job detected |
| `job:stateChanged` | `{ instanceId: string, state: string, hasMoreData: boolean, endTime?: string }` | Job state changed |
| `job:seen` | `{ sessionId: string, instanceId: string }` | The user has seen how the job ended |
| `job:removed` | `{ instanceId: string }` | Job removed |
| `job:outputAvailable` | `{ id: number, instanceId: string }` | New output available |
| `job:output` | `{ instanceId: string, output: unknown[], errors: string[], warnings: string[], hasMoreData: boolean, droppedCount: number, next?: { output, errors, warnings }, droppedTotal?: number, correlationId }` | Reply to `getJobOutput`. On a cursor read `next` is the cursor to send back and `droppedTotal` the job's total discarded entries (replace, do not add) |
| `job:stopped` | `{ instanceId: string, success: boolean }` | Job stop acknowledged |

## Processes (PTY and pipes)

Interactive programs run as daemon-owned **processes** (`process.*` id-space), spawned in a
session manager. This replaced `pty:create` / `pty:resize` / `pty:list`. A process is a PTY by
default; `/claude` spawns a **pipes** process (`usePty: false`) whose stdio bytes are the line
protocol. Every reply to a spawn echoes the request's `correlationId`, which is how a tile claims
its own process when several spawn at once.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `process:spawn` | `{ sessionManagerId: string, command: string, args?: string[], cols?: number, rows?: number, usePty?: boolean, startOf?: string, replaces?: string, correlationId: string }` | Spawn a process in a session manager. `startOf` names the desktop tile whose command this starts and `replaces` the process it had: a tile's command is started once, whichever window asks |
| `process:input` | `{ processId: string, data: string }` | Send input |
| `process:resize` | `{ processId: string, cols: number, rows: number }` | Resize the PTY |
| `process:kill` | `{ processId: string }` | Kill |
| `process:background` | `{ processId: string }` | Stop delivering output to this client |
| `process:foreground` | `{ processId: string }` | Resume delivery (repaints the current screen) |
| `process:attach` | `{ processId: string, sessionManagerId?: string, cols?: number, rows?: number, takeover?: string }` | Attach to a running process (screen snapshot for a PTY, ring replay for pipes). A live holder other than this client is **refused** — the reply is `process:error` with `code: 'held-elsewhere'` and `holderClientId`. `takeover` is that holder's daemon-side client id, and the daemon displaces exactly that holder (the displaced side receives `process:displaced`); a boolean `true` is ignored. The frontend sends it only when the user presses "Take over" on the pane marker (a reload re-attaches through the same bridge client); the transport sends it after a reconnect, naming its own dead bridge |
| `transfer:upload` | `{ localPath: string, remotePath?: string, sessionId?: string, sessionManagerId?: string, correlationId? }` | One file of the GUI machine, of any size, by `/upload`. `remotePath` is a folder (the file keeps its name) or the file's new path; the session's host resolves it, and without one the file goes to the session's working directory. The bytes go through `paste.file*`, then `file.place` puts the whole file in its place (docs/design/file-transfer.md). Reported like `transfer:uploadTree`; `localPath` on `transfer:complete` is where the file is on the host |
| `transfer:uploadTree` | `{ localPaths: string[], targetDir: string, sessionManagerId?: string, sessionId?: string, correlationId? }` | Places files and FOLDERS of the GUI machine inside `targetDir` on the session's host. `localPaths` are paths the user named or chose in the system's dialog (a folder is one path; the host walks it); what is dropped has none and goes by `files:placeTree`. The transport decides the mechanism — local copy; `rsync -a` inside the WSL distro from its `wslpath` view of the folder (`cp -a` without rsync); a gzip tar streamed into `tar xzf -` over the SSH connection — and reports it as `method` on `transfer:complete`. Progress rides `transfer:started` / `transfer:progress` / `transfer:complete` / `transfer:error` like the single-file paths; `transfer:cancel` with the `transferId` aborts it. Sent by `/sync up` and by the Upload buttons of a listing |
| `files:placeTree` | `{ targetDir: string, size?: number, uploadId?: string, sessionManagerId?: string, correlationId }` | Unpacks what was dropped on a listing or a console into `targetDir`, which must exist, on the session's host (`file.placeTree`; docs/design/file-transfer.md, section 7). With `size` it writes nothing and answers `{ path }`, or says why the files can't go there. With the `uploadId` of a finished upload that was begun with `files:uploadBegin { toPlace: true }`, a plain tar, it answers `{ path, files, bytes }`. Asked again with the same upload it goes on after the last file it placed. Error codes: `not-a-folder`, `not-permitted`, `disk-full`, `bad-archive`, `bad-name`, `same-name`, `link`, `in-the-way`, `too-many`, `stopped`, `unknown-upload`, `too-old`. From the desktop window only: a phone may not send it |
| `process:transcript` | `{ processId: string, sessionManagerId?: string, forget?: boolean, correlationId }` | The persisted stream of a pipes process the daemon **no longer runs** (a `/claude` chat that died with a previous daemon). A request/reply pair through `rpc.ts`: answered with `process:transcript:result` `{ sessionManagerId, result: { processId, found: boolean, command?, cwd?, created?, lastActivity?, recoveredFromDaemonInstanceId?, daemonInstanceId, chunks?: string[] } }` — `chunks` are the ring's own base64 lines, in order — or `process:transcript:error`. A live process is refused (attach to it instead). `forget: true` deletes the stream instead (the user closed the recovered chat) and answers `{ result: { processId, forgotten: true } }` |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `process:spawned` | `{ correlationId: string, processId: string, pid: number, sessionManagerId: string, existing?: boolean, ended?: { exitCode?: number, lostWith?: string } }` | Spawn succeeded. `existing`: the tile was already started, and this is its process (attach to it); with `ended`, it is over, and with `lostWith` it went with that daemon before anybody saw it end |
| `process:resized` / `process:killed` / `process:backgrounded` / `process:foregrounded` / `process:attached` | `{ processId: string, ... }` | Acknowledgements |
| *(field)* `process:attached.projectBrief` | `string` | What the program was told about its project when Plan work started it: the brief in its arguments (`docs/features/project-view.md`). Absent for every other process |
| `process:error` | `{ error: string, processId?: string, correlationId?: string, sessionManagerId?: string, code?: 'held-elsewhere' \| 'not-found' \| 'daemon-restarted' \| 'resting', holderClientId?: string }` | A `process:*` request failed. `code: 'held-elsewhere'` is a refused `process:attach`: the process is alive and another client holds it |
| `process:displaced` | `{ processId: string, sessionManagerId: string, reason: 'takeover', byClientId: string }` | Another client named this one in a `takeover` and now holds the process. Detached from this client, not exited |

## PTY Sessions (legacy id-space)

The GUI-side PTY id-space (`pty:*`) still carries the per-session input and mode events that
inline terminals render. Creation, resize and listing moved to `process:*` above.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `pty:input` | `{ sessionId: string, input: string, correlationId?: string }` | Send input to a PTY session |
| `pty:background` | `{ sessionId: string }` | Background a PTY session |
| `pty:foreground` | `{ sessionId: string }` | Foreground a PTY session |
| `pty:reattach` | `{ sessionId: string, correlationId: string }` | Retry for a pane frozen by `pty:unverified`. Makes the transport re-run its `session.attach` against the manager's CURRENT bridge (reconnecting first if none is up, bounded at 30 s), naming the lost holder in `takeover`. Not `pty:foreground`, which only resolves an already-live session and cannot re-attach anything. Handled by `ConnectionHandler` — this is connection lifecycle, not terminal I/O |
| `pty:detach` | `{ sessionId: string }` | Detach the client; the session keeps running |
| `pty:close` | `{ sessionId: string }` | Close a PTY session |
| `pty:resolveCommand` | `{ command: string, requestId?: string, sessionId?: string }` | Ask the backend whether a command needs PTY mode (single source of truth — the frontend keeps no TUI list). Command submit no longer sends it: `sm:exec { routePty: true }` decides the route in the same request |
| `pty:iframe:postMessage` | `{ sessionId: string, data: any }` | Forward a postMessage to a terminal socket client |
| `pty:iframe:release` | `{ sessionId: string }` | Release iframe from frontend side |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `pty:created` | `{ sessionId: string, command: string, pid: number, cols: number, rows: number, cwd: string, correlationId?: string }` | PTY session created (also the reply to `workspace:attach` — see the note below that table) |
| `pty:sessionCreated` | `{ sessionId: string, command: string, pid: number }` | PTY session created (event-driven) |
| `pty:output` | `{ sessionId: string, data: string }` | Raw PTY output data |
| `pty:richOutput` | `{ sessionId: string, data: string }` | ANSI-stripped output for hybrid rendering |
| `pty:exited` | `{ sessionId: string, exitCode: number }` | PTY session exited — the daemon reported the process gone. The session record is REAPED |
| `pty:unverified` | `{ sessionId: string, reason: string }` | The session could not be VERIFIED (refused/errored re-attach, or reconnect exhausted). NOT an exit: the session record is KEPT and the process may still be running on the daemon. Render as an interruption/tombstone with a retry, never as a close |
| `pty:backgrounded` | `{ sessionId: string, command: string, pid: number, isRunning: boolean }` | PTY session backgrounded |
| `pty:foregrounded` | `{ sessionId: string, command: string, pid: number, isRunning: boolean }` | PTY session foregrounded |
| `pty:reattached` | `{ sessionId: string, pid: number, host: string, transport: string, isRunning: boolean, correlationId: string }` | The daemon handed the session back — the only proof that thaws a frozen pane. A distinct name from `pty:foregrounded` on purpose, so the frontend can tell a RECOVERED session from a merely foregrounded one |
| `pty:reattach:error` | `{ error: string, sessionId?: string, correlationId: string }` | The re-attach did not happen (refused, held elsewhere, exited, unknown session, or a transport that cannot re-attach). `error` is allowlisted. A refusal also re-emits `pty:unverified`, so the pane stays frozen — never treat this as an exit |
| `pty:detached` | `{ sessionId: string }` | Client detached |
| `pty:closed` | `{ sessionId: string }` | PTY session closed |
| `pty:modeChanged` | `{ sessionId: string, mode: string, reason: string }` | Terminal mode changed (e.g., "raw", "hybrid") |
| `pty:input:error` | `{ error: string, sessionId: string, correlationId?: string }` | Input could not be written |
| `pty:resolveCommand:progress` | `{ requestId: string, ... }` | Heartbeat while the resolve is in flight |
| `pty:resolveCommand:result` | `{ requestId: string, command: string, recommendPty: boolean, resolvedCommand?: string, error?: string }` | Resolve result |
| `pty:iframe:request` | `{ sessionId: string, mode: string, content?: string, url?: string, title?: string }` | Terminal socket client requests iframe |
| `pty:iframe:release` | `{ sessionId: string }` | Iframe released |
| `pty:iframe:message` | `{ sessionId: string, data: any }` | PostMessage from terminal socket client |

**`workspace:attach` names the remote session `remoteSessionId`, and also accepts `sessionId`.**
Payload: `{ host: string, remoteSessionId?: string, sessionId?: string, cols?: number, rows?: number }`,
answered with `pty:created` or `workspace:error`. `remoteSessionId` is the documented spelling —
it names an id in the DAEMON's space, not the GUI's — but the only producer
(`pty.svelte.ts` `attachWorkspaceSession`) has always sent `sessionId`, so every attach it issued
came back "requires a remoteSessionId" and attaching to a listed remote session never worked from
the UI. `WorkspaceMessageHandler` reads `remoteSessionId` first and falls back to `sessionId`.

## Claude CLI

**Removed.** There is no `claude:*` message family. `/claude` runs the CLI as a pipes process
(`process:spawn` with `usePty: false`) in the session manager of the desktop it was opened on —
on a WSL workspace that is the WSL host — and `ClaudeChat.svelte` speaks `process:spawned` /
`process:input` / `process:kill`. The desktop records it as an attachment of `kind: "claude"` and
restore reattaches it with `process:attach` (see AGENTS.md, "restore covers both agent chats").

## ACP Agents

`/acp` speaks the Agent Client Protocol through `IAcpChannel` — `LocalAcpChannel` in the GUI when
there is no bridge, `RemoteAcpChannel` over the session server otherwise. `/acp <agent>` passes the
agent as the create's `command`; the daemon (`AcpAgentRegistry`) adds the ACP flags of a built-in
agent (`copilot` → `copilot --acp --stdio`, `agy` → `agy acp`, `opencode` → `opencode acp`, the
default; `codex` → `codex-acp`, `cursor` → `agent acp`) and runs anything else verbatim. A built-in agent missing from the host fails the create
on `acp:error` with how to install it.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `acp:list` | `{ sessionManagerId?: string, correlationId?: string }` | What that host is still holding, for restore. Answered by `acp:sessions` |
| `acp:attach` | `{ sessionId: string, sessionManagerId?: string, correlationId?: string, takeover?: string }` | Reclaim a surviving session; the transcript replays behind a synthesized `acp:created`. A session another live window holds is REFUSED (`acp:error` with `code: "held-elsewhere"` and `holderClientId`) unless `takeover` names that holder; the displaced window then receives `acp:displaced { sessionId, byClientId }` |
| *(request field)* `acp:create.resumeAgentSessionId` | `string` | A restart of a recovered chat: sent as `session/load` when the agent advertised `loadSession`, else a fresh session; falls through to a new session if the agent refuses. Claude has no message field: the chat re-spawns with `--resume <session_id>` from the CLI's init message |
| *(request field)* `acp:create.model`, `acp:create.effort` | `string` | What the agent is put on before its first message, as its own settings name them (a talk opened by Plan work). One it does not take is said on `acp:error`, and the chat goes on |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `acp:attached` | `{ sessionId: string, correlationId?: string, exited: boolean, recovered: boolean, recoveredFromDaemonInstanceId?: string, busy: boolean, pendingPermissionIds: string[], command?, cwd?, agentSessionId? }` | Sent once after an `acp:attach` replay finishes, and the only trustworthy statement of what is live: every event before it is history the host is restating, so the chat holds replayed exits and permission prompts as transcript and acts only on what this row reports. It arrives behind the synthesized `acp:created` that carries the attach's `correlationId` — order is load bearing, the frontend binds on created and drops events for unknown sessions. `recovered: true` means the transcript was read back from a previous daemon's store and no agent is behind it; the chat renders read-only with a standing notice and a Resume (`agentSessionId`, the agent's own `session/new` id, is what Resume names) |
| `acp:sessions` | `{ sessionManagerId?: string, sessions: [...], daemonInstanceId?: string }` | Reply to `acp:list`. `daemonInstanceId` is forwarded verbatim and absent when the host reported none — same forget-only-if-it-matches rule as `sm:processes`. Each session may carry `recovered: true` (with `exited: true` and `recoveredFromDaemonInstanceId`): restore reopens it read-only instead of reporting it lost |
| `acp:error` | `{ sessionId?: string, error: string, code?: string }` | Error in an ACP session. Also how a failed `acp:list` is answered (ids echoed) — **never** an empty `acp:sessions`, which restore would read as "these chats are gone" and delete still-live layout rows |

## GitHub Copilot (legacy transcripts only)

The Copilot SDK chat (`/pilot`) is removed, and with it every `copilot:*` message and `copilot.*`
daemon RPC but one: the read-only reader that lets a desktop still holding a `kind: "copilot"`
attachment reopen it over its transcript. GitHub Copilot itself is now an ACP agent (`/acp copilot`).

| Type | Payload | Description |
|------|---------|-------------|
| `copilot:transcript` | `{ sessionManagerId: string, sessionId: string, correlationId: string }` | Read a legacy Copilot chat's transcript from the host that holds it (daemon `copilot.transcript { sessionId }`). Never deletes it |
| `copilot:transcript:result` | `{ sessionManagerId, correlationId, result: { sessionId, found: boolean, messages: { role: "assistant"\|"tool"\|"system", content: string }[], lastActivityUtc?: string } }` | `found: true` reopens the chat read-only with **Start an ACP chat** (opens `/acp copilot` beside it); `found: false` reports the record to interruptions |
| `copilot:transcript:error` | `{ correlationId, error }` | The read failed; restore reports a verify failure with a retry, never "gone" |

## Git Operations

Git staging, stash, tags, blame, bisect, and more.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `git:stage` | `{ paths: string[] }` | Stage one or more files |
| `git:unstage` | `{ paths: string[] }` | Unstage one or more files |
| `git:stageHunk` | `{ patch: string }` | Stage a specific diff hunk |
| `git:commit` | `{ message: string, amend?: boolean }` | Create a commit |
| `git:statusRefresh` | `{}` | Refresh git status |
| `git:diff` | `{ path?: string, staged?: boolean }` | Get diff for file(s) |
| `git:blame` | `{ path: string, startLine?: number, endLine?: number }` | Get git blame |
| `git:stash:list` | `{}` | List stash entries |
| `git:stash:show` | `{ index?: number }` | Show stash diff |
| `git:stash:push` | `{ message?: string, includeUntracked?: boolean }` | Push to stash |
| `git:stash:pop` | `{ index?: number, hash?: string }` (`hash` names the stash and wins over `index`) | Pop from stash |
| `git:stash:drop` | `{ index?: number, hash?: string }` | Drop a stash entry |
| `git:stash:apply` | `{ index?: number, hash?: string }` | Apply a stash entry |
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
| `git:statusRefresh:result` | `{ branch: string, trackingBranch?: string, ahead: number, behind: number, staged: FileStatus[], unstaged: FileStatus[], untracked: FileStatus[], hasConflicts: boolean }` | Git status |
| `git:diff:result` | `{ files: DiffFile[], stats: DiffStats }` | Diff result |
| `git:blame:result` | `{ path: string, lines: BlameLine[], authors: Record<string, number> }` | Blame result |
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
| `git:commitDetailData` | `{ hash: string, shortHash: string, author: string, authorEmail: string, authorDate: string, subject: string, body: string, parents: string[], refs: string[], tags: string[], branches: string[], files: { path: string, insertions: number, deletions: number, isBinary: boolean }[], totalInsertions: number, totalDeletions: number, filesChanged: number, error?: string }` | Commit detail |
| `git:bisect:result` | `{ state?: BisectState, log?: BisectLogEntry[], success?: boolean, error?: string }` | Bisect operation result (`state` has `isActive`, `current`, `good[]`, `bad`, `stepsRemaining`, `status`, `firstBad`; reset returns `success`/`error` only) |

## File Operations

File system actions and editor integration.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `file:read` | `{ path: string, requestId: string }` | Read file contents |
| `file:write` | `{ path: string, content: string, requestId: string }` | Write file contents |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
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

Live metrics for the process rows of a listing. A watch belongs to the one table that minted its
`watchId`, and is sampled on the host of the session manager that produced the rows (the daemon's
`procinfo.sample`) — a pid means nothing on any other machine. Every backend message carries the
`watchId`; a table applies only its own.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `process:watch` | `{ watchId: string, pids: number[], sessionManagerId?: string }` | Start (or replace) this table's watch. A missing `sessionManagerId` means the local session |
| `process:unwatch` | `{ watchId: string }` | End this table's watch. Other tables' watches are untouched |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `process:watching` | `{ watchId: string, sessionManagerId?: string, pids: number[] }` | Watch accepted |
| `process:updated` | `{ watchId: string, pid: number, processName: string, cpuPercent: number \| null, workingSet: number, threadCount: number, handleCount: number }` | Metrics moved. `cpuPercent` is a share of one core over the host's own sampling interval; `null` when the host withholds the process's CPU time |
| `process:exited` | `{ watchId: string, pid: number }` | A watched process is gone. Shares its name with the PTY exit (`{ processId, exitCode }`); tell them apart by `watchId` |
| `process:watchError` | `{ watchId: string, error: string }` | The watch ended: it was refused, or the session's host could not be sampled |

## PowerShell Modules

Module management (install, import, update, remove, search).

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `modules:list` | `{ sessionManagerId?: string }` | List the modules of the named session's host (the default session when unnamed) |
| `modules:import` | `{ name: string, version?: string, sessionManagerId: string }` | Import a module (that version of it, when given) into the named session. `sessionManagerId` is REQUIRED for import / install / update / remove: a request that changes a host does not fall back to a default |
| `modules:install` | `{ name: string, version?: string, sessionManagerId: string }` | Download a module from PSGallery (on the GUI machine, of any size) and install it on the named session's own host (sent in slices with `sm.modules.upload`, then `sm.modules.install`). Dependencies the package declares and the host does not already satisfy are installed first (at most 32 packages) |
| `modules:update` | `{ name: string, sessionManagerId: string }` | Install the gallery's latest version of a module beside the installed ones, through the same installer as `modules:install` |
| `modules:remove` | `{ name: string, version?: string, path?: string, sessionManagerId: string }` | Remove ONE installed version (`path` is the row's manifest path, picking between two copies of a version). A module in the user module directory is deleted directly; elsewhere `Uninstall-Module` runs. Without `version`, every version is uninstalled |
| `modules:search` | `{ query: string, sessionManagerId?: string }` | Search PSGallery; `isInstalled` is judged against the named session's host. Every `modules:*:result` echoes the request's `correlationId` and the `sessionManagerId` that answered |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `modules:list:result` | `{ modules: ModuleInfo[], error?: string }` | Installed modules list |
| `modules:import:result` | `{ name: string, success: boolean, error?: string }` | Import result |
| `modules:install:result` | `{ name: string, success: boolean, installedVersion?: string, installedDependencies?: string[], error?: string }` | Install result; `installedDependencies` lists `"Name version"` for each dependency installed with it |
| `modules:update:result` | `{ name: string, success: boolean, newVersion?: string, alreadyCurrent?: boolean, installedDependencies?: string[], error?: string }` | Update result; `alreadyCurrent` when the host already had the latest |
| `modules:remove:result` | `{ name: string, success: boolean, error?: string }` | Remove result |
| `modules:search:result` | `{ results: SearchResult[], error?: string }` | Search results |

## Authentication / Confirmation

One request/response channel (`CredentialPromptService`, keyed by `requestId`), used both for SSH
credentials and for the one question a connect must not answer on the user's behalf. Every
non-answer is a refusal: the backend budgets 180s of silence for a credential and 60s for a replace
question; a dismissal and a timeout are treated identically.

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `auth:required` | `{ requestId: string, prompt: string, connectionKey: string \| null, hostLabel: string \| null }` | Password / key passphrase needed for an SSH or workspace connect. Each request gets its own dialog and an empty field; the answer goes back under this `requestId` only |
| `auth:expired` | `{ requestId: string }` | The backend stopped waiting for that `auth:required` (the connect's budget fired, or it was cancelled); the dialog is taken down with whatever was typed in it, and a later answer for that `requestId` is never sent |
| `auth:confirm-required` | `{ requestId: string, connectionKey: string, localVersion: string, remoteVersion: string, question: string, timeoutMs: number, prompt: string }` | The remote session server on `connectionKey` is a different build and is currently serving; replacing it restarts the daemon and ends every terminal and agent chat it holds. Answered with `auth:response` — `credential` `"yes"` (also `"true"` / `"1"`), `"when-idle"`, or `"after-warning"` to replace, anything else to keep. An unanswered question keeps the running daemon; an explicit answer is remembered per (connection key, question, remote build) for up to 10 minutes, and a "yes" is also dropped earlier if the host's build changes, so a reconnect storm asks once but two windows cannot replace each other's daemon under one cached approval. An approval of the upgrade-impact question is never remembered, and neither is a timeout or dismissal. `connectionKey` names the port for SSH. `timeoutMs` is the backend's own budget, which the dialog counts down from |
| `auth:confirm-expired` | `{ requestId: string, connectionKey: string }` | The backend stopped waiting for `auth:confirm-required` (timeout or cancel) and went ahead with the running server; the dialog is taken down and a later answer for that `requestId` is ignored |

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `auth:response` | `{ requestId: string, credential: string }` | The credential, or the yes/no answer to `auth:confirm-required` |
| `auth:cancel` | `{ requestId: string }` | Dialog dismissed — cancels the credential prompt, refuses the replacement |

## Notifications

Toast notifications and watch rule engine.

### Frontend to Backend

| Type | Payload | Description |
|------|---------|-------------|
| `notification:dismiss` | `{ id: string }` | Dismiss a notification |
| `notification:dismissAll` | *(none)* | Dismiss all (frontend-only, no-op on backend) |
| `notification:list` | *(none)* | List recent notifications |

### Backend to Frontend

| Type | Payload | Description |
|------|---------|-------------|
| `notification:new` | `Notification` | New notification from watch rules |
| `notification:dismissed` | `{ id: string }` | Dismiss acknowledged |
| `notification:list` | `{ notifications: Notification[] }` | Recent notifications |

**Removed:** `watchRule:list` / `watchRule:toggle` (and their replies) — watch rules are persisted
and evaluated on the backend (`WatchRuleHandler` is a persistence service, not a message handler)
and have no frontend surface. The `pipeRoute:*` family (`list` / `create` / `remove`) is gone for
the same reason.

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
2. Sets variables in a separate, plugin-only PowerShell session inside the GUI process, not in any tab or terminal (`$__PluginName`, `$__PluginMessageType`, `$__PluginPayload`)
3. Fires `BeaglePluginMessage` and `BeaglePluginMessage:<pluginName>` engine events
4. PowerShell scripts respond via `Send-BeaglePluginMessage`

## Paused agents

What answering an agent that rested costs ([prompt cache warning](../features/prompt-cache-warning.md)). The host decides; times are by its clock, `now`.

| Type | Direction | Payload | Description |
|------|-----------|---------|-------------|
| `process:promptCaches` | frontend → backend | `{ sessionManagerId }` | The host's agents to warn about. Answered with `process:promptCaches:result` |
| `process:promptCaches:result` | backend → frontend | `{ daemonInstanceId, now, warnTokens, agents: [{ agentId, working, state, repliedAt, warmUntil, contextTokens, warns }] }` | `agentId` is a process id, or `acp-<session id>` |
| `process:promptCache` | backend → frontend | `{ daemonInstanceId, now, agents }` | The same list on every change. It replaces the one before |
| `process:setPromptCacheWarning` | frontend → backend | `{ sessionManagerId, tokens }` | The host's threshold, 1,000 to 10,000,000. The window only. Answered with `{ warnTokens }` |

## Global Error

Sent when a message cannot be dispatched, or a handler throws an exception it did not catch. The
frontend routes `error` **only** by payload-level `correlationId` (`rpc.ts`), so an `error`
without one reaches nobody; handlers therefore prefer their own `{method}:error` reply.

| Type | Payload | Description |
|------|---------|-------------|
| `error` | `{ message: string, code: "unknown_type" \| "invalid_message" \| "invalid_json" \| "handler_error", correlationId?: string, requestId?: string, sessionId?: string, sessionManagerId?: string, executionId?: string, desktopId?: string, processId?: string }` | Structured error, stamped with every id the request carried |

`unknown_type` is produced by one path whether or not a fallback handler is installed
(`MessageDispatcher.ReplyUnknownType`). `handler_error` carries `ErrorSanitizer.ForClient(ex)`:
the exception type name and a generic sentence, never the exception message — the detail goes to
the diagnostic log.
