# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What This Is

BeagleTerm is a Photino.NET desktop terminal application with a Svelte 5 frontend and a PowerShell SDK backend. It supports multi-workspace desktops, local PowerShell sessions, PTY (TUI) mode, SSH/WSL remote sessions, AI chat integration (Claude + Copilot), and a rich object rendering system.

## Commands

### Backend (.NET)

```bash
# Run dev server (backend only, for E2E testing)
# The build auto-builds BeagleTerm.SessionServer into the output directory.
# If the session server DLL is missing, all createSession calls will fail.
# To skip: -p:SkipSessionServer=true (disables both local and linux-x64 builds)
PSHOME=$(dirname $(which pwsh)) dotnet run --project src/BeagleTerm/BeagleTerm.csproj \
  -p:SkipFrontend=true -- --dev-server --port 5280

# Run unit tests
dotnet test tests/BeagleTerm.Tests/

# Run a single test class
dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~PowerShellHostTests"

# Run only non-Live tests
dotnet test tests/BeagleTerm.Tests/ --filter "Category!=Live"
```

### Frontend (Svelte 5)

```bash
cd src/BeagleTerm.Frontend
pnpm install
pnpm dev          # Vite dev server on :5273, proxies /ws to :5280
pnpm build        # Outputs to ../BeagleTerm/wwwroot
```

### E2E Tests (Playwright)

E2E tests require both servers running. Tests must be run from WSL; the .NET backend can also run on WSL.

```bash
# Start backend (WSL or Windows)
PSHOME=$(dirname $(which pwsh)) nohup dotnet run \
  --project src/BeagleTerm/BeagleTerm.csproj \
  -p:SkipFrontend=true -- --dev-server --port 5280 > /tmp/backend.log 2>&1 &

# Start frontend
cd src/BeagleTerm.Frontend && pnpm dev &

# Run all E2E tests
cd tests/playwright && pnpm test

# Run a single test file
cd tests/playwright && npx playwright test tests/desktops.spec.ts

# Run with browser visible
cd tests/playwright && pnpm test:headed
```

> **Important**: The backend must be restarted between large test runs — running 70+ tests sequentially can exhaust PowerShell runspace resources. The health endpoint `http://localhost:5280/health` returns 200 even when sessions can't be created.

### Full Build

```bash
./scripts/build.sh          # Release build for all platforms
./scripts/build.sh Debug    # Debug build
./scripts/deploy.sh wsl     # Deploy to WSL home directory
./scripts/deploy.sh windows # Deploy to Windows home directory
./scripts/deploy.sh all     # Both
```

## Architecture

### Session Model (tmux-like)

BeagleTerm follows a **tmux-like architecture** where all session state lives on the remote session server, not the GUI:

- **Session server is the source of truth**: PTY sessions, AI chat sessions (Claude/Copilot), desktop layout, execution history, and command history all persist on the server
- **GUI is a thin attach/detach client**: renders server state, sends user input, but owns no critical state. If the GUI dies or VPN drops, nothing is lost on the server
- **Remote /commands use remote resources**: `/claude` on a WSL workspace runs Claude CLI on the WSL host, not the Windows GUI. Same for `/edit`, `/view`, etc.
- **Per-connection persistence**: each connection gets its own session state (not shared between users), but state survives across reconnects — detach and reattach like tmux
- **The pipe/connection is the storage source**: the session bridge to the remote server is the source of truth for all desktop state

This architecture is partially implemented:
- **Done**: PTY sessions live on the server with attach/detach support
- **In progress**: `LocalSessionBridge` unifying local sessions to use the same bridge abstraction as remote — this must complete before migrating other state
- **Blocked**: AI chat sessions (Claude/Copilot), desktop layout, and execution history are still GUI-side, waiting on LocalSessionBridge unification

### Communication Model

The frontend and backend communicate entirely through typed messages:

- **Frontend → Backend**: `send(type, payload)` from `$lib/stores/messages.ts`
- **Backend → Frontend**: `IMessageTransport.Send(type, payload)` from `MessageRouter.cs`
- **Frontend subscriptions**: `on(type, handler)` — plain EventEmitter, not reactive

