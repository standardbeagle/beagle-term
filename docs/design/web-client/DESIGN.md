# BeagleTerm paired web/mobile client + auto-continue — design (approved 2026-12-05)

Paths are relative to the repository root.

## Decisions the user made
- **Network:** Tailscale only. The web host binds 127.0.0.1 and is published with `tailscale serve --bg --https=8443 http://127.0.0.1:<port>` (a real cert on `<machine>.<tailnet>.ts.net`). Settings detects `tailscale status --json` and runs serve only when the user clicks. No LAN mode in v1.
- **Window not required:** a separate headless process, `BeagleTerm --serve`, started from Settings → Remote access or `bctl web start`, optionally at login.
- **Typing:** agent terminals yes (compose box, quick answers, key bar). Plain shells only with a per-device "Full terminal" scope, off by default. A phone NEVER resizes or attaches a desktop PTY.
- **Approvals:** an agent's own questions (`surface_ask`) with a tap. `UserConsent` (force:"user") cards need WebAuthn user verification (Face ID / fingerprint). Secrets and SSH credential prompts are never answerable from a phone.
- **Device approval:** only in the user's desktop window, never from a device, a terminal or the CLI. A web host on a computer with no desktop window (a Linux server reached over SSH) is paired from the window that is attached to that computer's session server: "Window pairs it remotely" (2026-12-10; see "Pairing from another computer").
- **Push content:** none by default ("An agent needs you"); opt-in to include the terminal name.
- **Lifetimes:** a 12 h session cookie with silent re-signing; a device expires after 90 days unused.
- **Spawning from the phone:** v1 said none. Revised 2026-12-10 at the user's request: a phone may **start an agent (claude or agy) in a project**, on whichever host that project lives on, through that host's backlog — the session server's slot and priority rules decide when it starts ("Start now if there's room" = the front of the project's queue, "Add to queue" = its back). It needs a per-device **Start agents** scope, off by default and granted in Settings › Remote access. "New terminal here" (a plain shell) stays Full terminal's. Nothing else spawns from a phone.
- **Auto-continue:** ON by default for resumes after a daemon restart or server replace. The "idle after a reconnect error" check is opt-in. Default text `continue`.

## Code facts the design rests on
- The packaged GUI uses `PhotinoTransport` and has no HTTP listener (`src/BeagleTerm/App/AppHost.cs`, `PackagedResourceServer.cs`). `/ws` exists only in `--dev-server` (`Program.cs` ~133-148).
- `App/DevServer.cs` is a full headless GUI backend (a `MessageRouter` plus a `WebSocketTransport`), and E2E already drives the frontend in Chromium against it.
- `IMessageTransport` is one logical page: `WebSocketTransport.Send` broadcasts to all sockets, and receive carries no socket identity.
- Two backends on one instance store is supported (`LayoutService.cs` ~27-31, WAL). The daemon already serves several windows (`ActivityPublisher`).
- **Hazards of a second backend:**
  - `MessageRouter` always starts the control socket (`MessageRouter.cs` ~67), and `ControlSocket` unlinks and rebinds it (`BeagleTerm.Core/Terminal/ControlSocket.cs` ~96-103). It would steal the GUI's bctl socket.
  - `DesktopChangeFeed.WindowsByPreference` (~144-148) sends `window.call` and `desktop.forward` (`WindowRequests.cs`) to the NEWEST window.
  - `window = true` is set backend-side in `DaemonDesktopBackend.Live.cs` ~94, `SurfaceMessageHandler.cs` ~100, `ProjectMessageHandler.cs` ~43/48 and `FleetMessageHandler.cs` ~103. `ServerClient.IsWindow` (`SessionServer.cs` ~2015) is a single bit.
  - DevServer sends CORS `*` (`DevServer.cs` ~113/154, `WebSocketTransport.cs` ~169). The Origin check is loopback only (~209-224). `/session-file` serves arbitrary files.
- **Read-only terminal access exists:** `process.watch` gives a snapshot, then row deltas with styled runs, never claims or resizes, and reads the redacted `PtyScreen` (`ProcessRpcHandler.Watch.cs`, `ScreenWatch.cs`). No GUI relay exists yet; the GUI's `process:watch` is the OS-pid watcher, which is a different thing.
- **Every write** goes through `TerminalInputWriter` (policies ~407-440). Ownership is in `OwnershipGuard.cs`: `IsUserHeld` ~51; force with the holder id ~60-66.
- **Activity:** the daemon has `ActivityClassifier` / `ActivityPublisher`; `EventBus` has `process.state` and `process.turnEnded`. The frontend has `lib/utils/activity-state.ts` and a pure `buildInbox` in `lib/utils/inbox-items.ts`.

## Architecture
- **Web host** = `BeagleTerm --serve`, a production version of DevServer (`App/WebHost.cs`).
  - `MessageRouterOptions { ControlSocket = false, RemoteWindow = true }`.
  - One lock per instance (`web.lock`). Binds loopback only.
  - Static `wwwroot` is served through `PackagedResourceServer`.
  - In v1 all paired devices share one router (same user; replies are matched by correlation id; screen-watch subscriptions are counted per device).
- **Request checks:**
  - Host allowlist: the configured ts.net name, or 127.0.0.1 for tests.
  - Exact Origin match. No CORS headers at all.
  - Any request a page of another origin caused is refused on every address (`Sec-Fetch-Site`), a page on another port of the same
    name included: it is the same site, so the SameSite cookie does not hold it back. A link that opens the app in a tab still works.
    A browser too old to send the header (Safari before 16.4) is held by the Origin and session checks only.
  - Headers: `CSP default-src 'self'`, `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`.
  - `/session-file` and `/plugins/*` are refused.
  - Pictures may also be `data:` (CSP `img-src 'self' data:`): one written into a message shows, one at another address does not.
  - Spike first: does `HttpListener` accept a forwarded `Host: *.ts.net`? If not, use Kestrel bound to 127.0.0.1.
- **Daemon identity:** `ServerClient.WindowOrigin { Local, Remote }`; a remote window declares `window: true, remote: …`.
  - `IsWindow` stays true for it, so it hears activity, surfaces and notices.
  - A new `IsLocalWindow` check guards: `WindowsByPreference` (remote windows left out), secret store approvals (`Secrets/SecretRpcHandler.Store.cs`), fleet release-as-user (`FleetRpcHandler.cs`), and device-approval cards.
  - A remote declaration is refused once a connection has presented a process token, the same as today.
