---
paths:
  - "src/BeagleTerm/Pty/Transport/*Connection*.cs"
  - "src/BeagleTerm/Pty/Transport/BridgeManagerSet.cs"
  - "src/BeagleTerm/Pty/Transport/*TransportConfig*.cs"
  - "src/BeagleTerm/Pty/Transport/Ssh*.cs"
  - "src/BeagleTerm/Pty/Transport/Mosh/**"
  - "src/BeagleTerm.Core/Mosh/**"
  - "src/BeagleTerm.SessionServer/Mosh/**"
  - "src/BeagleTerm.Core/Pty/Transport/TransportConfig*.cs"
  - "src/BeagleTerm/App/TransportResolver.cs"
  - "src/BeagleTerm/App/EventBridge.cs"
  - "src/BeagleTerm/App/Handlers/SessionManagerBridgeResolver.cs"
  - "src/BeagleTerm/App/Handlers/SessionTransportRegistry.cs"
  - "src/BeagleTerm/App/Handlers/ConnectionHandler.cs"
  - "src/BeagleTerm.Frontend/src/lib/utils/host-name.ts"
---

# Transports and connections

**Transports.** `WorkspaceConnection` (SSH, Tmds.Ssh) and `WslConnection` share
`RemoteConnectionBase` (bridge/watchdog/verify) and `RemoteConnectionManagerBase`
(reconnect/backoff/locks). SSH deliberately keeps a richer reconnect path than WSL via
overridable hooks — base defaults encode the lean WSL behavior, so a missed hook degrades
toward WSL rather than silently granting it SSH's events. Don't unify the asymmetries:
verify budgets (SSH 5s / WSL 15s) and connect timeouts (SSH 120s / WSL 180s) differ on
purpose.

**A transport decision has one owner.** Three things used to be re-decided in whichever service
needed them, and each set of copies had drifted:

- *What a config is* — `TransportConfig.Kind` / `ConnectionKey` / `Uri` / `HostLabel`. These were
  `config switch` blocks in both connection managers, the PTY transport, `BridgeSessionContext`
  and `SessionTransportRegistry`; one keyed local as `"local"` and another as null, and the WSL
  default distro was `"default"`, `"wsl"` or `"WSL"` by file. `ConnectionKey` is null for a
  transport with no session server (raw `ssh://`, `docker://`).

- *Which bridge manager serves a session manager or a config* —
  `SessionManagerBridgeResolver.RouteFor` / `ManagerFor`. This lookup was written out six times
  (`SmHandler` ×2, `ProcessHandler` ×2, `DesktopShutdown`, the resolver), each commented as
  mirroring another. A route always yields a usable manager and SAYS what it found (`IsKnown`,
  `HasBridgeManager`); what to do about an unknown id is the caller's policy. The local fallback
  for an unregistered id is load-bearing — the registry is in memory and the local daemon is not,
  so after a backend restart a page's local managers are unregistered here and alive there — but
  it cannot speak for a remote host, so an answer that would be read as proof (`process:attach`'s
  `not-found`) is only given when the route `IsKnown`. Nor may it RUN anything for one: `sm:exec`
  naming an id it does not know is refused `session-manager-gone` before any bridge is asked (the
  page reconnects the tab on its own host and sends the command again), as spawn, input and resize
  already were — an SSH tab whose manager had been retired ran `cd /tmp; Get-Location` on this
  computer and printed `C:\tmp` under the host's badge (`command-host` model).

- *Mosh* — `mosh://` is an `SshEndpointConfig` served by the LOCAL daemon (`ServedByLocalDaemon`), since it has no session server
  of its own. The daemon owns the UDP side and the terminal (`SessionServer/Mosh`); only the window can sign in. So the daemon answers
  a connect or a spawn that needs a new mosh-server with `JsonRpcProtocol.MoshStartRequired`, the window starts one
  (`MoshStarter`) and sends the request again with the `mosh` parameter. That parameter holds the session's key: it goes into that
  one request, never into a log, a record or a reply. The protocol code is clean-room; never read Mosh's GPL source for it.
  → docs/features/mosh.md