In dev mode the transport is WebSocket (`/ws` proxied by Vite). In production it's Photino's native bridge (`window.external.sendMessage` + `chrome.webview` on Windows WebView2).

`MessageRouter.cs` is the central backend dispatcher — it handles all message types and owns the session managers.

### Frontend State (Svelte 5 Runes)

All global state lives in `.svelte.ts` store files using `$state`/`$derived`. See `flush-sync` rule for the critical `flushSync()` requirement when updating state from WebSocket handlers. See `/add-store` skill for the full store creation pattern.

Key stores: `desktop.svelte.ts`, `pty.svelte.ts`, `ai-chat.svelte.ts`, `messages.ts` (non-reactive bridge singleton).

### Theming (Light/Dark)

The frontend uses an **intent-based theme system** under `src/lib/theme/`:

- **Intent slots** (`slots.ts`): semantic color tokens named by purpose (`surface-base`, `text-muted`, `intent-error`, `diff-added`, `ansi-*`, …), never by color. `THEME_SLOTS` is the authoritative list; `TokenMap` enforces every theme defines every slot.
- **One definition file per theme** (`themes/dark.ts`, `themes/light.ts`): a flat slot→color map. Dark is the original VS Code palette; light is VS Code Light+.
- **Runtime store** (`theme.svelte.ts`): applies the active theme's tokens to `document.documentElement` as `--<slot>` CSS custom properties **and** feeds the JS-driven surfaces — xterm (via a live-terminal registry; `getXtermTheme()`) and CodeMirror (via a `Compartment`; see `codemirror-theme.ts`). `themeStore.init()` runs in `main.ts` before mount.
- **OS-driven**: appearance follows `matchMedia('(prefers-color-scheme: dark)')` — OS dark → dark, otherwise light — and re-themes live on change. `setTheme(id)` exists for a future manual toggle (no UI yet). WebView2 follows the OS by default (`PreferredColorScheme=Auto`; the Photino host does not override it).
- **`global.css`** holds the dark-valued `:root` fallback (correct pre-mount paint) plus legacy-name aliases (`--bg-primary` → `var(--surface-base)`, etc.).

**Rule for new UI: use `var(--<slot>)`, never hardcoded hex.** If no intent fits, add a slot to `slots.ts` + both theme files + the `global.css` fallback (a test asserts completeness). Leave *computed* colors (e.g. `` `rgb(${gray},…)` `` heatmaps/DAG hues) alone. E2E coverage: `tests/playwright/tests/theme.spec.ts`.

### Desktop/Process Model

- **Desktops**: Multiple independent workspaces (like browser tabs), each with its own process list
- **Processes**: PowerShell (`createSession`) or PTY (`pty:create`) sessions within a desktop
- **Foreground process**: Only one process is active per desktop; others are backgrounded
- **Execution queue**: Each session gets a `Channel<Func<Task>>` to prevent concurrent execution

State isolation: switching desktops switches the active view; all output, history, and PTY state is per-process.

### Rich Output vs PTY Mode

The app switches between two output modes per-command:

- **Rich mode**: PowerShell objects rendered as Svelte widgets via `OutputTypeRegistry` + `__BeagleWidget` PSTypeName property
- **PTY mode**: xterm.js terminal emulation for TUI apps (vim, htop, etc.)

Mode switching is automatic based on whether the command launches a TUI process.

### Remote Sessions (SSH/WSL)

- SSH connections use Tmds.Ssh; WSL uses `wsl.exe`
- `BeagleTerm.SessionServer` runs as a daemon on the remote host
- Transport: JSON-RPC over stdin/stdout through SSH exec channel (`ISessionBridge`)
- Auto-deploy: WSL connections copy server binaries from `{AppDir}/session-server/linux-x64/` into WSL on first connect
- Message routing: `MessageRouter` detects `TransportKind=="workspace"` or `"wsl"` and routes `terminal:execute` through the remote host's PowerShell
- Deployment topology (FD vs SC, probe logic, stale-binary detection): see [`docs/features/session-server-deployment.md`](docs/features/session-server-deployment.md)

