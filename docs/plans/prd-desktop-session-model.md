# PRD: Desktop-Based Session Model with Unified Output Streams

**Status:** Draft
**Date:** 2026-02-20
**Supersedes:** Ygl772Pu72I9 (Windows Terminal-style tabs task)

## Overview

Replace the current dual tab system -- PowerShell rich tabs plus a PTY overlay layer -- with a unified desktop metaphor. Each tab becomes an empty desktop that hosts multiple processes sharing a single linear output stream. This eliminates the split between PowerShell session tabs and the xterm overlay, collapsing them into one coherent workspace model.

The current architecture has two parallel systems: `desktop.svelte.ts` manages desktops with processes, while `OverlayStack` in `App.svelte` handles view switching between the rich terminal, PTY terminals, and modals like `WorkspaceSessions`. The desktop model already tracks foreground/background process state (`DesktopProcess.state`), process sources (`ProcessSource`), and xterm snapshots (`OutputBlock` with `XtermSnapshot`). This PRD formalizes and extends that model to become the single source of truth for all session types.

## Core Concepts

### 1. Desktop = Tab

A tab creates an empty desktop with no default process. The user's first command -- entered via the command input with autocomplete -- determines the initial process (local PowerShell, SSH session, WSL connection, PTY command, etc.).

- Desktops are named, reorderable, and persistable.
- The "new tab" button (or connection dropdown) creates an empty desktop. No auto-spawned PowerShell session.
- Desktop identity is a UUID (`Desktop.id`), with a user-visible `name`.

### 2. Unified Output Stream

Each desktop has one linear scrollback (`Desktop.outputStream: OutputBlock[]`). All process output renders into this single stream:

- **PowerShell commands** produce rich output blocks: tables, widgets, error blocks, info messages. These are the existing `Execution` objects with their typed outputs (`text`, `object`, `error`, `info`).
- **Native/PTY apps** take over the full viewport as the foreground process. When a PTY process exits, its terminal buffer is captured as a collapsed summary block containing command name, duration, and exit code. The user can expand it to view the full ANSI snapshot.
- **System messages** (connection status, errors) appear as inline blocks in the stream.

The `OutputBlock` type already supports this with `type: 'rich' | 'xterm-snapshot' | 'system'` and the `XtermSnapshot` interface (`command`, `duration`, `exitCode`, `ansiBuffer`).

### 3. Foreground/Background Process Model

Each desktop has exactly one foreground process at a time:

- **Foreground:** The process whose output is actively displayed. For PowerShell, this is the command prompt and rich output. For PTY processes, this is a full-viewport xterm terminal.
- **Background:** Other running processes. Visible in a process taskbar/dock UI within the desktop. Each shows process name, state indicator, and source.
- **Transitions:** Foregrounding a process takes over the viewport. Backgrounding returns to the previous foreground process or an empty prompt.

The existing `Desktop.foregroundProcessId` field already tracks this. Process state transitions (`running`, `backgrounded`, `suspended`, `detached`, `exited`) are handled by `backgroundProcess()` and `foregroundProcess()` in the desktop store.

### 4. Multi-Source Panels

A single desktop can host processes from different connection sources simultaneously:

- Local PowerShell, a remote SSH htop session, and a WSL build command can all run within one desktop.
- The command autocomplete offers connection targets as suggestions, drawing from saved connections and reconnect history.
- Each process tracks its own source and I/O routing via `ProcessSource` (`kind`, `uri`, `hostname`, `cwd`).

### 5. Desktop Persistence

Desktop state is saved and restored across application restarts:

**Saved state:**
- Desktop name, ID, creation timestamp
- Process list with: ID, name, command, type, source routing, state, PID, CWD
- Foreground process ID
- Output stream history with collapsed xterm snapshots

**Restore behavior:**
- Reconnect detached sessions (processes with `state: 'detached'`)
- Restart session bridges for workspace/WSL/SSH sources
- Restore the output stream including collapsed xterm snapshots
- Graceful degradation: if a remote host is unreachable, mark affected processes as `detached` and show a reconnect option

The backend `DesktopRegistry` already handles atomic KDL file persistence at `~/.config/beagleterm/desktops.kdl`, with PID-based process validation on load.

## Data Model

### Backend (C#)

Existing structures in `src/BeagleTerm/Sessions/DesktopInfo.cs`:

```
DesktopInfo
  Id: string (UUID)
  Name: string
  Processes: List<DesktopProcessInfo>
  ForegroundProcessId: string?
  CreatedAt: DateTime

DesktopProcessInfo
  Id: string (UUID)
  Name: string
  Command: string
  Type: string ("powershell" | "pty")
  SourceKind: string ("local" | "ssh" | "workspace" | "wsl" | "docker")
  SourceUri: string?
  SourceHostname: string?
  Cwd: string?
  State: string ("running" | "backgrounded" | "suspended" | "detached" | "exited")
  Pid: int
```

No structural changes needed. The backend model already supports the full desktop session model.

### Frontend (TypeScript)

Existing structures in `src/BeagleTerm.Frontend/src/lib/types/desktop.ts`:

