---
paths:
  - "src/BeagleTerm/Pty/Transport/DeployLockOwner.cs"
  - "src/BeagleTerm/Pty/Transport/Host*.cs"
  - "src/BeagleTerm/Pty/Transport/RemoteConnectionBase*.cs"
  - "src/BeagleTerm.Core/Pty/Transport/HostSetup.cs"
  - "src/BeagleTerm.Core/PowerShell/Remoting/**"
  - "src/BeagleTerm.Core/Utilities/ServerDeployment.cs"
  - "src/BeagleTerm.Core/Utilities/LiveUpgradePolicy.cs"
  - "src/BeagleTerm.Core/Utilities/IServerReplacementConfirmer.cs"
  - "src/BeagleTerm.Core/Utilities/GlobalizationFallback.cs"
  - "src/BeagleTerm.SessionServer/LiveUpgrade/**"
  - "src/BeagleTerm.SessionServer/WindowsShells/**"
---

# Deploying to hosts

**The deploy lock answers to an owner** (`DeployLockOwner`, `RemoteConnectionBase.TakeDeployLockAsync`
— one skeleton for both transports, which each had their own copy). The lock's `owner` file holds
`token=… machine=… pid=… start=…`, and that buys two things the bare directory could not. Release
is compare-and-remove (`RemoveDeployLockScript(token)`): it used to be an unconditional `rm -rf`,
so a holder stolen from after the stale timeout deleted its successor's lock, and a connect
cancelled after the host had made the directory — acquire ran outside the caller's `try/finally` —
leaked it for the full five minutes. And a contended acquire now learns WHO holds the lock before
waiting: the first attempt does not wait and prints the holder, and a holder that is a process of
THIS machine (same machine id, pid gone or reused — start time compared) is released by its own
token at once. That is the force-quit-and-relaunch case, which used to be five minutes of *"Another
deploy is in progress"*. Everything uncertain still waits and ages out as before: another machine's
deployer, an owner an older build wrote (no token), a host with no stable machine id. Never widen
that — declaring a live deployer dead is the corruption the lock exists to prevent. The runner
still clears the lock on the hosts it owns: it is cheap, and it covers a lock left by a build from
before the owner file carried a token.

**Deploy topology.** FD (`linux-x64-fd`, needs .NET 10+) vs SC (`linux-x64`, self-contained).
`ServerDeployment.IsDotNetCompatible` is the **sole** judge — never re-decide it elsewhere.
`ServerDeployment.SelectEmbeddedServer`/`ResolveLocalVersionHash` are the single decision
points for directory selection and the local hash.

**A host is deployed to as it comes.** .NET ends every process on a host without ICU, and a stock
Ubuntu 26.04 has none, so the daemon start and the staged server's check ask for one in `sh`
(`HostIcu`) and, without it, start the server in invariant-globalization mode
(`GlobalizationFallback`). The daemon takes those variables out of its own environment before any
child exists, and gives them back only to itself started again (a live upgrade's successor, a runspace
host): a new place that starts the session server must call `GlobalizationFallback.ApplyTo`. The
relays (`--attach`, `--tcp-relay`, `--upgrade-daemon`, and `bctl`'s) always run without cultures.

`HostPreflight` is the one place that asks what a host has: one script and one judge for SSH and WSL,
run under the deploy lock before anything is uploaded, after a start that failed, by the doctor, and
(read-only) by an attach-only connect that found no server. Its remarks hold the inventory of every
library and tool and what happens without each; a script that starts to use a new tool adds it there or
has a path without it. A host that cannot run the server fails with `HostSetupNeeded`, carrying a typed
`HostSetupProblem`: `HostSetup` composes the words and owns the command for each distribution, and the
host's own output goes to the log whole (`HostSetup.Diagnose` reads a crash the preflight did not
foresee). The window says "needs setup", never "unreachable"; "Install it for me" opens a visible
terminal after showing the command, and nothing else ever runs `sudo`. `HostSetupWatch` then asks the
host again with an attach-only connect, which uploads nothing, and the window reconnects once it can.
A Windows computer is told apart by the FIRST command of a connection (`HostPreflight.WindowsQuestion`, one line
cmd, PowerShell and `sh` all accept): cmd runs the pieces of a POSIX script sent to it, and a Windows sshd answers
later commands of a connection with the first one's result. Never put an exec before it. It is never watched:
the window offers `ssh` in a terminal of this computer and PowerShell remoting instead.
What a host merely goes without (ICU, CA certificates, time zones) is a row in the doctor.

PowerShell remoting answers in the same vocabulary. `PsRemoteConnector.ExplainAsync` asks after a
failed open: over SSH an ordinary exec (`PsRemoteSshProbe`: is PowerShell installed, does it start,
does sshd refuse the subsystem), over WinRM the error code and the port (`PsRemoteWinRm`). The SDK
says only that its ssh process ended, so never classify an SSH failure from its text alone. The
command that edits sshd_config copies it, checks it with `sshd -t` before the restart and puts the
copy back when either fails; keep that order. A WinRM command is only ever shown, with the computer it
runs on and what it opens. `scripts/test-installer-containers.sh` deploys the real payload to stock
images.

**A Windows shell on a WSL host is a command name the daemon resolves** (`windows:pwsh`,
`WindowsShellHost`; docs/features/windows-shells.md). The name is what a tile, an attachment and a restart
keep, so every start finds the program, checks its rights and maps the folder again; never record the
resolved path. Three rules, each measured: it starts through the distro init's `/run/WSL/1_interop`, never
an inherited `WSL_INTEROP` (a program started through a `wsl.exe`'s own socket dies with that `wsl.exe`, so
closing the window killed the shell); it is refused at High integrity (interop runs programs as whoever
started the distro, and a distro started by a highest-privileges task makes every one an administrator's
with no prompt); and `WSLENV` is cut to what the daemon itself was started with, because it is the only way
a token or secret could cross.

- Restarting the dev server does **not** reload the session server → `tman stop-daemon`
  (`--stop-local` is a SessionServer mode; running it on BeagleTerm.exe launches the GUI).
  It asks the daemon to stop gracefully first (`server.shutdown`: SaveState, then a
  `server.shuttingDown` notification to every attached client) and kills only after a grace
  period. It stops the CURRENT instance only; `--all-instances` (what the `stop-daemon` alias
  passes) crosses namespaces, so it also reaps an E2E instance's daemon.

- **An older server that can be upgraded with nothing cut off is not asked about.** The GUI attaches,
  asks the daemon's live preview, and upgrades live-only with a status on the host tag and no message;
  anything cut off (pipes `/claude`, a running command, an agent chat, something busy) is the
  `UpgradeImpact` question. The rule is `LiveUpgradePolicy` only; a refused live swap keeps the old
  server and asks, never restarts. `BEAGLE_UPGRADE_ASK=always` asks every time (docs/design/live-upgrade.md §5.1b).

- **A replace-the-server question nobody answered is not a decline.** `IServerReplacementConfirmer.AskReplaceAsync`
  says who decided (`Approved` / `Declined` / `Unanswered`); a connection that kept an older daemon
  records `OlderServer`, its manager raises `OlderServerAttached` after `Connected`
  (`connection:olderServerAttached`), and the tab shows "Replace now" (`connection:replaceServer` →
  `ReplaceOlderServer`, a replacement connect with the version question approved for that one
  connect). The log says "Nobody answered…" for a timeout and "declined by user" only for a click.
