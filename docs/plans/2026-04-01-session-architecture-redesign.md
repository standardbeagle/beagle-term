# Session Architecture Redesign

**Status:** Approved
**Date:** 2026-04-01
**Supersedes:** Current ad-hoc session model (multiple managers, no unified session concept)
**Driven by:** [Session User Stories](2026-03-31-session-user-stories.md) (51 stories, 22 sections)

---

## Problem

The current architecture evolved from a single-process-per-tab model into a multi-process desktop model, but the underlying abstractions didn't keep up. The result:

- **CWD is fragmented.** PowerShell sessions track cwd in the runspace. PTY sessions lose track of cwd after creation. The frontend caches a stale cwd. No single source of truth.
- **"Session" means three different things.** PowerShell sessions (runspace), PTY sessions (OS process), and AI sessions (CLI process) have separate managers, separate message handlers, separate lifecycle code.
- **Background processes are a parallel system.** `BackgroundProcessManager` duplicates process tracking that should be a state on the process itself.
- **AI sessions are needlessly special.** Claude and Copilot are CLI processes that read stdin and write stdout — exactly what a PTY session does. Three separate code paths for the same thing.
- **The message protocol grew organically.** 60+ message types across inconsistent namespaces (`pty:*`, `workspace:*`, `claude:*`, `copilot:*`, `session:*`, `connection:*`).

## Design Principles

1. **Session manager is the persistent host.** One per connection. Owns cwd, env, shell, processes. Lives on the server. Survives GUI restart.
2. **A process is a thing with history.** PTY, AI, job — they're all processes with output timelines. Two kinds: PTY (OS process with terminal I/O) and job (PowerShell pipeline execution).
3. **Desktop is a visual arrangement.** Pure GUI layout. References processes by ID. If the GUI dies, desktops are just a saved layout.
4. **PowerShell is the control plane.** Desktop-side PS dispatches commands. Server-side PS executes them. `$window` and `$p` variables enable scripting.
5. **The server is truth.** CWD, env, process state, history — all server-side. The frontend proposes (resize, spawn), the server decides.

---

## Core Data Model

### SessionManager

The persistent host. One per connection (local, SSH, WSL, Docker).

```
SessionManager {
  id: string
  connectionKind: local | ssh | wsl | docker
  connectionUri: string?            // ssh://user@host, wsl://Ubuntu
  cwd: string                       // server-side, authoritative
  env: Map<string, string>          // server-side environment
  shellPath: string                 // /bin/zsh, /usr/bin/bash
  shellConfig: ShellConfig          // login shell, profile sourcing prefs
  consoleProcess: Process           // implicit process for job output + system messages
  processes: Process[]              // all PTY processes owned by this manager
  state: connected | reconnecting | disconnected | failed
  reconnectAttempt: number?
}
```

Lives on the session server. GUI holds a proxy with connection state. The local session manager is a singleton (`connectionKind: local`). Remote session managers are one per unique `connectionUri`.

### Process

An OS process wrapper with a history timeline.

```
Process {
  id: string
  sessionManagerId: string
  pid: number?                      // OS process ID, null if not started
  kind: pty | job | console         // console is the implicit SM process
  command: string                   // what was launched
  name: string                      // display name
  state: ProcessState               // running | backgrounded | detached | exited
  exitCode: number?
  cols: number                      // current terminal dimensions (PTY only)
  rows: number
  history: HistoryEntry[]           // the output timeline
  startedAt: timestamp
  exitedAt: timestamp?
}
```

Lives on the session server. History is append-only, persists across GUI restart.

**Process kinds:**

| Kind | What it is | Input | Output/History |
|---|---|---|---|
| `pty` | OS process with terminal I/O (shell, TUI, AI CLI) | raw terminal bytes | xterm buffer (live), snapshots (static) |
| `job` | PowerShell pipeline execution | command string | rich objects, text, errors |
| `console` | Implicit per-session-manager | n/a | job results + system messages |

AI sessions (Claude, Copilot) are `kind: pty`. No special session type needed.

### HistoryEntry

A single entry in a process's output timeline.

```
HistoryEntry {
  id: string
  seq: number                       // monotonic sequence for ordering
  timestamp: timestamp
  kind: output | object | error | snapshot | system
  data: any
}
```