### PowerShell Integration

**PSHOME must be set** to `AppContext.BaseDirectory` before any PS SDK calls — the SDK is hosted outside `pwsh.exe` and needs to find its assemblies.

```csharp
Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);
```

**No `PublishSingleFile`** — `PSSnapInReader` uses `Assembly.Location` which is null in single-file bundles.

`PowerShellHost.cs` is the core wrapper; it exposes:
- `ExecuteAsync()` — runs commands, captures output as typed objects
- Object converters registered per-type (`IObjectTypeConverter`)
- `SmartCompletionProvider` for context-aware tab completion

### Event Subscription Discipline

Bare `+=` on singleton / long-lived events (e.g. `WorkspaceConnectionManager.Default.ConnectionStateChanged`) is a review smell — it leaks listeners across GUI reconnects and N-fold-duplicates events. **Wrap with `EventSubscriptionTracker.Track(subscribe, unsubscribe)`** so `Dispose()` reverses the subscription in reverse order. See `.claude/rules/event-subscriptions.md` for the full rule.

**Lint** (`tools/lint/check-event-subscriptions.sh`, also `.ps1`) greps `src/**/*.cs` for bare `+=`, skips tracker lambdas (lines with `() =>`), and fails the build unless each site is either tracker-wrapped or listed in `tools/lint/event-subscription-allowlist.txt` with rationale. CI wires this via `.github/workflows/event-subscription-lint.yml`.

```bash
bash tools/lint/check-event-subscriptions.sh            # CI / Linux
bash tools/lint/check-event-subscriptions.sh --inventory # dump all callsites
pwsh tools/lint/check-event-subscriptions.ps1           # Windows dev
```

### Adding New Features

Use these skills for step-by-step guidance:
- `/add-widget` — Add a new rich output widget type (full stack)
- `/add-handler` — Add a new backend message handler
- `/add-store` — Create a new Svelte 5 rune store
- `/add-service` — Add a new BeagleTerm.Services service
- `/add-e2e-test` — Write a new Playwright E2E test

**A feature that reads files, runs processes, or otherwise needs to work uniformly
across local/WSL/SSH belongs on the capability plane, not in the GUI.** The recipe is
**DTO contract + server handler + thin proxy + renderer, with zero transport edits**:

1. Add typed request/response DTOs + a capability id to the shared `BeagleTerm.Capabilities` assembly.
2. Add a `CapabilityHandler` under `src/BeagleTerm.SessionServer/Capabilities/` that owns the logic (run **and** parse), and register it in `CapabilityComposition`.
3. Add a thin `CapabilityProxy` under `src/BeagleTerm/Capabilities/` that forwards through `ISessionBridge`, plus a thin `*:MessageHandler` for the frontend message surface.
4. Render the typed DTO in a Svelte component/store — no client-side parsing of raw output.

**Invariant:** capability handlers + proxies never reference `LocalSessionBridge` /
`WslConnection` / `WorkspaceConnection`, and feature code never branches on
`IsRemote` / `IsLocal`. Channel-specific code lives only in the bridges + genuine
perf concerns (streaming, chunking, compression). Enforced by
`CapabilityBoundaryInvariantTests` (runs in the fast test gate). See
[`docs/architecture/capability-plane.md`](docs/architecture/capability-plane.md).

## Known Issues

- `ExecuteAsync_AddsToHistory` unit test always fails locally (reads real PS history)
- `ClaudeSessionTests.Exited_FiresWhenProcessExitsNaturally` is timing-sensitive
- Frontend bundle >500KB Vite warning is pre-existing and non-critical
- WebSocketTransport sends are serialized per-client via a bounded outbound `Channel<string>` drained by a single writer task (the only caller of `SendAsync`); `Send()` enqueues without blocking. This prevents the "outstanding SendAsync" race that silently drops messages (superseding the earlier SemaphoreSlim approach). See `WebSocketTransport.ClientState`.