- *Connection state and the by-key controls* — `ConnectionStateChanged`, `CancelConnect`,
  `TriggerReconnect`, `CancelReconnect`, `Disconnect` are on `ISessionBridgeManager`, addressed by
  connection key; a manager that does not own a key does nothing. So `EventBridge` has one
  forwarder over `ServiceContainer.BridgeManagers` (it had one hand-written copy per transport,
  and the local manager now reports its own state in the shared vocabulary), and
  `TransportResolver` / `ConnectionHandler` address the managers as a set instead of downcasting
  or calling `WorkspaceConnectionManager.Default`. The members are default interface members:
  the base class implements them as virtuals because **a member declared on a derived class does
  not implement an interface listed on its base** — it would silently get the no-op default
  (`TransportIdentityTests` pins this).

- *Which manager serves a config* — `BridgeManagerSet.ManagerFor` (`ServiceContainer.Bridges`).
  `TransportResolver`, `SessionContextManager` and the route resolver each had the switch, and
  they disagreed on a config with no session server: null in one, the SSH manager in another.

- *One reconnect attempt* — `RemoteConnectionManagerBase.TryReconnectAttemptAsync`. Each manager
  wrote its own and they drifted on things neither meant to differ on (WSL posted stage progress
  asynchronously, dropped the stage message, and published a connection whose bootstrap finished
  as the loop was cancelled; SSH built its connection by hand, skipping `CreateConnection`). What
  a transport varies is two hooks — `MapReconnectAttemptState` (SSH reshapes a failed attempt,
  the lean default swallows it) and `OnReconnectAttemptPublished` — never the sequence.

- *An absent host* — `RemoteConnectionManagerBase.Away.cs`, for both transports. A dropped host gets
  the reconnect ramp (30 full attempts, ~13 minutes); after that it is **away**, not failed: probed
  with no end at a capped, jittered interval (30s doubling to 5 min), ATTACH-ONLY — never a deploy, a
  daemon replacement, a daemon start or a credential prompt, and a stopped WSL distro is not booted.
  `HostNeeded` (set in `MessageRouter`: a registered session manager or a desktop row on that host)
  ends it when nothing needs the host; a manager without one gives up at the ramp's end as before.
  `AwayHostPolicy.NeedsUser` failures (sign-in, host key, config, setup) and a cancel stop it. What
  somebody asks for — `sm:connect`, Reconnect (`AskedFor`) — gets a full attempt at once; any other
  request that joins brings the next probe forward. The page is told with `reconnecting` +
  `away` / `lastSeen`; its wording is `awayPhrases` (connection-summary.ts), and nothing spins.
  Its states and the orders that matter are models: `tests/Statewalk/models/host-connection.kdl`,
  `host-connection-ssh.kdl`, `host-stop-race.kdl` and `host-drop-race.kdl`. Change the rule and the model
  together.

- *Leaving a host* — `RemoteConnectionManagerBase.Disconnect`, for both transports. It holds the key, and every
  later connect and every reconnect loop (`StartReconnect`) is refused until the user asks for the host again:
  Reconnect (`TriggerReconnect`), or opening something new there. Each disconnect has an id, which is the hold. A
  request somebody pressed carries `userOpened.seenDisconnects`, the ids its window had heard of (`user-open.ts`,
  `UserOpen`), and `OpenedByUser` lifts the hold only if the current one is among them, so an open sent before the
  press cannot undo it. Never add the fact to a connect the window makes itself (rebind, restore, its own listing).
  A new request that opens something for the user calls `OpenedByUser` in its handler and is added to `UserOpenTests`.
  `ConnectAgain` is Reconnect for a host with nothing open, which leaves no loop to restart.