```
Desktop
  id: string
  name: string
  processes: DesktopProcess[]
  foregroundProcessId: string | null
  outputStream: OutputBlock[]
  createdAt: string

DesktopProcess
  id: string
  sessionId?: string
  type: ProcessType ("powershell" | "pty")
  name: string
  command: string
  state: ProcessState ("running" | "backgrounded" | "suspended" | "detached" | "exited")
  source: ProcessSource
  startedAt: string
  exitCode?: number
  pid?: number

ProcessSource
  kind: SourceKind ("local" | "ssh" | "workspace" | "wsl" | "docker")
  uri?: string
  hostname?: string
  cwd?: string

OutputBlock
  id: string
  type: OutputBlockType ("rich" | "xterm-snapshot" | "system")
  processId: string
  timestamp: string
  executionId?: string
  snapshot?: XtermSnapshot
  message?: string

XtermSnapshot
  command: string
  duration: number
  exitCode: number
  ansiBuffer: string
```

No structural changes needed. These types already describe the target model.

### Per-Process Execution State (Frontend Runtime)

The desktop store maintains a `Map<string, TabState>` keyed by process ID:

```
TabState
  executions: Execution[]
  currentExecutionId: string | null
  history: HistoryEntry[]
  historyIndex: number
  inputBuffer: string
```

This is runtime-only state -- not persisted across restarts.

## Key Changes from Current Implementation

### Eliminate Dual Tab Systems

**Current:** Desktop tabs manage process state, but `OverlayStack` in `App.svelte` separately manages view switching with z-index layering and a `.hidden` class for backgrounded views. PTY terminals render in an overlay on top of the rich terminal.

**Target:** The desktop is the sole container. The foreground process determines what renders in the viewport. No overlay stack needed -- the desktop component itself switches between rich output view (when PowerShell is foreground or no foreground process) and xterm view (when a PTY process is foreground).

### Eliminate WorkspaceSessions Modal

**Current:** `WorkspaceSessions` is a modal dialog (referenced in `pty.svelte.ts`) for managing remote connections.

**Target:** Connection management moves into the command autocomplete. Typing a command shows connection targets as suggestions. Saved connections and recent history appear as autocomplete entries. No separate modal.

### New Xterm Exit Capture Block

**Current:** The `createXtermSnapshot()` function in the desktop store already creates `OutputBlock` entries with type `xterm-snapshot`. The `DesktopProcess` cleanup on `pty:exited` uses `queueMicrotask` to defer removal so buffer capture can complete.

**Target:** Formalize this into a visible collapsed block in the unified output stream. The collapsed state shows: command name, duration, exit code. Expanding reveals the full ANSI buffer rendered in a read-only xterm instance.

### Empty Tab Creation

**Current:** `createDesktop()` creates an empty desktop (no auto-spawn), but `createPowerShellProcess()` is typically called immediately after.

**Target:** `createDesktop()` remains the only action on new tab. The command input appears immediately, and the user's first command determines the initial process type.

### Process Taskbar UI

**Current:** Background PTY processes are tracked in state (`backgroundedPtyProcesses`, `detachedPtyProcesses` derived values) but lack a dedicated UI within the desktop view.

**Target:** Each desktop renders a taskbar/dock strip showing all processes. Each entry shows: process name, state icon, source indicator. Click to foreground. Right-click for background/kill/detach actions.

### Simplified Connection UI

**Current:** Connection dropdown next to tabs, plus `WorkspaceSessions` modal.

**Target:** The connection dropdown (if retained) only creates an empty desktop. Connection target selection happens via autocomplete inside the desktop's command input. Reconnect history surfaces as autocomplete suggestions.

## UI/UX Changes

1. **Tab bar:** Each tab is a desktop. New tab creates an empty desktop. Tab shows desktop name (double-click to rename, already implemented).

2. **Desktop viewport:** Renders the foreground process output. For PowerShell: rich scrollback with command input at bottom. For PTY: full-viewport xterm terminal. For no foreground process: command input with autocomplete.

3. **Process taskbar:** Horizontal strip within each desktop (bottom or side) showing all processes. Foreground process is highlighted. Background processes show state badges. Click to switch foreground.

4. **Command autocomplete:** Extended to offer connection targets (local, saved SSH hosts, WSL distros, workspace servers). First command in an empty desktop creates the initial process. Subsequent commands either execute in the foreground PowerShell or launch new processes.

5. **Xterm snapshot blocks:** When a PTY process exits, its buffer appears as a collapsed block in the output stream. Shows command, duration, exit code. Click to expand and view full ANSI output.

## Out of Scope

- Split pane / tiling within a desktop
- Drag processes between desktops
- Desktop templates or presets
- Process grouping or hierarchy within a desktop

## Implementation Notes

- The data model is already in place. `DesktopInfo`/`DesktopProcessInfo` (backend) and `Desktop`/`DesktopProcess` (frontend) support the full target model.
- The desktop store (`desktop.svelte.ts`) already handles process lifecycle, foreground/background transitions, persistence, and xterm snapshot capture.
- The main work is UI: replacing the overlay-based view switching with desktop-driven rendering, building the process taskbar component, extending command autocomplete with connection targets, and rendering xterm snapshot blocks in the output stream.
- Backend changes are minimal. The `MessageRouter` already routes by transport kind. `DesktopRegistry` already persists and restores desktop state with PID validation.
- Migration: existing saved desktops load as-is. The KDL persistence format does not change. Users with existing sessions see them restored into the new UI.
