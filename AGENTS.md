# BeagleTerm

Photino.NET desktop terminal. Svelte 5 frontend (`src/BeagleTerm.Frontend`), .NET backend
(`src/BeagleTerm`), PowerShell SDK, and a session server (`src/BeagleTerm.SessionServer`)
that runs locally or on a WSL/SSH host.

## Commands

**Run these through `tman` (`.tman.kdl`), not raw.** Every tman invocation sweeps
orphans, which is what stops stray SessionServer daemons and `dotnet watch` hosts from
accumulating — the cause of the recurring MSB3021/MSB3027 build-lock failures and of
port-5280 collisions. Raw `dotnet test` / `pnpm dev` skip that sweep.

```bash
tman gate                  # THE per-change gate: ~45s, ~2056 tests
tman build                 # supervised solution build
tman check                 # svelte-check          tman vitest   # frontend unit tests
tman ls                    # what is running       tman clean    # reap orphans

# Dev servers — always named singletons, so a restart replaces rather than races :5280
tman run --name backend  --replace --alias backend    # :5280
tman run --name frontend --replace --alias frontend   # :5273 (binds IPv4 on purpose)

# E2E (needs the dev servers up)
tman fixtures                              # Docker SSH auth-matrix + PTY fixtures
tman run --name backend --replace --alias backend-e2e   # backend + SSH fixture aliases
tman e2e                                   # full suite
tman e2e1 -- tests/pty.spec.ts             # one spec (args forwarded to playwright)

tman testf -- "FullyQualifiedName~FileTree"    # focused unit filter
tman unlock                                    # free Debug DLL locks
tman stop-daemon                               # stop the persistent local SessionServer

# Windows desktop app
tman publish-win           # -> publish/win-x64 (clean, embed servers, verify)
tman install-win           # -> %USERPROFILE%\.local\opt\beagle-term + Start Menu
tman verify-package        # audit a package directory
```

**A published app needs `BeagleTerm.SessionServer.dll` next to its binary.**
`LocalSessionBridge.FindServerBinary()` probes `AppContext.BaseDirectory`; its other probe
is a dev-tree path that does not exist in an install, and the "falling back to in-process"
branch does NOT yield a working bridge — every local session fails with *"Local SessionServer
bridge is not available"* while the window still opens. `scripts/build.sh` and
`scripts/publish-windows.ps1` both publish the local server into each app dir, and
`scripts/verify-package.ps1` fails the build if it is absent. The
`session-server/<rid>{,-fd}` directories are a different thing — payloads pushed to
WSL/SSH hosts, not the local daemon.

**`dotnet publish` does not clean its output**, so a stale package ships silently. Both
publish paths `rm -rf` the output dir first; this is how six-month-old session servers got
into a "fresh" build.

**The fast gate excludes whole namespaces** (`.Integration.`, `.SessionServer.`, `.Copilot.`,
`.Acp.`). A criterion "proven" by a filter that excludes its own tests is false assurance —
run the specific filter too and confirm a nonzero count.

**SSH E2E needs `backend-e2e`, not `backend`.** It supplies two things a plain dev backend
lacks. `-SshTestState` points at `tests/playwright/.ssh-test-state/` so `beagle-test-ssh*`
resolves — `playwright.config.ts` injects those vars only for the backend *it* starts (CI
webServer) — and never touches user/system SSH files. `-IsolatedRuntime` gives the local
daemon its own socket namespace: `SocketPathBuilder` falls back to
`{Temp}/beagle-term-{UID|UserName}`, so by default the dev backend, an **installed app**, and
any other checkout all share one discovery file and therefore one daemon. Symptom when they
collide: a different E2E test fails on each run, because the tests are sometimes driving a
daemon spawned by the installed Release build instead of the dev tree.

**The frontend must bind IPv4.** Bare `pnpm dev` binds `::1`, and `BASE_URL=http://127.0.0.1:5273`
then cannot reach it — every test fails at `waitForSession` as if the app were dead. The
`frontend` alias passes `--host 127.0.0.1`.

## Architecture

**Session server is the source of truth** (tmux model). It owns PTY sessions, AI chat,
desktop layout, and execution history; they survive GUI death and reconnects. The GUI is a
thin attach/detach client that owns no critical state. Remote `/commands` use remote
resources — `/claude` on a WSL workspace runs the CLI on that WSL host.

