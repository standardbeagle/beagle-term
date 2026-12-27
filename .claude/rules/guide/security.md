---
paths:
  - "src/BeagleTerm.SessionServer/Capabilities/**"
  - "src/BeagleTerm.SessionServer/FileRpcHandler*.cs"
  - "src/BeagleTerm.SessionServer/CallerIdentity.cs"
  - "src/BeagleTerm.SessionServer/ProcessTokens*.cs"
  - "src/BeagleTerm.SessionServer/AgentChatCallers.cs"
  - "src/BeagleTerm.SessionServer/UserConsent.cs"
  - "src/BeagleTerm.SessionServer/OwnershipGuard.cs"
  - "src/BeagleTerm.SessionServer/Secrets/**"
  - "src/BeagleTerm.SessionServer/Surfaces/SurfaceStore.cs"
  - "src/BeagleTerm/App/ErrorSanitizer.cs"
  - "src/BeagleTerm.Core/Acp/AcpMcpServers.cs"
  - "src/BeagleTerm/Pty/Transport/SshPtyTransport.cs"
  - "src/**/packages.lock.json"
  - "src/BeagleTerm*/*.csproj"
  - "tools/lint/*private-names*"
---

# Security requirements

**No private infrastructure names in the tree.** This repository is public: a machine name, a
tailnet address, a personal mailbox or a client project in a comment, doc or test fixture is
published. Use the aliases (`basehub`, `basebox`, `buildhostN`, `100.64.0.x`, `/home/dev`) or
neutral examples. `tools/lint/check-private-names.{sh,ps1}` (CI: `private-names-lint.yml`, every
change, no paths filter) fails on the names in `tools/lint/private-names.txt`, which stores them as
SHA-256 so the list does not publish them; add one with `--hash 'name'`. It matches a name inside
`user@name:22`, `name.ts.net`, `name-2` and a path pair like `home/name`.

1. **Contain paths at capability boundaries.** `GitRpcHandler.ResolveContainedChild` +
   `EnsureHandleRemainsContained` is the reference implementation: per-segment reparse-point
   checks *plus* a post-open `GetFinalPathNameByHandle` check to close the TOCTOU. Copy that
   shape for any new file-touching capability.
   **`FileRpcHandler.ResolveRemotePath` is not containment and never can be** — the file tree
   and viewer browse the whole host by design, so `file.*` is an arbitrary-filesystem capability
   bounded by the daemon's uid. It rejects `..`, and it *does* contain a **relative** path to the
   session cwd (normalize, then re-check against the root), but an absolute path is normalized
   and allowed. Anything that needs real containment resolves through `ResolveContainedChild`.

2. **Validate bounds before allocating.** Opening, writing and whole-file
   `file.read`/`file.serve` cap at `FileRpcHandler.MaxFileBytes` (50 MB). A download has no size cap:
   it reads slices of at most `MaxRangeBytes`, each charged to the memory budget, and fails if the
   file changes between slices other than by growing. `file.read` takes
   an optional `maxBytes` that truncates *on the host* (it only narrows the cap, never widens it)
   and reports the file's real byte length alongside a `truncated` flag; callers must not read a
   file to infer its size — use `file.stat`. `ServerClient.ReadLineAsync` frames lines by hand and
   bounds the accumulation at `MaxFrameChars`, because `StreamReader.ReadLineAsync` would let a
   newline-less frame grow until the daemon OOMs and takes every live PTY session with it.

3. **Never leak internals in errors.** Public RPC errors are allowlisted (`RpcErrorScrub` in the
   daemon); the GUI dispatcher's catch-all replies with `ErrorSanitizer.ForClient(ex)` and logs
   the exception. Handlers that catch their own exceptions must do the same — reply with an
   allowlisted message via `ReplyError`, never `ex.Message` — and must echo the request's ids
   (`RequestIds.From(payload)`), or the frontend sees a silence timeout instead of the error.

4. **Never touch user/system SSH files.** Test fixtures write only to
   `tests/playwright/.ssh-test-state/`; the app is pointed there via
   `BEAGLETERM_SSH_KNOWN_HOSTS` (`SshPtyTransport.ApplyIsolatedKnownHosts`).