- *Host scripts* — the socket layout, the stale-socket rule, the dotnet probe
  (`RemoteDotnetProbeScript`) and kill-by-pid-file (`KillDaemonByPidFileScript`) are constants on
  `RemoteConnectionBase`. `ConnectionDoctor` is written once over a host shell plus the config's
  manager and uses those constants: its private copies had drifted until it reported a socket with
  no pid file as STALE and offered to delete it — the removal the connect path had stopped doing
  because it orphaned live daemons. A missing pid file is `UNVERIFIED`, and nothing removes on it.

- *A profile's URI* — `TransportConfigProfileFactory.FromProfile(profile).Uri`. A hand-written
  second mapping spelled a user-less SSH profile `workspace://@host:22`, an empty user that
  nothing downstream filled in.

- *The port an SSH connect uses* — `SshDestinationBuilder` (connect, raw PTY, doctor). A port the
  URI or the alias's `Host` block named is pinned; one nothing named (`PortIsDefaulted`) is left
  out of the destination so Tmds.Ssh takes it from its own reading of `~/.ssh/config` (`Match`,
  `Include`), else 22 — OpenSSH's order. The destination always carried the parse-time port, so a
  Port the one-file parse cannot see was overridden by 22. `ConnectionKey` still carries the
  parse-time port (it is needed before any connect); the host stays the resolved HostName, because
  handing Tmds.Ssh the alias makes it parse the alias's block and it throws on `HostKeyAlias`,
  `ProxyCommand` and other directives it does not implement. (Directives it accepts at one value only,
  such as `CheckHostIP`, are left out by `SshConfigPreprocessor`; `ForwardAgent` / `ForwardX11` are
  switched off in `SshSettingsBuilder`.)

- *Which address of a host is dialled* — `SshAddressDial`, for the connect, the raw PTY, Mosh's sign-in and
  the doctor's checks: all of them in resolve order, 250 ms apart, first to answer wins, within the 5 s TCP
  limit. Tmds.Ssh is always given the NAME, because it checks and records the host key under what it is
  given; never hand it an address that answered. The dial replaces the library's private
  `Connect._defaultConnect` (no public seam up to 0.91.0), so a Tmds.Ssh update runs `SshAddressDialTests`
  first. A host behind a ProxyJump is opened by the bastion and never resolved here.

- *The frontend's connection key* — sent by the backend (`connectionKey` / `hostLabel` on
  `sm:connected` and `sm:active-list`, read through `remoteConnectionKey`). The page derived it by
  stripping the URI's scheme, which cannot know what the backend fills in: a default-distro
  `wsl://` keyed as local and followed the local daemon's state, and `workspace://host` never
  matched the `user@host:22` its state is reported under. The backend's kind vocabulary says
  `workspace` where the frontend's says `ssh`; normalise at ingestion (`connectionKindFromString`),
  never with a cast.

- *What a computer is called* — `TransportConfig.ComputerNameFor(reportedHostName)` over
  `ComputerName` (`BeagleTerm.Core/Utilities`). Every daemon reports `hostName` on `health` /
  `sm.connect`; the GUI sends `computerName` on `sm:connected` / `sm:active-list`: the reported name,
  else the SSH alias, else the address; this computer's own name for `local`; `<this computer>
  (WSL <distro>)` for a distro. The page remembers it per key (`hostIdentity`, pref
  `hosts.computers`) and prints EVERY host through `hostLabelOf` / `hostTitleOf` (`host-name.ts`):
  rename, else that name — with the address, user or port added only when two keys reach a computer
  of the same name — else the old fallbacks. One machine used to read `100.64.0.12`,
  `beagle@100.64.0.12` and `basehub` on three surfaces. Display only: keys, URIs and
  records are unchanged. `host-display-invariant.test.ts` fails on a component printing a raw host
  field or URI.

Naming a concrete transport in a composition root is fine. Branching on transport kind in a
second place is the thing to refuse: add the question to the config, the route or the manager
interface, and ask it there.