- **MessageGate** in `MessageDispatcher`: deny by default, including the fallback handler. A per-device scope allowlist:
  - **observe** (on approval): inbox, screen watch and preview, notices, surface reads.
  - **respond** (default on): compose and quick answers into agent terminals, and the agent's own `surface_ask` actions. Writes use a new `InputPolicy.RemoteUserKeys` (ownership passes only with the holder named in force; `DraftRule.WaitIfSubmits`; `LogName "input.remote"`).
  - **approve:** `UserConsent` cards, and turning on **chats** for the device itself, each with WebAuthn user verification.
  - **terminal** (default off): the raw key bar into plain shells.
  - **agents** ("Start agents", default off): `backlog:add` — queue a claude or agy session in a project on its host. The device names a project KEY, an agent, an optional prompt and a priority; never a folder, a command, a desktop or an estimate (`DeviceGate.Refuse`). Its own scope rather than Full terminal's, so a user can allow agents without plain shells; it adds no power Full terminal lacks (a shell in the project can run `claude`). Reading the queue (`backlog:list`, the `backlog:*` pushes) is observe. Also `plan:move`: change the order in which that work starts, and undo it, from the page "Next days" (revised 2026-12-24), with that page's fields and no others.
  - **files** ("Transfer files", default off; revised 2026-12-11 at the user's request): `files:*` — attach a file to a terminal's host and save one from it, and browse and view the host's files (see "Files"). Saving an edited file (`files:write`) needs **terminal** as well. Typing the attached path is typing, under respond / terminal and the daemon's device rules. Its replies go to the asking socket only.
  - **Never:** secrets, SSH credentials, any other `file.*` (listing, writing anywhere, reading without the files scope), settings, plugins, any spawn but the two above, every `backlog:*` write but `backlog:add`, desktop shutdown, server replace, layout.
- **Pairing:**
  1. The desktop asks for a code: 128-bit, single use, 5 min, at most 3 attempts.
  2. The QR code is `https://<host>.ts.net:8443/pair#c=<code>`, so the code is in the fragment and never reaches logs.
  3. The phone creates a non-extractable WebCrypto P-256 key (IndexedDB) and POSTs `{code, publicKeyJwk, label}`.
  4. A daemon approval card (like `UserConsent`) that only a LOCAL window can answer, with a matching short fingerprint shown on both sides. Allow/Deny, 120 s.
  5. The device is saved in a `web_devices` table (SessionStore migration): `{id, label, publicKey, scopes, createdAt, lastSeenAt, revokedAt}`.
- **Session:** `/api/session` gives a nonce; the device signs it; the server sets an `HttpOnly; Secure; SameSite=Strict` cookie (12 h) bound to the device. The WebSocket upgrade needs the cookie plus the exact Origin. No tokens in query strings.
- **Revocation and listing:** in Settings → Remote access. Revocation goes over the web host's owner-only `web.sock` and closes that device's sockets.
- **Rate limits:** pairing 5/min per peer; challenge 30/min per device; at most 3 sockets per device.
- **Never logged:** codes, cookies, nonces, push endpoints, push auth. Logs carry the device id only.

## Mobile UI
- A separate route: `mobile.html` → `src/mobile/main.ts` → `MobileApp.svelte`, served at `/m/`.
  - **Reused:** `messages.ts` (already derives `wss://`), `rpc.ts`, the activity-state helpers, `StateRing`, surface cards, theme.
  - **Never imported:** `desktop.svelte.ts`, `desktop-restore.ts`, layout stores. Desktop restore attaches every PTY with takeover. `mobile-import-boundary.test.ts` enforces this.
- **Inbox** (`mobile-inbox.svelte.ts`):
  - Sources: each host's processes plus `process.activity`, turn outcomes, surfaces, notices, host state, desktop names.
  - Sections in `buildInbox` order: Needs you / To review / Done / Working, Stalled / Idle / Disconnected hosts.
  - **To review** (`postIsToReview`): messages that want something done and ask nothing, of any project, and every unread
    message that belongs to no project, because no project's sheet shows those. A project's unread news stays on its sheet.
    A row stays until it is put away, here or in the window; the section is left out when it is empty.
  - Rows show the redacted prompt lines from `process.preview`.
- **Cards** (`card-identity.ts`, drawn by `CardHeader.svelte`): every terminal card, inbox row, question and consent
  card leads with WHO it is, so two Claude sessions are told apart at a glance.
  - **First line:** the project (the daemon's project name: the repository's, else its folder's) and its branch; a
    terminal in no project leads with its folder label. Beside it, the agent's mark — the same faces the window's dock
    cards draw (`dock-identity.ts`): Claude Code, Antigravity, Copilot, ACP agent, …, or "Shell".
  - **Second line:** the agent's name, then the host (`hostLabelOf`), the desktop that shows it, and the name the user
    gave it (Rename; a name that is only its command is not one).
  - **Then** the state in the shared vocabulary (`activity-state.ts`, `StateRing`), how long, when it last wrote, and
    what it is working on (its program's title) or last said.
  - Two cards that would still read the same get ONE disambiguator, the first fact that differs: the tmux pane, else
    when each started (to the minute, then the second), else `#1`/`#2` — never every field.
  - Long names are shortened in the middle, keeping the tail that tells them apart; the full name is the tooltip.
  - Accessible name: "project, agent, state" (plus the disambiguator).
  - The facts are the daemon's (`process.listActivity`: `project {key, name, branch}`, `folder`, `pane`, `agent`); a
    terminal a push introduced has its host listed again so its card gets them.
- **Terminal view:** a `screen:watch` / `screen:unwatch` relay over `process.watch` (counted per device). `WatchScreen.svelte` draws rows as DOM. Never resize, never attach.
  - **Wrapped by default** (2026-12-11, user request: "wrap the terminal lines by default"): the rows the desktop's emulator soft-wrapped are joined back into the line the program printed (the daemon names them: `wrapped` on the watch stream) and wrapped again at the phone's width at a readable size (`screen-layout.ts`). The PTY is never resized for it: the phone is one viewer of a terminal the desktop also shows, and resizing would reflow the desktop window. The cost: a program that positions its own output (a TUI's columns, Claude Code's box borders) loses that layout when wrapped, so the **Grid** toggle shows the exact cols×rows (fit to width, pinch zoom and pan), remembered per device, and the alternate screen (a full-screen program) is always the grid. A rule or box edge is clipped rather than wrapped into two.
  - **Links, as the desktop terminal has them:** a printed web address (`link-scan.ts`) and an OSC 8 hyperlink (the run's `href`, which the daemon sends only for http(s)) open in the phone's browser; a file path with `:line[:col]` (`agent-path-links.ts`, the desktop's detector) opens a sheet to copy it or add it to the message. Links are found on the joined line, so one the terminal wrapped is one link.
  - **One link menu with the desktop (`link-actions.ts`).** What a link offers is decided once, for both clients: the desktop's right-click menu (`LinkMenu.svelte`) and the phone's link sheet (`PathSheet.svelte`) render the same model and perform it. A path offers Download to this phone (through the Files sheet, so the `files` scope applies), Copy path and, where the phone may type, Add to message; an address offers Open in browser and Copy link. An address on the computer itself (`localhost`, `127.0.0.1`) would be the phone's own there: a tap on such a link (`computer-link.ts`) opens the sheet instead, which says that the page is on the computer and offers **Open on the computer** (`process:open-url`, respond scope, that computer's own pages only, ten a minute): the window that holds the link's terminal opens it, and no other (`process.followUrl`); a terminal that ended, or that no window holds, is refused. Pressing and holding a link opens its sheet; the **Links** button lists every link on screen, newest first.
- **Key bar:** Esc, ^C, arrows, Tab, Enter, PgUp/PgDn, a Ctrl menu, plus quick answers read from a visible numbered menu.
  One row that never scrolls sideways (`key-bar.ts`): as many 44px keys as the width takes, most useful first
  (Esc, ^C, ↑, ↓, →, then Tab, ←, Ctrl, PgUp, PgDn — 2026-12-11, user: "right arrow is common with claude, ctrl on
  its own is almost useless"), re-ranked by how often THIS device presses each (counts in localStorage, a clear lead
  needed to move, read once per view), the rest behind ⋯ in a second row. Enter is pinned last and is never the key
  left out. **Ctrl is a menu, not a modifier** (user: "turn ctrl into a menu with common key combinations and then a
  full remaining alphabet"): the combinations people use, labelled (^C ^D ^R ^L ^Z ^A ^E ^U ^K ^W, and Claude Code's
  ^O transcript, ^T task list, ^B background, ^G editor), re-ranked by use on this device, then every other letter
  and `[ \ ] _`. One tap sends the byte and closes it. It opens inside the view above the key bar, so it stays in the
  visual viewport with the keyboard up and never covers the compose box; Ctrl again, ✕ or Esc close it.
- **Slash commands** (2026-12-11, user: "loading common / commands too is based"). An agent terminal's key bar has a
  `/` key (after Ctrl) that opens a sheet of the commands its agent offers, with a filter box: the agent's common
  built-ins first (a fixed table per agent — Claude Code, Codex, Antigravity, Gemini — read off each CLI as it
  ships), then the commands and skills its files define ON THE TERMINAL'S HOST: `~/.claude/commands` and `skills`,
  the project's `.claude/commands` and `skills` from the terminal's directory up, installed plugins as
  `plugin:name`, Codex's `~/.codex/prompts`. The phone names the terminal only; the daemon's `agentcmd.list`
  capability takes the agent it detected and the directory the terminal runs in, and returns names and one-line
  frontmatter descriptions — never a file's body (bounded: 1500 files, 8 KB of head each, links not followed). It is
  respond's (`screen:commands`, a reply to the asking socket only), read again each time the sheet opens. A tap puts
  `/name ` in front of what is in the compose box, which becomes its arguments (a command already there is replaced);
  ▶ (or a press and hold) sends it like a message, Enter included.
- **Drag to scroll the program** (2026-12-11, user: "see if you can drag scroll within claude code"). A one-finger
  vertical drag on the screen sends what a mouse wheel over the desktop's xterm sends in the same program, read
  from the modes the daemon reports on the watch (`input`: mouse tracking, its encoding, DECCKM; `drag-scroll.ts`):
  mouse reporting on → wheel reports (button 64/65) at the finger's cell, in the program's encoding; the alternate
  screen without mouse → Up/Down arrows (xterm's alternate scroll); the normal buffer → nothing, the drag pans.
  Claude Code's fullscreen mode (`"tui": "fullscreen"`, 2.1.x) is the first case: alt screen, ?1000/1002/1003 +
  SGR ?1006, and it scrolls its transcript on wheel reports. Its default mode draws in the normal buffer, whose
  history is scrollback the watch does not carry. One notch per 24px of travel, a fling adds a few, sends are quiet
  and coalesced. Taps, holds, sideways drags and pinches are left alone; a zoomed view pans first and notches at its
  edge. The same gesture layer (`touch-scroll.ts`) serves the window's terminal on a touchscreen.
- **Compose box:** `msg:send`, typed now (`interrupt`), with confirmed submit. It shows sent or not-submitted, never queued: a terminal is never queued by BeagleTerm, since a busy TUI (Claude Code mid-turn) queues a typed line itself. BeagleTerm's prompt queue is the `/acp` and `/claude` chats' only.
- **Interaction model: a phone app, not a small desktop.**
  - **Layout:** a sticky bottom bar holds the main actions (Inbox, Terminals, Settings). Settings live in a drawer that slides in from the left. It opens from ☰ or from a swipe that starts just inside Android's back-gesture band, and never inside it (`edge-drawer.ts`). Details open in bottom sheets that close when dragged down (`BottomSheet.svelte`).
  - **Gestures:**
    - A sideways swipe clears an inbox card, with Undo.
    - Pull down to refresh.
    - Lists scroll with native momentum.
    - A project's sections (Terminals / Messages / Summary) are a scroll-snap track that you swipe between (`SwipeTabs.svelte`). The browser runs the gesture.
  - **Targets:** every target is at least 44px, and no control depends on hover.
  - **Acting from a card:**
    - Questions, plans and surfaces are answered in one tap through `post:answer`, the same path the desktop uses.
    - A waiting agent's menu or yes/no prompt is answered in one tap from its prompt preview (`quickAnswersFromLines`). The tap sends `screen:input`, the same keys the terminal view's quick answers send.
    - An agent at its prompt gets the phone's quick replies through `msg:send`.
  - **Quick replies and dictation:** quick replies ("continue", "yes", "stop" by default) are set in the drawer and kept on the device (`mobile-settings.ts`). Compose boxes have a mic button wherever the Web Speech API exists (`speech.ts`). Dictated words go into the box for the user to send; they are never sent on their own.
  - **Project screen:** `ProjectScreen.svelte`'s Summary tab is the project view (#97) as cards (`ProjectSummary.svelte`): Timing, Agents, Resources, Tests & Builds, Features, Prompts. It asks the project's host while the tab shows; an agent row or a prompt's turn opens its terminal (docs/features/project-view.md, "Mobile").
- **Agent chats** (ACP / `/claude`) come later (W7). They need a read-only `*.peek`, and `pendingPermission` in `*.list`.

## Push (W6)
- **Sender:** the web host, on needs-input, turn ended, surface asks and consent.
  - A 10 s delay, cancelled if answered in that time. Collapsed per item (Topic = hash of the process id); Urgency high; TTL 1 h.
  - VAPID ES256 plus RFC 8291 aes128gcm, written by hand on `System.Security.Cryptography` and tested against the RFC vectors.
  - Keys are protected by `SecretKeyProtector`. Prune subscriptions on 404/410.
- **Payload:** `{kind, ref, count}` with no screen content. Tapping opens `/m/#ref=…`.
- **On wake:** one combined catch-up push. iOS needs a Home Screen PWA (16.4+) and permission asked from a tap.

## PR sequence (each independently testable)
1. **W1 Daemon remote-window identity** (2-3 d): `WindowOrigin`, `IsLocalWindow`, the remote param, routing exclusions, local-only sites, `InputPolicy.RemoteUserKeys`, and an invariant test listing the local-only sites.
2. **W2 Web host `--serve`** (4-6 d):
   - WebHost, router options, MessageGate (fallback denied), static serving, Host/Origin allowlist, headers, `web.lock`, `bctl web start|stop|status`.
   - All WebSockets are refused until W3.
   - Tests: the origin/host matrix, the gate, static containment, the control socket untouched, an unauthenticated WebSocket gets 403.
3. **W3 Pairing and device auth** (6-8 d):
   - The table, codes, `/pair`, WebCrypto, challenge, cookie, the daemon approval card, revocation, Settings → Remote access (tailscale detect/serve, QR, device list), rate limits.
   - Playwright: a desktop context plus an iPhone-13 context pair end to end; a revoked device is cut off.
4. **W4 Mobile shell and inbox** (5-7 d): E2E on a mobile viewport, where a `mock-claude` prompt appears under Needs you, then moves to Done.
5. **W5 Terminal view and input** (6-8 d): E2E: the phone answers a mock permission prompt; the desktop PTY's cols×rows are unchanged; the desktop draft is not clobbered.
6. **W6 PWA and Web Push** (5-7 d).
7. **W7 Chats on mobile** (later).

## Auto-continue
- **Hooks:**
  - `lib/stores/interruptions.svelte.ts` (auto-restart ~346-379, ~502; the marker Restart/Resume ~116-131) → `inline-pty-restart.ts` (`resumeInlinePty` ~114, `restartInlinePty` ~129); `utils/process-resume.ts` (`claude --continue`); `SessionServer/Osc7577.cs`, `ProgramResume.cs`.
  - Recovered chats: `AcpChat.svelte` ~505-526 (`acp.create {resumeAgentSessionId}`), `ClaudeChat.svelte` ~162-184 (`--resume`).
- **Detection,** in the daemon (`SessionServer/AutoContinue.cs`):
  - Was a turn open at the cut?
    - Terminal Claude Code: a `ClaudeTurnTail` classifier reads Claude's JSONL tail, with the containment of `Capabilities/ClaudeSessionDirectory.cs` (UUID only, bounded). It returns `open` (last is a user prompt or tool_result, or an unanswered tool_use), `ended` (end_turn), `ended-error` (isApiErrorMessage) or `user-interrupted`. The id comes from the resume argv or the OSC 7577 record; for `--continue`, the newest file in the encoded cwd. The persisted last activity transition is backup evidence.
    - ACP: the journal works out `cutMidTurn` on read-back and reports it on `*.list` / `*.attached`.
    - `/claude` pipes: no `result` after the last turnStart.
  - After the resume: idle (a non-generic verdict for an agent with prompt rules), quiet past `QuietBeforeIdle` plus a settle, NOT needs-input (never answer a trust prompt). For chats: the resume finished and no turn is running.
- **Delivery:**
  - Terminals: the restart or resume spawn carries `autoContinue: {text, cut}` (forwarded like `respawnOf` at `App/Handlers/ProcessHandler.cs` ~263). The daemon waits on `ManagedProcess.NextActivityChange` up to 120 s, then writes with a new `InputPolicy.AutoContinue`: screen required, idle only, agent prompt required, no ownership check, `DraftRule.WaitThenSkip`, `EnterRetries 3`, `LogName "input.autoContinue"`.
  - Chats: `acp.create {autoContinue}`, sent after the load succeeds.
- **Guardrails:**
  - Once per cut: armed per (process, cut id = the dead daemon's instance id or the reconnect epoch); the record keeps `autoContinuedForCut`.
  - Only `open` or `ended-error` count.
  - Disarmed by user input: a `userInputSeq` bumped in `UserDraft.ObserveUser`, plus any `acp.input` / typed message, plus the agent going working or needs-input on its own. A pending draft skips.
  - Settings: global `agents.autoContinue {enabled, text}`, per agent kind, and a per-pane toggle. The GUI holds them and passes the result when it arms.
  - A visible daemon-owned pinned note on the terminal, with [Turn off for this agent]; a system entry in chat transcripts; `process.notify` reason `auto-continued`; not-submitted shown honestly.
  - A daemon-wide cap of 20 per 10 min.
- **PRs:**
  - AC1: daemon (`ClaudeTurnTail`, cut evidence, coordinator, policy, spawn param; xUnit with a fake process, JSONL and `TimeProvider`).
  - AC2: journal `cutMidTurn` plus the chat auto-prompt.
  - AC3: GUI settings, arming, note; E2E with `mock-claude.js` writing an open-turn JSONL across `BEAGLE_E2E_DAEMON_RESTART=1`.
  - AC4: the opt-in reconnect check.
- **Risk:** Claude's JSONL is not a stable interface. Keep the parser small, test it against fixtures, and treat anything unknown as "don't send".

## Implementation notes
- **W1:** two additions to the daemon identity, approved while it was built:
  - `CallerIdentity.Self` (`as` / `from`) needs a LOCAL window. A remote window acts as the user, never as one of the user's terminals (their mailbox, their surfaces, sending from them).
  - `InputPolicy.RemoteUserKeys` carries `HolderMustBeNamed`: a held terminal takes a remote window's keys only with the holder named in `force`. There is no related-terminal pass and no consent question.
  - The GUI side of `remote: true` (the backend sites that send `window: true`) lands with W2's `MessageRouterOptions.RemoteWindow`, the only thing that knows a backend is a web host.
- `WindowAuthorityInvariantTests` lists every window check and whether it needs the local window. A new check fails it until someone decides which it is.

### W2 (web host)

- **Spike result: Kestrel.** The managed `HttpListener` matches prefixes on the Host header. With prefix
  `http://127.0.0.1:<port>/` it answered `Host: box.tailnet.ts.net` and `…:8443` with 404 (it served
  `127.0.0.1:<port>` and `localhost:<port>`). The only prefixes that accept any name, `+` and `*`, bind every
  interface. Kestrel bound to `IPAddress.Loopback` served the forwarded Host, and `WebRequestPolicy` checks it.
- **An add-on, in its own executable.** BeagleTerm is a terminal first, so Kestrel's framework must not
  become a launch requirement of the app. The web host is `src/BeagleTerm.Web`, built as `beagle-web`
  (framework-dependent). It is the only project with `FrameworkReference Microsoft.AspNetCore.App`, and it
  references the app for the router, gate and static resolver; the app never references it.
  - `BeagleTerm --serve` (`WebHostLauncher`) and `bctl web start` find `beagle-web`: the dev tree's
    own build, else beside the app or bctl, or `BEAGLE_WEB`. When it is missing, or exits with the
    host's framework-missing code (no ASP.NET Core runtime), they say so plainly. The desktop window never
    loads it.
  - `scripts/build.sh` and `scripts/publish-windows.ps1` ship it beside the app (`BEAGLE_NO_WEB=1` /
    `-NoWeb` leave it out). `verify-package.ps1` treats it as optional, checks that a shipped one is whole,
    and fails any package whose `BeagleTerm.runtimeconfig.json` names ASP.NET Core.
  - `WebAddonBoundaryTests` fails on an AspNetCore or `BeagleTerm.Web` reference in the app or anything it
    references.
- **No router in W2.** Every WebSocket gets 403, so `beagle-web` builds no `MessageRouter`. A router would start
  the local bridge and serve nothing. `WebHost.RouterOptions` (no control socket, remote window, `WebHost.Gate`
  with an empty list) is what W3 builds it with.
- **Host allowlist is exact:** `127.0.0.1:<port>` plus each `--allow-host name[:port]`, written as the browser
  sends it. `localhost` is not accepted. Origin must be `http://127.0.0.1:<port>` or `https://<configured name>`.
  Only GET/HEAD of static files is served.
- **GUI-side declarations** go through `WindowDeclaration` (`window: true`, plus `remote: true` from the web host).
  `WindowDeclarationTests` fails on a hand-written `window = true` in the GUI backend.
- **Static containment fix:** `PackagedResourceServer.ResolveStaticFile` compared case-insensitively on every
  platform. It now compares ordinally on Linux and refuses NUL and backslash.

### Pairing from another computer

The web host can run on a computer with no desktop window: a Linux server the user reaches over SSH, whose session
server is the remote-mode one the window deployed there. Its pairing code came from Settings on its OWN computer
(`web.sock`), and its approval card went to its LOCAL session server, which such a computer does not have. So a phone
could not pair with it. User decision (2026-12-10): **the window pairs it remotely.**

- **Home.** The web host's session server for devices is `HomeDaemon` (`src/BeagleTerm.Web/HomeDaemon.cs`): the
  remote-mode one serving on this computer when there is one (its socket in the instance's runtime directory,
  authenticated with the owner-only key beside it, exactly as `--attach` does) — it exists only because the user's
  window deployed it, so that window is attached there — else the local session server as before (which the router
  may start, as at log-in). Not "local first": a package that carries a session server makes the router start a local
  one on a server, which no window ever attaches to. It is attach-only: it never starts, deploys or
  replaces that daemon. The approval ask (`webdevice.ask`) and the consent relay go to home. Needed: without it, a
  server's web host has nowhere to ask and every pairing failed `503 unavailable`. Not done: phone reads that name no
  host still go to the local route (on such a server they reach its daemon as `host:<key>` instead).
- **Registration.** Connected to home, the web host declares itself a REMOTE window and registers its origin
  (`webhost.register`, the first `--allow-host` over https, else `http://127.0.0.1:<port>`). A registration goes with
  its connection; a lost home is retried with backoff and registered again.
- **The window asks through the daemon.** `webhost.list` and `webhost.call {id, op}` are for a LOCAL window only.
  `op` is one of `code.create`, `devices.list`, `device.revoke`, `device.setScope`; the daemon hands it to the web host
  as a `webhost.request {requestId, op, deviceId?, scope?, enabled?}` notification and returns its `webhost.reply`
  (10 s, 8 at once, 64 KiB, only from the web host it was handed to). Settings → Remote access lists every attached
  computer's web hosts (`remote:hostWebHosts`), shows a code and QR for one (`remote:hostPairCode`: the URL is built in
  the window from the registered origin, checked on both sides, and a code of the right shape), and lists and revokes
  its devices.
- **Scopes from the window too.** A device paired through another computer's web host gets the same three checkboxes as
  this computer's (Full terminal, Start agents, Approve: `remote:hostSetScope` → `webhost.call device.setScope
  {deviceId, scope, enabled}`). That web host writes its own device row and gives the device's open sockets the new
  scopes at once. Only those three scopes are settable (checked in the window, the daemon and the web host), and
  `device.setScope` is not on web.sock: the web host takes it only as the window's relayed call
  (`WebAuth.HandleWindowCallAsync`), because web.sock is reachable by every process of the user's on that computer,
  agents included. Added 2026-12-11 so a phone paired with a server's web host can start agents.
- **Approval does not move.** The card is raised by that computer's session server and is shown to the windows
  attached to it as local windows: the desktop window is one on every host it connects to. `WebDeviceMessageHandler`
  listens on every attached host's bridge (`HostBridges`, fed by `SmHandler.BridgeConnected`), tags each card with
  its host, and sends the answer back to that host. `webdevice.answer` still needs a local window; nothing new answers it.
- **Threat model, unchanged.** An agent on that server reaches the daemon with its terminal's token, so it is never a
  window: it cannot list web hosts, get a code, change a device's scopes, or answer the card. A paired phone reaches it only as the web host's
  remote window. Minting a code is not approving: the phone that uses it is still shown on the card with its
  fingerprint. The limit is the one AGENTS.md states for every window claim: a same-uid process that reads the socket
  key and connects without a token can claim to be a window, here as on a desktop computer.

### Lifetime: stop, install, update, log-in

`beagle-web` runs out of the install directory and outlives every window, so it is part of every install.

- **Stop.** On Unix, SIGTERM. Windows has no SIGTERM, and a console app started with no window has no
  Ctrl+C to receive, so the host creates a named event keyed on its own pid, `Local\beagle-web.<pid>.Exit`
  (`WebHostExitEvent`; `Session\<id>\…` from another session, e.g. a deploy over ssh). Setting it stops the
  host exactly as SIGTERM does: web.lock released, web.json removed, device sockets closed. `bctl web
  stop` sets it and kills only after 10s; a build from before the event is killed at once.
- **The command line says everything.** `--instance <name>` is `BEAGLETERM_INSTANCE` on the command line;
  `bctl web start` and Settings → Remote access pass it for a named instance. web.json also records
  `args`. A host can therefore be started again from its command line alone.
- **Install (`scripts/install-windows.ps1`, `tman push-win`).** Every process whose image is under the
  install directory, or whose command line names a file there, is stopped (`windows-appdir-processes.ps1`),
  not a list of names. A running `beagle-web` held the directory open, and the swap failed and rolled back.
  A web host's command line is recorded before it is stopped, as the arguments for `BeagleTerm.exe --serve …`
  (the hidden launcher). **The install never starts it again itself.** It used to, right after the swap and
  before the window was relaunched, with `Win32_Process.Create`. Over ssh that is session 0 with the
  installer's elevated token. The add-on found no daemon and started one there, and the relaunched window
  could neither use it nor replace it. It sat at "Loading desktops" with "Lost the spawn race" in its log every
  13s. The add-on now comes back only after the window and its daemon are up, in the user's desktop session,
  not elevated:
  - `push-windows-apply.ps1` relaunches the window through an Interactive-logon scheduled task
    (`Start-InteractiveTask`, `-RunLevel Limited`, never Highest). It then waits for the window's daemon in
    the window's session (bounded, `-DaemonWaitSec`, 90s) and starts each recorded host through the same
    kind of task. The install records into the deploy's own file (`-WebLaunchesFile`).
  - Otherwise the record is `web-restart.json` in the install directory: a plain install, nobody logged on,
    a window that never brought its daemon up. The window starts the add-on itself once its daemon is up
    (`WebHostRestart`, `MessageRouterOptions.ResumesWebHost`). Only `--serve` command lines are honoured, and
    the record is deleted before anything starts.
- **In-app update (Velopack).** Before the update is applied, the host's `args` go to `web.resume.json`
  beside web.json, and it is stopped through its event (`WebHostResume`). The relaunched app starts it again
  once its local daemon is up, never at start-up, where it raced the window for the daemon. The record is
  deleted first, so a host that cannot start is reported once, not at every launch.
- **A host that died is started again** (`WebHostKeeper`). The two records above cover only a host that was running
  when the install or update stopped it. One that had died was skipped by every later deploy, and the phone got a 502
  from `tailscale serve` until someone started it by hand. Every stop removes web.json (`bctl web stop` and Settings
  also after a kill, and for a stale file), so a web.json whose process is gone means nobody stopped it. A window
  starts that host again when it opens (so a deploy does, too) and checks once a minute while it is open:
  - with exactly the recorded `args`, so never published more widely than the user chose;
  - at most 3 starts within an hour, then not until someone starts it or the next window opens;
  - Settings → Remote access shows why it ended and what was done (`remote:status` → `host.note`).
  A pid reused by a process that started after web.json was published does not count as the host. On Linux and macOS
  a system shutdown is a SIGTERM like `bctl web stop`, so there a host comes back after a reboot only with
  `--at-login`.
- **The host says why it ends** (`WebHostEnd`): a stop names what asked for it, a crash writes its stack to the host's
  debug log and its type to web.json (`ended`), and SIGHUP is ignored, because the host runs on its own. A log that
  just breaks off means the process was ended from outside or the computer went down.
- **The web host starts the local daemon only where the window could use it** (`LocalDaemonPlacement`): the
  user's own desktop session, not elevated. Anywhere else (session 0, elevated) it attaches only. It retries
  with backoff until the window's daemon appears, and its pages say "BeagleTerm is not running on this
  computer yet". Attach-only everywhere would break the start-at-log-in entry, which runs before any window,
  in the right place.
- **A window that meets a daemon it must not use says so** (`LocalDaemonHolderPolicy`). An elevated daemon
  is refused by a non-elevated window, and so is one whose token it cannot read or one discovery cannot name.
  The window shows a banner naming the holder's pid and session, with **Stop it and start fresh**
  (`connection:stopLocalHolder`): `server.shutdown` over the socket, a kill if that fails, then its own
  daemon. The refusal is logged once per holder, with pid, session and elevation. Discovery used to call that
  daemon dead: `HasExited` opens the process, and an elevated daemon's DACL refuses a non-elevated caller. A
  process that exists but cannot be opened is now alive, with its identity unproven.
- **Start at log-in (opt-in).** `bctl web start --at-login [--port N] [--allow-host …]` starts the
  host and records the same arguments as a per-user log-in entry. `bctl web autostart status|off`
  shows it or removes it. One entry per instance (`BeagleTermWeb` / `BeagleTermWeb-<instance>`). None of
  them needs elevation:
  - **Windows:** a value in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. It runs
    `BeagleTerm.exe --serve <args>` when the app is beside bctl. The app is a GUI-subsystem exe that
    claims a hidden console before it starts the add-on, so nothing flashes on screen at log-in. The
    uninstaller removes the entries (Velopack's before-uninstall hook, `WebAutostart.RemoveAll`).
    `install-windows.ps1` and `windows-gui-close.ps1` treat a `--serve` process as part of the add-on,
    never as a window to close.
  - **Linux:** `~/.config/autostart/<name>.desktop` (XDG).
  - **macOS:** `~/Library/LaunchAgents/com.beagleterm.<name>.plist`.

  The desktop app gains no prerequisite: the entry exists only after someone asks for it.

### W5 (terminal view and input)

- **The daemon decides what a device may type, not the gate.** A device's typing reaches the session server with
  `device: true`; `InputPolicy.KeysFrom(client, device, fullTerminal)` gives a remote window (or a local one
  relaying a device) `RemoteUserKeys`: agent terminals only (`AgentOnly`, from `DetectedAgent`), never a secret
  prompt (`RefuseSecretPrompt`: the cursor row, `ActivityClassifier.IsSecretPrompt`), and `DraftRule.RefuseIfPresent`.
  Full terminal (`RemoteFullTerminalKeys`) lifts only the agent rule. The web host's gate maps scope to TYPE
  (`screen:input`, `msg:send` respond; `screen:inputAny` terminal), so the scope is enforced at both ends.
- **A device refuses any byte beside a desktop draft**, not only an Enter (W1's `WaitIfSubmits`): Esc or ^C would
  clear an agent's input box just as surely. A draft that is never sent or cleared at the computer keeps the phone
  out of that terminal; that is deliberate — the phone says why, and the user clears it at the computer.
- **Held terminals** keep W1's rule: only with the holder named. Wherever the phone types (the terminal view, an
  inbox card's quick reply or one-tap answer, the path of an attached file) it says the same and offers the same "Type
  anyway" (`mobile/typing.ts`, `HeldNotice.svelte`), which resends exactly what was refused with
  `force: <holderClientId>`; the desktop window keeps the terminal and its size, and shows every key. The notice shows
  the words it would type. An accept that meets another window than the one asked about is refused and asked anew; an
  answer from a card, or to a menu, is not sent once the terminal asks something else; and the
  compose box keeps its words until they are typed (`docs/states/phone-held-accept.md`). It is asked **once per
  terminal per signed-in session**, not per entry: the web host's hub records the grant when a device's typing frame
  names a holder (`HeldTerminalGrants`, keyed by the session's id — a digest of its cookie — the route and the process
  id), and marks that session's later typing into that terminal `typeWhileHeld` (stripping any the device sent);
  `ScreenHandler` repeats a send refused ONLY as `held` naming the holder it was given, and the reply says
  `typedWhileHeld` so the phone can say the window shows what it types. The grant is the web host's, not the phone's,
  so a reload keeps it and nothing on the phone can forge it; it ends with the session's expiry, sign-out, the
  device's revocation, any change of its scopes, or the terminal's exit. Every other device rule is judged again by
  the daemon on the resend.
- **Compose** is `msg.send { typed, interrupt, device }`: `MessageRpcHandler` treats a window sender with no terminal
  behind it as a device, types the text raw (`Sender.AsUser`, no `[from …]` header) at once under the device guards
  (`InputPolicy.DeviceMessage`: an unsent line at the computer refuses it), and refuses mailbox mode.
- **Watches are per socket.** `DeviceSocketHub` follows a `screen:watch`'s correlation id to its reply, records the
  watch against that socket, sends its frames there alone, refuses a device's fifth, and unwatches on close. The
  daemon's per-connection cap is 64 for a window (one router relays every device).
- **Rendering** is DOM rows (`WatchScreen.svelte`), styled through the CSSOM (the host's CSP forbids style
  attributes), fit to width with pinch zoom; quick answers come from the last numbered menu on screen (or a `[y/n]`
  on the cursor row) — `screen-model.ts`, pure and unit-tested.
- **Deferred:** the outcome of a queued compose after the reply (the screen
  shows it; no later push).
- **Remote hosts** (#77's `host:<connection key>` routes) need nothing of their own: `ScreenHandler` routes through
  the shared registry like every read. Typing additionally requires the owning daemon to declare `input.device`
  (`ProcessRpcHandler.DeviceInputFeature`), so a host still on an older build is view-only from a phone.

### W6 (PWA and Web Push)

- **The facts are the daemon's.** `PushNotifier` (`src/BeagleTerm.Web/Push/`) watches the frames the web host relays
  to devices (`DeviceSocketHub.Observer`, whether or not a device is connected): `process:activity` (`needs-input`,
  a kept turn `outcome`), `post:changed` (the inbox's own "needs you" rule for an agent's question) and
  `surface:changed` under `beagle-consent-`. It classifies nothing itself. Remote hosts come through the same frames
  (`sessionId: "host:…"`).
- **One item per terminal**: facts are grouped by process id; the kind is the most pressing (consent, ask,
  needs-input, turn-ended). 10 s delay, cancelled when the item stops needing the user; pushed once per change (a
  host's replay on reconnect does not re-notify). Bounded at 1024 remembered items.
- **Catch-up** is a 10 s window opened by the host starting, a remote host coming online, this computer's daemon
  coming back after `sm:daemon-stopped`, and a wall-clock jump past 3× the 30 s check (the computer slept). Items new
  in the window go out as one push (`kind: "catch-up"`, or the item itself when there is only one).
- **Crypto on `System.Security.Cryptography`**: `WebPushCrypto` (RFC 8291, one record) and `VapidKey` (RFC 8292),
  tested against RFC 8291 Appendix A byte for byte and RFC 8292 §2.4's token. The VAPID key is sealed (AES-GCM) in
  `<data>/web-push/vapid.key.enc` under a wrap key from `SecretKeyProtectors.ForPlatform()`, which moved from the
  SessionServer to `BeagleTerm.Core/Secrets` so the vault and the add-on share one implementation. A key that cannot
  be opened is replaced; subscriptions record the key id, so the stale ones are skipped and the phone re-subscribes.
- **Subscriptions** live in `web_push_subscriptions` (migration 17), one per device, deleted in the same transaction
  as a revoke or expiry, and on 404/410. Endpoints are limited to known push services over https (a device could
  otherwise aim the host's POSTs anywhere it reaches); redirects are not followed.
- **The page**: `public/m/manifest.webmanifest` + icons, `src/mobile/sw.ts` built to `/m/sw.js` as one classic
  script (vite.config.ts fails the build if the chunk imports anything), its logic in `push-notify.ts`. The page side
  (`push-client.ts`, `PushControl.svelte`) asks permission only from the Enable tap, says "add to Home Screen" on iOS
  in a tab, re-subscribes quietly when permission stands but the host lost the subscription, focuses `#ref=` rows and
  clears shown notifications when the inbox is visible.
- **Deferred**: closing a notification when its item is answered elsewhere (needs a second push). (WebAuthn for
  consent cards landed afterwards; see Approvals below.)

### Updates (the phone app keeps itself current)

- **A build is the entry script's path** (`/assets/mobile-<hash>.js`, named by Vite from the entry bundle's content).
  The page reads its own off its `<script type="module">`; the web host reads the one it serves off `mobile.html`
  (`MobileBuild`, re-read when the file's stamp changes, so a deploy that swaps files under a running host is seen).
  The host says it at `/m/version` (`{build, builtAt}`, `no-store` like every response) and as the first frame on
  every device socket (`web:hello`). A host without `/m/version` (the dev server) is asked for its shell, and the same
  path is read from it. Settings shows the page's build (hash and time) and, when they differ, the host's.
- **When the page asks** (`app-update.ts`): every socket (re)connect — a deploy restarts the web host, so every deploy
  is one — the hello itself, a return to the screen (at most every 10 s), every 15 min while on screen, and Refresh.
  Each ask also runs `registration.update()`.
- **When it moves: only when nothing can be lost.** At once when idle: no text in any field, no password field, no
  picked file unsent, no hold (`update-holds.ts`: an upload, a WebAuthn sheet), and while on screen no text field
  focused. Otherwise a dot on Refresh, and it moves when typing stops, a hold ends, or the page is hidden or shown. A
  draft always wins. The list, the open terminal and the scroll position are kept across the reload. No prompt, no
  modal: "Updated" shows for 8 s on the new page; a tap on it opens "What's new".
- **No loops.** The reload records `{from, to}`. A page that comes back still on `from` while the host says `to` (a
  stale cache between) waits 10 min before trying again by itself and shows "Update pending"; Refresh is never held
  by that and reloads to a fresh URL (`?v=…`, removed from the address once loaded).
- **What's new.** The Vite build writes `changelog.json` beside the pages (`src/changelog-build/changelog-gen.ts`): the
  first-parent history, newest first, at most 200 entries of `{commit, date, title, pr}`. A merged PR is its title
  (the merge commit body's first line) and number, a squash merge its subject; never a body, an author or a branch
  name. Each bundle carries its own commit (`__BEAGLE_COMMIT__`). The phone remembers the commit it last ran; a launch
  on another one records the move (`changelog.ts`, whichever way it happened), and a dot on Settings stays until the
  user opens "What's new" — from the "Updated" chip or Settings › App version. The sheet lists the entries after the
  old commit up to the new one, New and Fixes first, chores/tests/CI/docs folded under Other; an old commit not in
  the list gives the latest 20 with a note. `verify-package.ps1` requires `wwwroot/changelog.json`.
- **The worker never serves a page.** It has no `fetch` listener, so every navigation and bundle goes to the network;
  it skips waiting on install, claims pages on activate, and empties CacheStorage of anything an older build left.

### Localhost pages

A localhost link in a terminal means that terminal's computer. The phone opens it through the web host, on an address of its
own (`WebPages`, `WebPageRelay`; off until the user turns it on in Settings, or `--pages-host` names that address).

- **Its own listener**, 127.0.0.1:5291 by default, for a second `tailscale serve` port. A dev server's page is somebody's
  code, so it never shares the app's origin. Cookies ignore ports, though, and a browser sends the app's cookie along: the
  relay takes both of our cookies, and those of other programs, out of what the dev server receives, and drops them from what it sets. The app refuses
  requests that a page of another origin started.
- **Who**: a signed-in device with Full terminal, which reaches the same ports by typing. That is looked up for every
  request. Sign-out, removal and turning Full terminal off end the page and what is on its way.
- **What**: the one port that was pressed, on the computer of the terminal (`HostPorts`). Another computer is reached by a
  channel of the SSH connection that is up, so nothing listens on the host for it. An id that is not known is refused.
- **Refused ports**: the web host's own, and 9222 and 9229, where browsers and Node are usually debugged. A debugging port
  that was set to another number is **not** recognised, and a device with Full terminal can open it.
- **An address for each page**, as two ports have on the computer: a phone has as many pages open as there are addresses, 16 on all
  phones together. The relay tells the addresses apart by the exact Host. A page is found by its address and that address's own cookie,
  a ticket works at its own address, and one page can neither frame, call nor use up the connections of another.
- **Which address** (`WebPages.Choose`, `PagePlaces`): the one this server had before on this phone; else one no page has had there;
  else the one closed longest ago, or unused longest when all are open. In that last case a tab of the server before may still be there,
  so nothing closes until the phone has named it to the user. Then that page ends at once: its ticket, its answers and its live
  connections. The browser clears the cache and storage of an address before another server's page loads there, or when nothing is known
  of it, and no page can install a service worker. The list (device, address, computer, port) is in `web.pages.seen.json`, and a
  removed device's lines go with it.
- **A first request that is lost**, as when the phone changes from Wi-Fi to mobile: the new tab shows the browser's own error, and cannot
  help itself. Nothing of ours is in it, and once the host has read the ticket a reload says "This link was used already". So the app
  offers "Open it again" beside a page that has not loaded 5 seconds after it was opened (`phone-page.svelte.ts`). That opens the same
  link once more: a new ticket, at the same address, and the page before it closes. What to open again is known to this visit of the app
  only. A ticket nobody used ends after its minute, and the page's line with it; then the link in the terminal opens it.
- **Whose a cookie is** (`PageCookies`, `docs/states/page-cookies.md`): a cookie does not say which port set it, so those of every other
  program on this computer's name come along. The page's own are the ones its server set, and those whose name first came with one of
  its requests. Only these go to its server, and only these are expired when another server's page takes the address. A name that was there when this or an earlier page opened is
  another program's: it is not passed on and not expired. `Clear-Site-Data: "cookies"` would take all of them, the app's sign-in included.
  - Two pages open at once: what A's server set stays A's. A cookie a script of A set may first come with a request of B, and then
    counts as B's. On the computer itself two localhost ports share all their cookies.
  - When another server's page takes A's address, the pages still open keep what A had from their servers, value for value: a cookie of
    a name that one of them has too is not expired. A script's cookie that is exactly the same as one of A's is kept back as well.
  - Taken for the page's though it is not: a cookie of another program that is for one path only, that is set while the page is open, or
    that takes a name the page used before.
  - When A's server sets a cookie with the name, path and domain of another program's, the browser replaces that one, and what A set is
    expired later. A page's scripts can also read and overwrite any cookie of this name that is not `HttpOnly`. No server in
    between can prevent either.
  - Left behind, and not passed on to B when it is for the whole address: a cookie a script of A set that no request of A carried. One for
    a path is not seen when B opens, and B gets it there. The same goes for a script's cookie with the same name and value in a second
    path, and for more than 8 places of one name or 128 names.
  - After a restart of the web host, or when the phone is paired again, nothing is known of what A stored, so it counts as another
    program's. So does a script's cookie that no request carried before its page was opened again. A dev server that finds its cookie
    missing sets a new one. One that only a script sets does not reach a server under that name, on any page of this phone, until it is
    removed in the browser and the web host starts again. With 512 names of others no new script's cookie is passed on.
- **Not covered: a tab of the page before at the same address that is still open.** For the browser it is the same origin as the new
  page, so its scripts can read the new page and send it requests. That is why the phone names it first.
  It cannot when nothing is known of the address: after the phone was paired again, when the list could not be read, and for a
  page that an earlier version showed in between. The address is cleared then, and an old tab stays unnamed.
- **Not covered: a browser that sends no `Sec-Fetch-*` headers** can embed plain GETs of one page in another. Current ones all send them.
- **WSL** shares its localhost with Windows: a Windows program on the same port is what opens under the WSL terminal's name.
- The dev server is told `localhost:<port>`, and redirects to itself are turned into the page's address. A page that calls
  another localhost port, or a sign-in that returns to localhost, does not work.
- **Too many cookies** (`CookieJar`): a page can fill the jar the app is sent as well. Both listeners read up to 1 MB of
  headers. Over 16 KB of cookies they answer only with the removal of all cookies, and the page loads again; the phone signs
  in with its key. The dev servers' cookies, and those of other programs on this computer's name, are lost: this is the one case.
- **On the phone** (`phone-page.svelte.ts`): the link sheet offers "Open on this phone" for a plain-HTTP address whose terminal is
  known. The page opens in a new tab that cannot reach the app. The app shows "localhost:5173 on <computer>" with Close for as
  long as the page is open. A browser may refuse the tab without saying so, so the link stays there until it runs out.
- **Turning it on** (`PhonePagesSwitch`): Settings › Remote access › "Open four addresses in your tailnet for pages from this
  computer". The web host starts again with its pages and only then `tailscale serve` shares their port as :8444, and after it as
  :8445 to :8447; turning it off goes the other way round. So neither button leaves the port shared without the pages
  (`docs/states/phone-pages-switch.md`). A share of these ports that is not ours, Funnel included, is never changed: such an address
  is left out, :8444 too, as is one a program listens on at the tailnet address without `tailscale serve`; the button says which
  it opens. When all four are used, it is refused with that reason and nothing changes. When something else takes an address later, Settings says so and leaves it out with a press. Whoever has one address from an earlier
  version keeps that one until they press "Open three more addresses".
- **When another program has the port** as the web host starts, the web host takes the share back by itself, because that only closes
  something. It does so for the shares on record alone, each when name, port and target are still exactly that. While tailscale
  does not say, or is not connected under the name the share was made for, it is asked again every minute. Settings then says why the pages are off, and turning them on
  again takes the user's click. Not covered: the time in which no web host runs, a share made by hand that the user never turned on in
  Settings, and one made under an earlier tailnet name once the pages are turned on under a new one: one share is on record.
- **Where the choice is kept**: `web.pages.json` beside `web.json`, read by every start of the web host, so it holds after a log-in or
  an update. It names :8444, and says whether that one is shared; each other address has a record of its own (`web.pages.8445.json`), there from just before it is
  shared until tailscale says that it is not. When something else joins our share at :8444, what may be left of it goes to
  `web.pages.8444.json`, and is ended once it is alone there and the pages are off. A page gets only an address that is on record, looked up as it opens, so more addresses
  need no new start. For a web host on another computer there is no button yet: it needs `--pages-host`, once for each address, and
  the commands run by hand.
- **Going back to a version that knows one address**: it reads and rewrites `web.pages.json` alone, so the other records stay, and it
  answers at the other addresses that they are none of a page. The next newer version uses them again, or takes them back when the
  pages were turned off meanwhile. As the older one does not say which page it showed at :8444, that address is
  cleared once after every start of the web host. Not covered: while the older one runs and another program has the port, that version takes back
  :8444 only.
- States: `docs/states/phone-page.md`, and with several pages `docs/states/phone-page-addresses.md`. The page is listed before the access is looked at, so an access that ends in between
  finds it.

### Approvals (consent cards with WebAuthn)

- **Two halves, both required.** The web host verifies; the session server insists. `WebApprovals`
  (`src/BeagleTerm.Web/Auth/`) checks a fresh assertion and relays `surface.action {approvedBy: {deviceId, method:
  "webauthn"}}` over its own local bridge; `SurfaceRpcHandler` refuses a remote window's consent answer without that
  word (`verification-required`), answers only a `UserConsent` question with it (never overuse or auto-continue), and
  `UserConsent` records who answered each question (`Recent`, bounded at 64, and the daemon log: `allowed by device d_…
  (webauthn)`). The socket never carries an approve act: `surface:action` on a `beagle-` id is refused to every device.
- **Registration** is the phone's, from a tap in its settings (`ApproveControl.svelte`): a platform credential,
  `userVerification: "required"`, attestation "none", RP ID = the Origin's host. One per device in
  `web_device_credentials` (migration 18), deleted with the device in the same transaction as a revoke or expiry.
- **Each answer** has its own challenge, `nonce ‖ SHA-256(domain, device, owner, consent id, decision)`, single use,
  60 s; the host recomputes it from what the answer claims, so an assertion answers one card one way. Allow and Deny both
  ask for Face ID (the audit names the device either way); dismissing a card still declines it without one.
- **Verification by hand** on `System.Security.Cryptography`: a definite-length CBOR reader (`Cbor.cs`), COSE ES256 /
  RS256 keys, authenticator data, clientDataJSON; ES256 signatures are DER. Tested against fixed vectors generated with
  Python's `cryptography` (`WebAuthnVectorTests`) and end to end with a hand-written authenticator (`WebApprovalsApiTests`).
- **The scope** is granted on the approval card ("Approve") or per device in Settings › Remote access, off by default,
  revocable; the host re-reads the device row on every consent request.
- **Agent chats, turned on from the phone** (revised 2026-12-24 at the user's request). A device with the approve scope
  may give itself ONE more scope, **chats**, with the same fresh assertion (`/api/scope/*`, `WebApprovals.ScopeGrant`;
  the button is `ChatsOff.svelte`, in the Chats tab and in "Start agent"). Why approve is the condition: it is the user
  saying, at the computer, that this phone's Face ID counts as them. Full terminal, Start agents, Transfer files and
  Approve itself are still turned on at the computer only: a phone cannot give itself plain shells, starting agents or
  the host's files. Chats is a real grant all the same: prompts to an `/acp` agent, and answers to its permission
  requests, need no Face ID once it is on. Turning anything off stays at the computer, and turning Approve off leaves
  chats on. The scope is added in one write that checks approve in the row as it is at
  that moment (`AddWebDeviceScope`), so it undoes nothing the computer changed meanwhile, and one Face ID turns it on
  once: an old answer does not turn it on again (`docs/states/phone-turns-on-chats.md`). Settings and the approval card
  say that Approve includes this.
- **Remote hosts:** not answerable from the phone. The design gives the phone consent cards and is silent on a remote
  daemon's; W5 kept those at that computer, and so does this (`remote-host`). An older remote daemon would also not know
  `approvedBy`.
- **Never:** secrets and SSH credential prompts are not consent cards — `secret:*` and `auth:*` stay off every scope,
  and the secret store needs the local window. Tests hold that an approve-scoped device with a valid assertion reaches
  neither.

## Files (desktop and phone, one mechanism; added 2026-12-11)

- **Attach a file to a terminal.** A file dropped or pasted into a terminal on the desktop (any file, not only an
  image), or chosen with the phone's attach button (Files › Attach, a paste into the compose box, a drop on the view),
  is written on the terminal's HOST — where the program in it runs and reads files — and its path is put at the
  prompt. The daemon owns it (`PasteRpcHandler.Files`, `paste.fileBegin/Append/End/Abort`): in chunks of at most
  192 KB (a phone frame is bounded at 256 KB, and no hop should hold a large file as one message), each at exactly
  the offset received so far, with no cap but the room on the disk (docs/design/file-transfer.md), under
  `<data>/pasted-files/<stamp>-<random>/<safe name>` (the name kept, reduced to letters, digits, `.`, `_`, `-`; 0700
  parent), kept 30 days after the last write or read, at most 16 open uploads. It answers
  `{path, insert}`: `insert` is the path as that host's shells read it (bare, else single-quoted on Unix, double-quoted
  on Windows), and the client types exactly that.
- **One GUI relay** (`FileTransferHandler`, `files:uploadBegin/Chunk/Status/End/Abort`, `files:download`), routed like every
  read by `sessionManagerId` (a session manager's id on the desktop, a remote host's route id on the phone), and one
  client module (`lib/utils/host-file-transfer.ts`) used by the desktop's `terminal-files.svelte.ts` and the phone's
  `file-transfer.svelte.ts`.
- **Desktop.** A drop or paste of files on an inline terminal goes to that terminal's program (`pty-setup.ts`,
  `InlinePtyTerminal`); a drop on the rest of the pane puts the paths in the console's command input. A drop that holds
  a FOLDER is still copied into the session's directory (`transfer:uploadTree`): a page cannot read a folder. Drops on
  a directory listing still copy into that directory. Download stays `transfer:download` (listing rows, the viewer).
- **Phone.** The terminal view's Files sheet: Attach (types the path; with no typing allowed here it sends the file
  and shows the path; several go one after the other, with Cancel, and a send that stops says what is there already and
  goes on from the same place with Retry), and Save a file from the computer by its path as printed — the host resolves it
  (`process.resolvePath`, the same rule a desktop click uses) and serves it in 1 MB slices (`file.serve {offset, length}`).
  Any size: a page would have to hold the whole file, so the browser's own download takes the bytes (`WebDownloads`,
  `mobile/device-download.ts`). The page asks for the file (`POST /api/files/download/begin`) and gets a link for this
  device and this one file, opened in a hidden frame (`GET …/file/<link>`), and asks `…/status` how far it is. A GET is the
  only request a browser repeats by itself after a lost connection. The link opens nothing alone: every request needs the
  signed-in device's cookie and the files scope, and one another site caused is refused. It must be opened within a minute
  by the sign-in that asked, works for a day after that, and is in none of our logs. The host sends `Content-Length` first and breaks
  the connection on any failure, so a browser never keeps a part as the file. A part (206) is sent only for a range that
  names the version the browser has, and only while the host still finds that file unchanged; anything else
  gets the whole file as it is now. A slow browser holds the reading back to one slice; after five minutes of taking
  nothing its connection ends, and it can go on later. Revoking the device, taking the
  scope away or signing out ends it at once. `TerminalView.openFiles(path)` is the hook a tapped path uses.
- **Scope.** All of it is the per-device **files** scope ("Transfer files"), off until granted in Settings › Remote
  access (`remote:setFiles`, and `remote:hostSetScope` for another computer's web host). Typing the path is the typing
  scopes' (`screen:input` for an agent, `screen:inputAny` with Full terminal) and the daemon's device rules: never a
  secret prompt, never beside an unsent line at the computer. When typing is refused the file is still on the host and
  the sheet says where. The hub sends every `files:*` reply to the socket that asked (by correlation id, at most 8 in
  flight per socket, forgotten after 2 minutes unanswered), never broadcast: another device without the scope never
  sees a byte or a path.
- **Browse, view and edit on the phone** (added 2026-12-21). Files › Browse files opens a full-screen browser where
  the terminal stands (`files:locate` → `process.resolvePath` with the terminal: its deepest process's working
  directory; a host with no `/proc`, or a terminal it cannot place, opens at the user's home). A path tapped in the
  terminal offers **Open**, which the host resolves the same way and shows in its folder. Listing is the desktop file
  tree's capability (`files:list` → `filetree.list`, one level). Viewing is the desktop viewer's preview read
  (`files:read` → `file.read {maxBytes: 512 KB}`): cut ON the host, the reply carries the file's real size, and the
  phone says "Showing the first N of M" — never a silent cut; a cut preview is never editable. Whether a file is text
  is the daemon's call (`unsupportedReason`, now also for a cut preview whose bytes hold a NUL), and the phone names a
  binary file instead of showing it. Images (PNG, JPEG, GIF, WebP, AVIF, BMP, ICO up to 10 MB) come through
  `files:download` and are decoded in the page and drawn on a canvas: the web host's CSP refuses a `blob:` image. Text is highlighted by the desktop editor's CodeMirror and
  language rule (`language-detect.ts`), loaded with `import()` when a file opens.
  **Editing** a whole, versioned text file of at most 160 KB (one save must fit a 256 KB device frame) saves through
  `files:write` → `file.write` with the content version the read returned (`expectedVersion`, mandatory on this road).
  The daemon refuses with a `conflict` when the file changed on disk since — the desktop editor's rule and words
  (`conflictFromReply`, `conflictMessage`) — and the phone keeps the draft and offers Reload (which discards it) or
  copying it. The content version is a hash of the bytes, a stronger test than comparing size and mtime. An unsaved
  draft is kept in the phone's own storage (a device writes no desktop layout), at most 20, each with the version it
  was based on; reopening the file checks it with the desktop's `restoredDraftConflict` before any save. Saving needs
  the **terminal** scope (Full terminal) as well as **files**: writing any file the user can write is as much power as
  typing into a shell (`DeviceGate.Refuse`). Without it the viewer says how to turn it on.
- **Shown, not saved** (added 2026-12-25). An SVG, a larger picture, a video, a sound and an HTML page are drawn by an
  element of the phone's page (`<img>`, `<video>`, `<audio>`, a frame) that reads them from the web host's own address
  (`WebViews`, `mobile/file-show.ts`): a phone cannot reach the loopback address the desktop's viewer uses. The page asks for the
  file (`POST /api/files/view/begin`), gets a link for this device and this one file (`GET …/file/<link>`), and ends it with
  `…/close`. Every request needs the signed-in device's cookie and the files scope, and one another site caused is refused;
  the link is in none of our logs. One range per request (206), streamed a slice at a time, of any size; a file that
  changed, also one that only grew, ends its link (410) on every connection and breaks off what is being sent, so no player puts
  parts of two versions together; the page offers to open it again, except for an HTML page, whose frame does not say that it
  got nothing. A released host that names no versions sends the file whole each time, never a part. What is in a file is not trusted: each answer
  is a CSP sandbox without scripts that loads nothing, only the app may frame it, and the frame has an empty `sandbox` of its own. Bounds: 8 open files
  per device (the one not read for longest goes) and 64 in all, 6 connections per device, 2 minutes without a byte taken, 4 hours
  without a request. Revoking the device, taking the scope away or signing out ends all of it at once, also a file still being
  opened (`docs/states/phone-view.md`). PDF and everything else is saved to the phone instead; what the phone cannot
  play says so and offers that.
- **Deferred:** the Web Share Target (sharing a file INTO the installed app from another app) needs a POST endpoint
  and the service worker to hand the file to a chosen terminal.
