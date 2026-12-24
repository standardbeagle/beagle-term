---
paths:
  - "src/BeagleTerm.Core/Utilities/BeagleTermPaths*.cs"
  - "src/BeagleTerm.Core/Utilities/PathSettings.cs"
  - "src/BeagleTerm.Core/Utilities/SocketPathBuilder.cs"
  - "src/BeagleTerm/Pty/Transport/RemoteHostLayout.cs"
  - "src/BeagleTerm.SessionServer/ServerLog.cs"
  - "src/BeagleTerm/App/DiagnosticLog.cs"
  - "tools/bctl/paths*.go"
  - "tests/fixtures/paths-vectors.json"
---

# Instances and paths

**Instance isolation is both halves or neither — locally AND on every remote host.**
`BeagleTermPaths` scopes the database AND the socket namespace off one instance name, because
isolating either alone leaves a hole: separate databases but a shared daemon means one instance can
still reach the other's PTY sessions through ids it happened to learn; a separate socket but a
shared database means two daemons writing the same desktop rows. Default (`default`) keeps the
historical paths so an upgrade orphans nobody; naming an instance moves it to
`~/.config/beagleterm/instances/<name>/` and suffixes the socket directory. Names are normalised
before they become a path component — they also land in a Unix socket path, and `sun_path` is a
hard 108 bytes that fails `bind()` rather than truncating.

Remote daemons follow the GUI's instance (`RemoteHostLayout`, the one owner of the remote layout).
They used to be "always the default instance", so the installed app and every dev build deployed
into one `~/.beagle-term`, bound one socket and took one deploy lock — each found the other's
daemon on a different build and asked to replace it, and an unanswered question left one running
on the other's server. Now the default instance keeps exactly the historical remote paths
(`~/.beagle-term`, `$XDG_RUNTIME_DIR/beagle-term` else `/tmp/beagle-term-<user>`,
`~/.beagle-term.deploy.lock`, `~/.beagle-term/server.log`), and a named one gets `~/.beagle-term-<name>`
(payload, version markers, and the daemon's `server.log`), a `-<name>` socket directory (pid file, key), `~/.beagle-term-<name>.deploy.lock`, and a
daemon + `--attach` relay launched with `env BEAGLETERM_INSTANCE=<name>` so the daemon scopes its
socket, data and transcripts the same way. Every host script is built from it — never spell
`.beagle-term` in a script again. The socket prologue mirrors `SocketPathBuilder`'s `sun_path`
fallbacks with the digests computed GUI-side. `RemoteHostLayoutWslTests` runs the generated
scripts in WSL against a temp `$HOME`. The daemon's log is the one path the DAEMON computes for
itself (`ServerLog`), so the directory rule lives in `BeagleTermPaths.ServerDirNameFor` and
`RemoteHostLayout` publishes it (`ServerLogPath`): a named instance's log used to be
`~/.beagle-term/server-<name>.log`, inside the default instance's directory, which a default WSL
redeploy replaced whole. Both transports' redeploys now clear the install directory but keep its
`*.log` files.

The first `dev` start copies the default `sessions.db` (and WAL) into `instances/dev` once — a copy,
never a move. Debug logs follow the instance too: `%APPDATA%\BeagleTerm` for `default`,
`%APPDATA%\BeagleTerm\instances\<name>` otherwise (`DiagnosticLog.DirectoryFor`).

**Every location has one owner: `BeagleTermPaths`, reading `PathSettings`** (`BeagleTerm.Core/Utilities`).
A user can move each folder (runtime, data, state, logs, crash, transcripts, history, plugins). They do it
with a `BEAGLE_*_DIR` variable or a line in `~/.config/beagleterm/paths.conf` (or the file `BEAGLE_PATHS_FILE`
names). A variable takes precedence over the file, and the file over the default. A named instance gets
`<root>/instances/<name>` under each configured root; under the runtime root it gets `<root>/<name>`,
because that path counts against the socket limit. Never compute an app location anywhere else. Add a
setting to `PathSettings.All`, put its rule on `BeagleTermPaths`, and call that.

Socket paths fall back in a fixed order (`SocketPathBuilder.Build`/`CandidateDirectories`):

1. The natural name.
2. A digest name.
3. For a named instance, a compact instance directory.
4. A `bt-<8 hex>` short folder beside the default one.
5. `SocketPathTooLongException`, which the crash screen explains (set `runtime`).

A configured runtime root is never fallen back from. Three implementations must agree:

- the C# rules;
- `bctl`'s Go mirror (`tools/bctl/paths.go`);
- the host prologue (`RemoteHostLayout.BuildSocketPathPrologue`), which reads the host's own `runtime` key with `sed` and computes the `bt-` digest with `sha256sum`.

All three are held to `tests/fixtures/paths-vectors.json`:

- `PathSettingsTests`;
- `paths_test.go`;
- `RemoteHostLayoutShellTests`, which runs the prologue in a real `sh`.

Change the rule, the vectors and all three together. The test assembly and the Go `TestMain` point
`BEAGLE_PATHS_FILE` at a missing file, so a developer's own `paths.conf` can't steer the suite.
To see where every location is and which setting decided it, run `BeagleTerm.SessionServer --paths`
or `bctl paths`.