Migrated and server-owned today: PTY sessions, AI chat (`AiSessionManager`, `AiRpcHandler`,
`CopilotRpcHandler`, `AcpRpcHandler`), desktop layout (`Services/Layout/LayoutService.cs` +
`App/Handlers/LayoutHandler.cs`), execution history (`SmRpcHandler.sm.getHistory`).

**Capability plane.** Features that read files or run processes belong here, not in the GUI.
Recipe: DTO in `BeagleTerm.Capabilities` → handler in `SessionServer/Capabilities/` (owns run
*and* parse) → thin proxy in `BeagleTerm/Capabilities/` → renderer. **Zero transport edits.**
Handlers/proxies never name `LocalSessionBridge`/`WslConnection`/`WorkspaceConnection`, and
feature code never branches on `IsRemote`/`IsLocal`. Enforced by
`CapabilityBoundaryInvariantTests` in the fast gate.

**Transports.** `WorkspaceConnection` (SSH, Tmds.Ssh) and `WslConnection` share
`RemoteConnectionBase` (bridge/watchdog/verify) and `RemoteConnectionManagerBase`
(reconnect/backoff/locks). SSH deliberately keeps a richer reconnect path than WSL via
overridable hooks — base defaults encode the lean WSL behavior, so a missed hook degrades
toward WSL rather than silently granting it SSH's events. Don't unify the asymmetries:
verify budgets (SSH 5s / WSL 15s) and connect timeouts (SSH 120s / WSL 180s) differ on
purpose.

**Deploy topology.** FD (`linux-x64-fd`, needs .NET 10+) vs SC (`linux-x64`, self-contained).
`ServerDeployment.IsDotNetCompatible` is the **sole** judge — never re-decide it elsewhere.
`ServerDeployment.SelectEmbeddedServer`/`ResolveLocalVersionHash` are the single decision
points for directory selection and the local hash.

**WebSocket sends.** `WebSocketTransport` serializes per-client through a **bounded outbound
`Channel<string>` drained by one writer task** — the only caller of `SendAsync`. `Send()`
enqueues without blocking. This supersedes an earlier `SemaphoreSlim` approach; do not
reintroduce it. The CLR allows one outstanding `SendAsync` per socket, and racing it
silently drops messages (classically `ps.complete`).

**PowerShell.** `PSHOME` must be set to `AppContext.BaseDirectory` before any SDK call. No
`PublishSingleFile` (`PSSnapInReader` needs `Assembly.Location`).

## Security requirements

These are load-bearing, not style. The daemon runs with the connecting user's uid and is
reachable over SSH-forwarded sockets, so an authenticated client is the threat model.

1. **Contain paths at capability boundaries.** `GitRpcHandler.ResolveContainedChild` +
   `EnsureHandleRemainsContained` is the reference implementation: per-segment reparse-point
   checks *plus* a post-open `GetFinalPathNameByHandle` check to close the TOCTOU. Copy that
   shape for any new file-touching capability.
   **`FileRpcHandler.ResolveRemotePath` is not containment and never can be** — the file tree
   and viewer browse the whole host by design, so `file.*` is an arbitrary-filesystem capability
   bounded by the daemon's uid. It rejects `..`, and it *does* contain a **relative** path to the
   session cwd (normalize, then re-check against the root), but an absolute path is normalized
   and allowed. Anything that needs real containment resolves through `ResolveContainedChild`.
2. **Validate bounds before allocating.** Every `file.*` path caps at `FileRpcHandler.MaxFileBytes`
   (50 MB) — read, write, and serve alike, so no one path is the cheap way in. `file.read` takes
   an optional `maxBytes` that truncates *on the host* (it only narrows the cap, never widens it)
   and reports the file's real byte length alongside a `truncated` flag; callers must not read a
   file to infer its size — use `file.stat`. `ServerClient.ReadLineAsync` frames lines by hand and
   bounds the accumulation at `MaxFrameChars`, because `StreamReader.ReadLineAsync` would let a
   newline-less frame grow until the daemon OOMs and takes every live PTY session with it.
3. **Never leak internals in errors.** Public RPC errors are allowlisted; bridge errors are
   sanitized at the GUI boundary. Return an allowlisted message, log the detail.