| Kind | Producer | Data |
|---|---|---|
| `output` | job | text string |
| `object` | job | typed PS object with `__BeagleWidget` |
| `error` | job or system | error record |
| `snapshot` | PTY process | `{ ansi, cols, rows, command, duration, exitCode }` |
| `system` | session manager | message string |

### Desktop

Visual arrangement. GUI-side only.

```
Desktop {
  id: string
  name: string
  defaultSessionManagerId: string
  layout: DesktopLayout
  foregroundProcessId: string?      // null when tiling (future)
  sortOrder: number
}

DesktopLayout {
  kind: single | tiled              // MVP: always "single"
  tiles: Tile[]?                    // future: tree of splits
}

Tile {
  processId: string
  cols: number
  rows: number
  split: horizontal | vertical      // future
  children: Tile[]?                 // future: nested splits
}
```

MVP: `layout.kind = "single"`, one foreground process. Tiling fields exist in type but are ignored. Nothing in session manager or process model knows about tiling — it's purely a desktop layout concern.

### DesktopSnapshot

Periodic checkpoint for restart recovery. Persisted to GUI-side SQLite.

```
DesktopSnapshot {
  id: string
  name: string
  defaultSessionManagerId: string
  sortOrder: number
  isActive: boolean
  foregroundProcessId: string?
  processes: ProcessSnapshot[]
  savedAt: timestamp
}

ProcessSnapshot {
  id: string
  sessionManagerId: string
  kind: pty | job
  command: string
  name: string
  state: ProcessState
  cols: number
  rows: number
  position: ProcessPosition?        // future: tiling coordinates
}
```

Snapshot is a hint, not truth. Session manager is truth. Snapshots taken on structural changes (process added/removed, foreground switch, rename) and graceful shutdown.

---

## Session Manager Lifecycle

**Creation:**

```
Local:   App starts → get-or-create local SessionManager (singleton)
SSH:     User picks ssh://user@host → create SessionManager, establish bridge
WSL:    User picks wsl://Ubuntu → create SessionManager, establish bridge
```

**What the session manager owns on the server:**
- A PowerShell runspace (command execution, tab completion, environment queries)
- The cwd (tracked after every command via `sm:complete`)
- The env vars (readable/writable via RPC)
- The shell config (login shell path, extracted PATH)
- The console process (implicit, for job output and system messages)
- The process collection (all PTY processes spawned through it)

**What the session manager does NOT own:**
- Desktop layout (GUI concern)
- Which process is foreground (GUI concern)
- Scroll position, render state (GUI concern)

**Reconnect:** When a connection drops, the session manager transitions to `reconnecting`. All processes remain in their current state on the server. On reconnect success, `sm:reconcile` reconciles process states. The session manager is the unit of reconnect — all processes on that connection reconnect together.

**Disposal:** When the last desktop disconnects from a session manager, the GUI detaches. The server-side session manager stays alive. On next connect to the same `connectionUri`, the existing server-side session manager is found and reattached.

**The local session manager is special:**
- Always exists (created on app start)
- Bridge is TCP to local SessionServer process
- If local SessionServer dies, it's fatal (all local sessions lost)
- Local SessionServer survives GUI restart (separate process)

---

## Process Lifecycle

### State Machine

```
running → backgrounded    (user action: pty:background, UI button)
running → exited          (process terminates)
running → detached        (GUI disconnect/shutdown)
backgrounded → running    (user foregrounds: UI click, pty:foreground)
backgrounded → exited     (process terminates while backgrounded)
backgrounded → detached   (GUI disconnect/shutdown)
detached → running        (reattach after GUI restart)
detached → exited         (died while detached, discovered on reconcile)
```

**Terminal state:** `exited` is irreversible.

**Dropped:** `suspended` — it's a bash-internal concept (SIGTSTP/SIGCONT) that the session server can't reliably track from outside the PTY.

**What each state means:**

| State | Server process | Output flowing | User can interact | Visible in desktop |
|---|---|---|---|---|
| running | alive | yes (to frontend) | yes | foreground or output stream |
| backgrounded | alive | buffered on server | no input routing | taskbar indicator |
| detached | alive | buffered on server | no | "reattach" affordance |
| exited | dead | no | no | exit code in output stream |

### Creation

Always through the session manager:

```
User types "vim file.txt"
  → Desktop PS recognizes TUI command (via sm:resolve-command)
  → Sends process:spawn to session manager
  → Session manager creates PTY with its cwd, env, shell
  → Returns process:created { processId, pid }
  → Desktop adds process, sets as foreground
```