5. **A project referenced by the SessionServer must declare its RIDs.** With
   `RestorePackagesWithLockFile=true`, NuGet writes one lockfile section per *(framework, RID)*
   it restored for. A library that declares no `RuntimeIdentifiers` gets restored for its
   framework alone on a plain `dotnet build`, so the restore rewrites its lockfile **without**
   the `net10.0/<rid>` sections — silently deleting what remote self-contained deploy needs,
   while every Windows build stays green.
   `BeagleTerm.Capabilities`, `.Core`, `.Services` and `third_party/XTerm.NET` therefore declare
   `<RuntimeIdentifiers>win-x64;linux-x64;osx-x64;osx-arm64</RuntimeIdentifiers>`, matching
   `BeagleTerm.SessionServer`. **Keep the five lists in step**: a RID the server publishes but a
   dependency omits reintroduces the trap for that platform. `win-x64` was that RID for a while —
   the server is published for it as the Windows app's local daemon, so every `tman publish-win`
   added a `net10.0/win-x64` section that the next plain restore removed again.
   This replaced a standing "git checkout those lockfiles after any restore" workaround. If you
   ever see a diff deleting `net10.0/<rid>` sections, a `RuntimeIdentifiers` line has gone
   missing — do not re-add the workaround.
   **Do not restore with `-r <rid>` to "fix" a lockfile.** That narrows the restore to one RID and
   strips the other two, which is the same damage in a new shape — it was the old workaround's
   companion habit and it now causes the problem it used to paper over. A plain
   `dotnet restore BeagleTerm.sln` produces every declared RID.
   Still watch for plain **version drift** (`7.5.9` → `7.5.10`): a restore picks up newer patch
   versions, it is not your change, and it does not belong in a feature diff.

6. **A caller is who its token proves, never who it says it is.** Each terminal is spawned with
   `BEAGLE_PROCESS_TOKEN` (`ProcessTokens`, revoked when the process goes); `bctl` sends it
   as `callerToken` on `msg.*`, `surface.*`, `process.*`, `pane.*` and `operation.*`, only to the
   daemon its terminal runs under. The daemon maps it to a process id (`CallerIdentity.Self`): a
   claimed `as` / `from` / `caller` naming another process is `not-you`, a claim with no token is
   `no-identity` — an old client acts as no process, never the one it names. Tokens are secrets
   like the socket key: never log, print or echo them. A program may still print its own, so every live
   token is redacted out of output by ONE redaction (`ProcessTokens.Redaction.cs`), applied where output enters the
   daemon (`SecretRedactor` for a PTY/pipe stream, `SecretText` for a runspace's) and where `PtyScreen`
   reads screen rows out. A new path that sends output or screen text out of the daemon reads it from
   one of those, never from raw bytes. The GUI declares itself the user's window
   (`window: true` on `surface.list` / `desktop.subscribe`; refused once a connection presented a
   token); only a window may act for any terminal, press a surface's actions, or close `by:"user"`.
   **Force is not a bypass of the user.** A process the window holds is user-held: a non-window
   caller's refusal carries `heldBy:"user"` and no client id, and `force:"user"` (or the window's
   id) posts an Allow/Deny question on that terminal and in the window's `ConsentDialog`, whatever the
   user ignores (`UserConsent`, 10 minutes, the asker is told it waits, grant remembered per
   caller/process/holder) and proceeds only on Allow — deny, dismiss, silence or no
   window refuse (`user-declined` / `user-no-answer` / `user-no-window` / `user-not-asked`), and an asker that leaves takes its
   question back. Terminals of the same pane session or a proven report-to
   link (`IsRelated`) may type into each other without asking. Force-by-holder-id between AGENTS is
   kept on purpose: it is an agent-to-agent handover, and both sides are tools. A gone owner's
   pinned surfaces may be closed by anyone and are bounded (`SurfaceStore.MaxEnded` 64, `EndedTtl`
   24h, removals logged); the rail lists them under "Ended". Limits, stated: the token is in the
   process environment, so a same-uid reader of `/proc/<pid>/environ` can take it, and the window
   claim itself is unverified — the threat this closes is one terminal's agent naming another, not
   a hostile process of the same user.
   **An `/acp` chat is a caller too.** It has no terminal, but BeagleTerm's MCP server acts for it
   (docs/features/acp-mcp-servers.md), so `AgentChatCallers` mints a token for `acp-<sessionId>`. The
   prefix is load-bearing: `ProcessTokens.Issue` is idempotent per id, so a client-chosen session id
   equal to a terminal's would otherwise be handed that terminal's token. The token goes only into the
   `beagleterm` server's entry in `session/new` and is revoked when the chat ends. Never log
   `mcpServers` values; `AcpMcpServers.Describe` names servers only.