4. **Never touch user/system SSH files.** Test fixtures write only to
   `tests/playwright/.ssh-test-state/`; the app is pointed there via
   `BEAGLETERM_SSH_KNOWN_HOSTS` (`SshPtyTransport.ApplyIsolatedKnownHosts`).
5. **Never commit `packages.lock.json` RID churn.** A Windows restore/build strips the
   `net10.0/linux-x64` sections from `BeagleTerm.Capabilities`, `.Core`, and `.Services`.
   Committing that breaks remote SC deploy while every Windows build stays green.
   `git checkout` those three after any solution-wide restore.

Verify: `pwsh scripts/verify-current-source-security.ps1` (clean NuGet root, lockfile
snapshots, runs the Git/process-runner security suites).

## Rules

Non-obvious invariants live in `.claude/rules/`. Read the one that matches before editing:
`tmux-architecture`, `session-bridge-first`, `capability` boundary (see above),
`deployment-topology`, `event-subscriptions` (bare `+=` on singletons is CI-blocked),
`flush-sync` (`$state` mutated in a WebSocket `on()` needs `flushSync`), `correlation-ids`
(never match on a null sessionId), `single-source-of-truth`, `no-dom-state`,
`uniform-pty-behavior`, `message-naming` (`domain:action`), `e2e-test-requirements`,
`test-multi-desktop`, `port-configuration`, `god-objects`, `cleanup-on-destroy`,
`svelte-component-patterns`.

## Gotchas

- Running app/daemon lock Debug DLLs (MSB3021/27) → `tman unlock`. Routing work through
  tman in the first place prevents the accumulation that causes this.
- Restarting the dev server does **not** reload the session server → `tman stop-daemon`
  (`--stop-local` is a SessionServer mode; running it on BeagleTerm.exe launches the GUI).
- `ExecuteAsync_AddsToHistory` always fails locally (reads real PS history).
- Frontend bundle >500KB Vite warning is pre-existing.

<!-- agnt:begin (managed by `agnt run` — do not edit inside this block) -->
agnt MCP server = browser superpowers for AI coding agents. Tools below live on the `agnt` MCP server. Call as MCP tools directly. NOT shell. NOT `agnt <tool>` CLI.

If `agnt` tools are missing from your MCP list: check `slop-mcp` — agnt may be registered there. Use `slop-mcp` `execute_tool {mcp_name:"agnt", tool_name:"...", parameters:{...}}` as fallback. Reconnect via `manage_mcps {action:"reconnect", name:"agnt"}` if cached/disconnected.

## CRITICAL: Use proc for dev servers and long-lived builds

**Never run dev servers or long-lived builds via the Bash tool.** Use the agnt `proc` MCP tool so the daemon can stream output, capture errors, and surface logs to the browser.

Bad (blocks the agent loop, no live output, no agnt integration):

```plain
Bash: npm run dev
Bash: go run ./cmd/server
Bash: cargo watch -x run
Bash: make build
```

Good (returns immediately, output streamed and captured):

```plain
proc {action: "run", id: "dev", command: "npm run dev"}
proc {action: "output", id: "dev"}     // pull recent output lines
watch {target: "process", process_id: "dev"}  // get a streaming monitor command for live tailing
```

Pattern: `proc run` to start, `proc output` to inspect, `watch` to follow live, `proc stop` to terminate. The `agnt hook check-bash` interceptor will block raw `npm run`/`yarn`/`go run`/etc. via the PreToolUse hook when wired into `~/.claude/settings.json`.

## agnt Tools (trigger → tool → skill for depth)

- errors anywhere → `get_errors {}` (legacy) / `get_incidents {}` (authoritative, pipeline on) · skill: `/agnt:check-errors`, `/agnt:error-monitor`
- dev server / process → `proc` (run/output/stop/list) · skill: `/agnt:process-proxy`
- what user sees now → `currentpage {}` · skill: `/agnt:current-page`
- reverse proxy + browser JS → `proxy` (start/list/exec/screenshot) · skill: `/agnt:dev-proxy`, `/agnt:browser-debug`
- HTTP traffic → `proxylog` (filter type/body) · skill: `/agnt:review-api`
- viewport audit → `responsive_audit` (mobile/tablet/desktop) · skill: `/agnt:responsive-check`
- headless drive → `automation` (screenshot/navigate/evaluate)

## Debugging Workflow