### History

PTY history entries are created at lifecycle boundaries, not continuously:

```
PTY created    → system entry: "Started: vim file.txt"
PTY exited     → snapshot entry: { ansi buffer, exit code, duration }
PTY detached   → snapshot entry: { ansi buffer at detach time }
PTY killed     → snapshot entry + system entry: "Killed"
```

Job history entries are created per-output:

```
sm:exec { command: "Get-Process" }
  → sm:object entries appended to console process history
  → sm:complete entry appended with exit code
```

### The Console Process

Each session manager has an implicit console process. It's not an OS process — it's the history timeline for jobs and system messages. Always present, always "running."

The desktop's output stream is: render the foreground process's history. Foreground is PTY → show xterm. Foreground is console → show rich output blocks.

---

## CWD & Environment Model

### CWD Ownership

Session manager owns the canonical cwd. Updated after every `sm:exec` via the `sm:complete` response.

```
Session manager created → cwd = $HOME (server-side)
User runs "cd /project" → PS runspace does Set-Location
sm:complete returns cwd → session manager updates
Next sm:exec runs in new cwd
Next process:spawn inherits new cwd
Frontend status bar shows session manager cwd
```

**CWD is NOT synced from:**
- The frontend (frontend never tells server what cwd is)
- PTY processes (bash can cd wherever, that's its business)
- Stale snapshots (session manager's live cwd is truth)

### CWD Safety (US-15.1a)

CWD must NEVER silently redirect to an unexpected directory.

**On cd to nonexistent path:**
```
sm:exec { command: "cd /nonexistent" }
  → Set-Location fails
  → sm:error { error: "Path does not exist" }
  → sm:complete { cwd: "/still/the/old/path" }
  → CWD unchanged. User sees error.
```

**On session manager creation with bad cwd:**
```
sm:connect { connectionUri, requestedCwd: "/deleted/project" }
  → Server checks: does /deleted/project exist?
  → No: start in $HOME, include warning
  → sm:connected { cwd: "/home/user", warning: "Requested path does not exist" }
  → Frontend shows warning before prompt is active
```

### Environment Ownership

Session manager owns env vars. Updated via RPC.

```
Session manager created → env from login shell (ShellResolver.GetLoginShellPath())
sm:set-env-var → updates server-side env
sm:get-env-vars → returns current state
process:spawn → inherits env snapshot at spawn time
```

PTY processes inherit env at spawn time, then manage their own. `export FOO=bar` inside bash does not update the session manager. Same as tmux.

Jobs run in the session manager's PS runspace, so they see the live env. `$env:FOO = "bar"` in a job modifies the session manager's env directly.

### Shell Configuration

```
ShellConfig {
  loginShell: string              // from $SHELL or /etc/passwd
  extractedPath: string           // PATH from login shell -lic
  profileSourced: boolean         // whether profile was successfully loaded
  locale: string?                 // $LANG from server
}
```

Shell config extracted once on session manager creation. PATH passed to PowerShell runspace. PTY processes started with the login shell so `.bashrc`/`.zshrc` are sourced.

---

## Sizing Model

Dimensions live on the process, owned by the server.

```
Process {
  cols: number    // server-authoritative
  rows: number
}
```

**Lifecycle:**
1. Frontend measures viewport → calculates cols/rows
2. `process:spawn { cols, rows }` → server creates PTY at those dimensions
3. Server stores cols/rows on Process
4. Window resize → `process:resize { processId, cols, rows }` → SIGWINCH
5. Server updates Process.cols/rows

**Rules:**
- Frontend debounces resize events (~100ms)
- Server validates bounds (10-200 cols, 2-150 rows)
- Backgrounded processes: no resize sent. On foreground, frontend measures and syncs
- Tab switch: new xterm.js measures, sends resize if dimensions differ
- Console process has no dimensions (rich output, not terminal)
- On reconnect: frontend measures, compares with server's Process.cols/rows, syncs if different

**Tiling support:** Nothing blocks it. Per-process cols/rows means each tile sizes its process independently. `process:resize` works the same whether from a fullscreen terminal or a 30% split pane.

---

## Desktop PowerShell Control Plane

### GUI-Side PS Runspace

Lightweight, handles command bar input, slash commands, variable proxies.

**What it does:**
- Parses commands from the command bar
- Routes: slash command → local dispatch, TUI → process:spawn, otherwise → sm:exec
- Provides `$window` and `$p` scripting variables
- Delegates tab completion to session manager
- Runs local-only operations (desktop manipulation)

**What it does NOT do:**
- Execute user commands (session manager's runspace does that)
- Track cwd or env vars (session manager does that)
- Own persistent state (cheaply recreated on GUI restart)

### Variable Model

```powershell
$window                    # the current desktop
$window.Processes          # list of process proxies
$window.Foreground         # foreground process proxy
$window.SessionManager     # proxy to session manager

$p                         # alias for $window.Foreground
$p.Resize(120, 40)         # sends process:resize
$p.Background()            # sends process:background
$p.Kill()                  # sends process:kill
$p.History                 # the history timeline
```

Thin proxy objects. Method calls translate to bridge messages.

### Command Routing

```
User types input
  → Desktop PS evaluates:
    1. Starts with '/' → slash command (local dispatch)
    2. sm:resolve-command says TUI → process:spawn on session manager
    3. Otherwise → sm:exec on session manager
```

`sm:resolve-command` is an RPC to the session manager. Server is the single source of truth for command type resolution.

---

## Message Protocol

### Namespaces

```
sm.*          Session Manager operations
process.*     Process operations
desktop.*     Desktop state (GUI-side)
auth.*        Credential prompting
```

### Session Manager Messages

```
sm:connect          { connectionKind, connectionUri, requestedCwd? }
                    → sm:connected { sessionManagerId, cwd, env, shell, warning? }

sm:disconnect       { sessionManagerId }
sm:reconnect        { sessionManagerId }
sm:cancel-reconnect { sessionManagerId }

                    ← sm:state-changed { sessionManagerId, state, attempt? }

sm:exec             { sessionManagerId, command, executionId }
                    ← sm:output   { executionId, data }
                    ← sm:object   { executionId, data }
                    ← sm:error    { executionId, error }
                    ← sm:complete { executionId, exitCode, cwd }

sm:cancel           { sessionManagerId, executionId }

sm:get-env          { sessionManagerId }
                    → sm:env { user, hostname, cwd, gitBranch, shell, platform }

sm:get-completions  { sessionManagerId, input, cursorPosition }
                    → sm:completions { items[] }

sm:resolve-command  { sessionManagerId, command }
                    → sm:command-resolved { isPty, resolvedPath }

sm:set-env-var      { sessionManagerId, name, value }
sm:delete-env-var   { sessionManagerId, name }
sm:get-env-vars     { sessionManagerId }
                    → sm:env-vars { vars }

sm:reconcile        { sessionManagerId }
                    → sm:reconciled { alive[], exited[], lost[] }
```

### Process Messages

```
process:spawn       { sessionManagerId, command, args?, cols, rows }
                    → process:created { processId, pid, sessionManagerId }

process:input       { processId, data }
process:resize      { processId, cols, rows }

process:background  { processId }
process:foreground  { processId }
process:kill        { processId }
process:detach      { processId }
process:attach      { processId, cols, rows }

                    ← process:output       { processId, data }
                    ← process:exited       { processId, exitCode }
                    ← process:state-changed { processId, state }
```

### Key Changes From Current Protocol

1. `createSession` / `execute` / `pty:create` → `sm:exec` (jobs) and `process:spawn` (PTY)
2. Every message carries `sessionManagerId` or `processId` — no ambient "current session"
3. `correlationId` gone — `executionId` and `processId` known before request
4. `workspace:*` / `connection:*` → `sm:connect` / `sm:reconnect`
5. `pty:*` / `session:*` → `process:*`
6. `claude:*` / `copilot:*` → `process:spawn { command: "claude" }`

---

## Connection Resilience

### Reconnect Flow

1. SSH transport detects disconnect → `sm:state-changed { state: reconnecting }`
2. Exponential backoff: 1s, 2s, 4s, 8s, 16s, 30s cap
3. Unlimited attempts (no max — matches tmux behavior)
4. Each session manager reconnects independently
5. On success: `sm:reconcile` queries server's process list
6. Alive → reattach. Exited → report exit code. Lost → report as lost.

### Laptop Sleep/Wake

**Local sessions:** Survive sleep (frozen with GUI, resume on wake). No reconnect needed.

**Remote sessions:** TCP connections die during sleep. On wake, stale connections detected within 1-5 seconds. Auto-reconnect begins. Local sessions unaffected during remote reconnect.

### Typing During Disconnect

First failed send triggers disconnect state. UI shows indicator immediately. Keystrokes during disconnect are NOT auto-replayed on reconnect (safety — context may have changed). User re-types after reconnect.

---

## Migration From Current Architecture

### What Stays
- `SessionServer` daemon → becomes session manager server-side implementation
- `SessionBridge` / `ISessionBridge` → transport layer unchanged
- `LocalSessionBridge` / `WorkspaceConnectionManager` / `WslConnectionManager` → connection management
- `SessionStore` (SQLite) → desktop snapshot persistence (schema changes)
- Frontend store pattern (Svelte 5 runes) → unchanged
- Widget system / `OutputTypeRegistry` → unchanged
- Plugin system → unchanged

### What Gets Restructured

| Current | New | Notes |
|---|---|---|
| `SessionManager` (C#) | `SessionManager` | Bigger role: owns cwd, env, processes |
| `PtySessionManager` | Folds into `SessionManager` | Process collection moves to session manager |
| `PowerShellHost` | `SessionManager.Runspace` | PS runspace is part of session manager |
| `PtySession` | `Process` (kind: pty) | OS process wrapper |
| `ClaudeSessionManager` / `CopilotService` | Gone | AI sessions are PTY processes |
| `BackgroundProcessManager` | Gone | Background is a process state |
| `MessageRouter` + 20 handlers | 3 handler groups | `SmHandler`, `ProcessHandler`, `DesktopHandler` |
| `SessionContextManager` | Gone | Session manager IS the context |

### What Gets Removed

- `BackgroundProcessManager` — backgrounding is a process state
- `ClaudeSessionManager` / `ClaudeSession` — AI is `process:spawn { command: "claude" }`
- `CopilotService` — same, just a PTY process
- `AiChatMessageHandler` — collapses into `ProcessHandler`
- `TerminalExecutionHandler` — execution is `sm:exec` via `SmHandler`
- `BackgroundExecutionHandler` — gone with `BackgroundProcessManager`
- `SessionRegistry` / `DesktopRegistry` (KDL) — fully removed
- `ProcessSource` frontend type — replaced by `sessionManagerId`
- `SourceKind` enum — session manager knows its connection kind

### Frontend Store Changes

| Current | New |
|---|---|
| `desktop.svelte.ts` (1624 lines) | `desktop.svelte.ts` + `session-manager.svelte.ts` |
| `pty.svelte.ts` | `process.svelte.ts` |
| `ai-chat.svelte.ts` | Gone (PTY process in process store) |
| `connection.svelte.ts` | Folds into `session-manager.svelte.ts` |
| `process-state.svelte.ts` | `process.svelte.ts` |
| `session.svelte.ts` (profiles) | Stays |
| `execution-actions.svelte.ts` | Folds into `process.svelte.ts` |

### Server RPC Changes

| Current | New |
|---|---|
| `session.create/attach/detach/close/list/resize/input` | `process.spawn/attach/detach/kill/list/resize/input` |
| `ps.execute/cancel/getCompletions/...` | `sm.exec/cancel/getCompletions/...` |
| `ai.create/input/close` | `process.spawn/input/kill` |
| `file.read/write/serve` | `sm.file.read/write/serve` |
| `process.run` | `sm.process.run` |

### Migration Order

1. **Data model** — Define `SessionManager`, `Process`, `HistoryEntry` types in shared library
2. **Server-side session manager** — Refactor `SessionServer` to organize around session manager, fold `PtySessionManager` and `PowerShellHost` into it
3. **Protocol** — Implement new message namespaces, wire handlers
4. **Frontend stores** — New `session-manager.svelte.ts` and `process.svelte.ts`, migrate desktop store
5. **Remove dead code** — `BackgroundProcessManager`, `ClaudeSessionManager`, `CopilotService`, old handlers
6. **Desktop PS control plane** — Add `$window`/`$p` variables, command routing

---

## MVP Constraints

- One session manager per desktop (data model supports multiple, not enforced)
- `layout.kind = "single"` only (tiling types defined but unused)
- Desktop snapshots in GUI-side SQLite (not server-side yet)
- CWD tracked for session manager only (not PTY processes — future: OSC 7 shell integration)
- No `$window.Split()` (tiling future)
- Console process history not persisted across server restart (future: append to disk)