Broken thing → MCP tools, this order:

1. `get_incidents {}` / `get_errors {}` — first always
2. `currentpage {}` — what user sees
3. `proc {action:"output", id:"..."}` — crash/build output
4. `proxylog {action:"query", types:["error"]}` — HTTP/API fail
5. `proxy {action:"exec", id:"...", code:"..."}` — diagnostic JS
6. screenshot if visual

Browser messages include `proxy: <id>` as tool scope. Copy it into `proxy_id` (or `id` for proxy actions). A `proxy_id required` response is an argument-validation error and often lists a running proxy; it is not evidence that the dev server is down. Check `proc` status/output before claiming a process stopped.

## Common Patterns

- page blank → get_errors → proc output
- API 500 → proxylog query endpoint
- style wrong → responsive_audit + screenshot
- click dead → proxy exec → pointer-events / overlays / z-index
- crashed → proc output → restart

## Configured Scripts

- **backend**: `pwsh -NoProfile -File scripts/start-backend.ps1 -Port 5280` (autostart)
- **frontend**: `pnpm dev` (autostart)

## Configured Proxies

- **frontend-proxy**: http://localhost:5273 (autostart)

## Process Management

- `proc {action:"list"}` — all processes + states
- `proc {action:"output", id:"..."}` — recent lines
- `proc {action:"stop", id:"..."}` then `proc {action:"run", script:"..."}` — restart
- `proxy {action:"list"}` — all proxies + states
- `proxy {action:"exec", id:"...", code:"..."}` — JS in browser
- DO NOT start already-running process/proxy

## Browser debugging helpers
Prefer __devtool.* helpers over raw document.*/window.*/getBoundingClientRect.
Call `proxy exec search: X` before writing raw JS.
Use `proxy exec describe: name` for full signature + example.
Symptom→helper (the decisive evidence is runtime state, not the source):
- z-index/layering wrong → __devtool.getStacking (stackingRoot + rootTrigger), not a bigger z-index.
- position:fixed scrolls/mispositions → __devtool.getContainer (trappedBy ancestor).
- element clipped/hidden → __devtool.findOverflows / isVisible.

### logging
- `log(message, level?, data?)` — Send a custom log message to the proxy server
### screenshot
- `screenshot(nameOrOptions?, selector?)` — Capture a screenshot of the page or a specific element
### inspection
- `inspect(selector)` — Get comprehensive inspection of an element (combines multiple inspection calls)
- `getElementInfo(selector)` — Get comprehensive information about an element
- `getComputed(selector, properties?)` — Get computed CSS styles for an element
- `getStacking(selector)` — Get stacking context information for an element: whether it creates its own context (and via which CSS property), the nearest ancestor stacking root that its z-index actually resolves against, the property that made that root a context (rootTrigger), and the full ancestor chain. Use this before changing z-index — the "z-index does nothing" bug is almost always a cross-stacking-context comparison, fixed by removing/moving rootTrigger, not by a bigger number.
- `getContainer(selector)` — Resolve the containing block for a positioned element and surface the ancestor property that traps a position:fixed element (transform, filter, will-change, contain) — the distant cause behind "my fixed element scrolls away / is mispositioned" that is invisible in source.
### layout
- `findOverflows()` — Find elements causing horizontal overflow
- `findStackingContexts()` — Find every stacking context in the document, each with the exact CSS trigger(s) that created it. Detects the full spec trigger set — positioned+z-index, opacity, transform, filter, backdrop-filter, perspective, clip-path, mask, mix-blend-mode, isolation:isolate, will-change, contain, and flex/grid children with z-index — not just the obvious four. Each trigger is {property, value} so the agent sees the removable cause.
- `diagnoseLayout(selector?)` — Run comprehensive layout diagnostics
### accessibility
- `auditAccessibility()` — Run accessibility audit on the page
- `getA11yInfo(selector)` — Get accessibility information for an element
- `getContrast(selector)` — Calculate color contrast ratio for text
### audit
- `auditPageQuality()` — Comprehensive page quality audit
- `auditDOMComplexity()` — Analyze DOM complexity and depth
### interactions
- `interactions.getLastClickContext(trailMs?)` — Get last click with surrounding mouse trail
### mutations
- `mutations.highlightRecent(duration?)` — Visually highlight recently added elements
<!-- agnt:end -->
