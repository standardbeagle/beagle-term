# Real terminals over PowerShell remoting

Status: **spike, incomplete**. Questions 1-6 were measured in part; 7, 8 and 9 have not been tested yet.
Each row below says which. Prototype: `spikes/psremote-terminal/`. Nothing here is wired into the product.

## Recommendation

**Go with a holder process; no-go without one.** A terminal hosted in the remoting process works on both PowerShell editions,
echoes in one round trip plus about 5 ms, and came back with identical bytes from 30 s link drops and from a clean client restart.
On 25 December 2026 it also survived its server being killed twice, because a small process of its own on the user's PC held the
connection, as the PTY host does for local terminals. Nothing more goes on the target.

**A limit that stays: a link fault of two minutes or more loses the terminal.** Faults of up to 60 s were survived, 90 s went either
way, and 120 s, 180 s and 330 s were lost, whatever the client-side setting. The window has to say so; see "The gate" below. Do not
repeat those runs.

**Longer sessions are on main already** (24 h requested by default). A standard user could request up to 24.8 days on the stock
endpoints, with no administrator and no new endpoint.

## How it was measured

Two throwaway Windows Server 2025 (build 26100, Server Core) VMs on one virtual bridge, client and target.
Client: PowerShell 7.7. Endpoints: `Microsoft.PowerShell` (5.1) and `PowerShell.7` (7.7). "Added RTT" comes from
a relay on the client (`Proxy.cs`), which also stalls or resets the link. Each latency figure is 60 keystrokes
(30 for the pipeline stream) in one run; these are single runs, not a distribution across machines. A real LAN
was not measured.

## Results

| # | Question | Result | Status |
|---|---|---|---|
| 1 | ConPTY inside `wsmprovhost`, session 0 | Works from 5.1 (administrator and standard user) and 7.7 (administrator). Compile 0.9-1.1 s, start 14-20 ms. Resize reached the program (100x30 to 132x43) | Measured, Server 2025 only |
| 1 | `PowerShell.7` endpoint as a standard user | Connection refused by the plugin. File permissions look right; cause not found | **Open** |
| 1 | Full-screen program (vim or similar) | Not run. `cmd` and `mode con` only | **Not tested** |
| 1 | Server 2019 / 2022 | `CreatePseudoConsole` is documented from Server 2019 / Windows 10 1809. Only a 2025 image exists | **Not tested** |
| 2 | Pipeline input arrives while the command runs | Yes, promptly. The delay people see is on output | Measured |
| 3 | 30 s stall; 30 s reset and refusal | Same process recovers by itself; received bytes identical to the remote ring; input works after | Measured |
| 3 | Clean disconnect, 60 s away, new client process | Reattached; bytes identical; input a-c before and d-f after, each applied once | Measured |
| 3 | Server killed, connection in a holder process | A new server attached at once, and again after 5 min 24 s with none; bytes identical, keys a-i once each, no holes | Measured, one run |
| 3 | Client killed, no holder | Server keeps the session "in use" for 2 to 3 minutes, then it is gone, with and without the lease | Measured, **failed** |
| 3 | 45 s and 60 s stall or cut | The same connection went on; bytes identical, input a-f applied once each | Measured, one run each |
| 3 | 90 s | The cut was survived, the stall was lost | Measured, one run each |
| 3 | 120 s and 180 s stall or cut | Lost | Measured, **failed** |
| 3 | 330 s stall or cut | The runspace went Broken during the fault and the session was gone from the target afterwards, with every client setting tried | Measured, **failed** |
| 4 | Echo latency, throughput | Tables below | Measured |
| 4 | Does Block stall the program while disconnected? | No, when a thread of ours reads the ConPTY into a ring: programs kept writing through 60 s and 47 min away | Measured |
| 5 | What ends it | Closing the runspace; the idle limit once disconnected; a message left unread for 4 minutes. Program, child and grandchild ended within a second of the shell | Measured |
| 5 | Reboot, sign-out, `Restart-Service WinRM` | | **Not tested** |
| 6 | Session length | Below | Defaults and requests measured; endpoint registration **not tested** |
| 7 | Constrained language, JEA, AppLocker/WDAC, Defender | Design only | **Not tested** (the image has real-time protection off) |
| 8 | SSH remoting | Design only | **Not tested** |
| 9 | Disconnected desktop session as the host | Design and documentation only | **Not tested** |

### Echo latency (keystroke to echoed byte, p50 / p95 ms)

| Output channel | Input | 5.1, no delay | 5.1, +20 ms RTT | 5.1, +80 ms RTT | 7.7, no delay |
|---|---|---|---|---|---|
| Pipeline stream | input pipeline | 506 / 539 | 528 / 540 | 586 / 600 | 508 / 518 |
| Long poll (a pipeline per read) | input pipeline | 6 / 16 | 50 / 83 | 214 / 225 | 5 / 19 |
| **Forwarded events** | input pipeline | 4 / 11 | 25 / 41 | 85 / 103 | 4 / 15 |
| **Forwarded events** | **a pipeline per write** | **7 / 23** | **27 / 36** | **88 / 95** | **6 / 15** |

A second remoting shell writing to a named pipe was no faster for input: 511 ms over the pipeline stream,
because the output side dominated.

**Why 500 ms.** PowerShell sends pipeline output to WinRM without `WSMAN_FLAG_RECEIVE_FLUSH`, and WinRM holds
small unflushed output for about half a second. Runspace-level messages are sent flushed. A forwarded engine
event (`Register-EngineEvent -Forward`, a supported feature) is one of those.

### Throughput (20 MB written in 64 KB blocks; about 1.7 s in a local ConPTY on the target)

| Channel | 4 KB records | 32 KB | 128 KB | 256 KB | 128 KB, +40 ms RTT |
|---|---|---|---|---|---|
| Events | 2.6 MB/s | 12.6 | 15.5 | 17.6 | 2.6 |
| Pipeline | 18.1 MB/s | 18.1 | 11.2 | 16.2 | 9.0 |

Bytes on the wire were about 0.3x the output for records of 32 KB and up. `Drop` against the default `Block` made no
visible difference while connected (15.3 and 15.5 MB/s by event). `cmd /c type` of the same file manages 0.5 MB/s
in a ConPTY with no remoting at all, so ordinary commands are limited by the console, not the link.
`MaxEnvelopeSizekb` was left at its default of 500 and not varied.

## Design

```
BeagleTerm daemon                                   target: wsmprovhost.exe (one WinRM shell)
 ManagedProcess                                      BtTerm table (static, owned by the process)
   PtyOutputPump + PtyScreen                           ConPTY -> reader thread -> ring, absolute offsets
   PsRemotePtyConnection : IPtyConnection              pump thread -> forwarded event "offset base64"
     ReaderStream  <---------- events ---------------
     WriterStream  ----------- Write(seq, bytes) --->  short pipeline, applied once per seq
                   ----------- Ack(offset) / lease ->  opens the window, keeps the pump sending
```

1. **The remoting process owns the terminal, not a pipeline.** Losing a pipeline loses nothing.
2. **Output carries its byte offset.** The client drops repeats, and on a hole asks for output again from its last good
   byte. If that byte has left the ring, a one-column resize and back should make ConPTY repaint: a resize
   produced a full repaint on build 26100. The daemon's `PtyScreen` then holds the truth again.
3. **Input carries a sequence number** and is retried until acknowledged. A repeated number is ignored (tested).
4. **The pump sends only to a client that is there.** It has a window of unacknowledged bytes and a 10 s lease
   renewed by acks. Without this, WinRM ended sessions 4 minutes after the disconnect, whatever idle limit had
   been granted, as soon as one message was left waiting. Sessions with nothing waiting were still alive and
   usable 47 minutes later.
5. **A dedicated runspace for terminals**, beside the one `PsRemoteChannel` runs the user's commands in. A runspace
   runs one pipeline at a time, so typing would otherwise wait for a running command. It costs a second shell
   (a second `wsmprovhost`) on the target and can serve all of that host's terminals.

### Rules for the client

- **Never leave a pipeline's input collection open.** Closing the runspace with one open throws inside the SDK's native
  callback and ends the whole process: here, the daemon and every terminal in it. Writes are therefore one
  short pipeline each, at a cost of about 2 ms.
- **Never throw from the event callback.** It breaks the runspace.
- After a 30 s reset, output stayed behind until the client next sent a command. A heartbeat (the lease renewal)
  should cover this; confirm in the retest.

### Where it fits

- `PsRemotePtyConnection : IPtyConnection` goes into the existing `ManagedProcess`, as `FeedConnection` does for a
  terminal with no local child. The screen, reattach, flow control and `term read` then work unchanged.
- `SessionManagerInstance.SpawnProcessAsync` refuses every remote session today; it would ask the channel.
  `PsRemoteTerminalPolicy` keeps its refusal for endpoints that cannot host a terminal.
- `PsRemoteLedger` also records the terminal runspace's instance id, terminal ids, last offset and last sequence.
- Hand-over on a live upgrade uses the clean-disconnect path, which is the one that is proven.

## Longer sessions

Defaults read on the VM (both editions' endpoints):

| Setting | Value | What it means |
|---|---|---|
| Endpoint `IdleTimeoutms` | 7,200,000 | A disconnected session survives 2 hours unless the client asks otherwise |
| Endpoint `MaxIdleTimeoutms` | 2,147,483,647 | The most a client may ask for: 24.8 days |
| `MaxShellsPerUser` | 2,147,483,647 (5.1); 25 (7.7) | |
| `MaxMemoryPerShellMB`, `MaxProcessesPerShell`, `MaxConcurrentUsers` | 2,147,483,647 | Effectively unlimited |
| Policy key `...\Policies\Microsoft\Windows\WinRM` | absent | A domain may set this; then its values win |

Measured as a **standard user** on the 5.1 endpoint: requests of 60 s, 24 h and 24.8 days were all granted as asked.
The 60 s session ended 61 s after its disconnect, although a program in it was busy. A *connected* session with a
60 s limit was still open after 130 s, so the limit counts only time disconnected. The longest survival actually
observed is 47 minutes; nobody has waited out 24 hours.

**Ask for a longer limit (recommended, no rights needed).** Set `WSManConnectionInfo.IdleTimeout`; in PowerShell:

```powershell
New-PSSession -ComputerName HOST -SessionOption (New-PSSessionOption -IdleTimeout 86400000)   # 24 hours
```

`PsRemoteConnector` requests 24 h by default since the spike began. It should be stated in the connection's details:
"This session survives a drop for 24 hours", from the value the server returned, never from the request.

**A dedicated endpoint (only when an administrator has lowered the maximum).** Administrator, on the target; not yet tested:

```powershell
Register-PSSessionConfiguration -Name BeagleTerm -NoServiceRestart -TransportOption (
  New-PSTransportOption -IdleTimeoutSec 86400 -MaxIdleTimeoutSec 604800 -OutputBufferingMode Block)
Restart-Service WinRM    # ends every remoting session on that machine
Unregister-PSSessionConfiguration -Name BeagleTerm    # undo
```

| | Request a longer limit | Dedicated endpoint | Change the machine's defaults |
|---|---|---|---|
| Rights | None | Administrator, once | Administrator |
| Reach | This session | Those allowed to use that endpoint | Everyone who uses remoting there |
| Risk | Idle sessions hold memory and the user's logon for longer | One more entry point to audit; needs its own permission list | Affects tools that rely on the old limits |

The setup screen shows the exact command and the WinRM restart warning before anything runs, and never runs it unasked.

## Security

- **No new way in.** It runs as the signed-in user, through the endpoint's own permission list.
- **Detect, explain, never evade.** Check `LanguageMode` first. If it is not `FullLanguage`, or `Add-Type` is refused, or
  antimalware blocks the script, stop and say which one, with an SSH session as the alternative. Do not retry in
  another form, rename, encode or split the code.
- **It will look unusual to defenders.** `wsmprovhost` compiles code that calls Win32, then starts a console program.
  Script block logging can record the full source. On 5.1 `Add-Type` is expected to run `csc.exe` with temporary files, so
  "nothing installed" must not be described as "nothing written to disk"; confirm on the VM.
- **A longer limit leaves more behind.** Until it expires, a forgotten session keeps its programs, and the user's
  credentials in that logon, alive. Show the host's sessions and offer to end them.
- Input and output never go to a log. The ring is in memory only.

## A disconnected desktop session as the host (question 9, untested)

The idea: PowerShell running the same script in the user's own desktop session, reached from a remoting session over a
named pipe. `BtTerm.Serve` contains a first version of the pipe: access for the user's SID only, remote clients refused,
and the first instance must be ours. The client should also check that the server process belongs to the same user.

From documentation only:

- An interactive-token scheduled task runs "only in an existing interactive session", and the user "must already be logged
  on" ([Task Scheduler](https://learn.microsoft.com/en-us/windows/win32/taskschd/principal-logontype)). So with nobody
  signed in, this option does not exist.
- The protocol specification says a session is logged off once its disconnect limit is reached
  ([MS-TSTS](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-tsts/dba750b8-cb35-4e88-9811-e2a1f8a10701)).
  On the VM `MaxDisconnectionTime`, `MaxIdleTime` and `MaxConnectionTime` read 0 with no policy set. The
  [policy text](https://admx.help/?Category=Windows_10_2016&Policy=Microsoft.Policies.TerminalServer::TS_SESSIONS_Disconnected_Timeout_2)
  (a third-party mirror) says such sessions are kept for an unlimited time.
- Windows client editions: I found community answers, not Microsoft documentation, for one interactive session at a
  time and for what happens to the local screen. Treat both as unconfirmed.

| | Longer WinRM limit | Desktop session host | Detached process |
|---|---|---|---|
| Rights | None (measured) | None expected; untested | Untested |
| Outlives WinRM's limit | No, 24.8 days at most | Expected | Unknown; children ended with the shell when it closed |
| Needs a signed-in user | No | Yes | No |
| Ended by | Limit, closing, reboot | Sign-out, reboot, session limits | Untested |
| What IT sees | A long-lived `wsmprovhost` | A scheduled task and a PowerShell process | A process with no session, the most suspicious |
| What is left exposed | The user's remoting logon | A signed-in desktop session and a pipe open to that user | A process nobody is watching |

With 24.8 days available for free, this looks like a later option for targets whose administrators cap WinRM, not part of
the first release.

## SSH remoting (question 8, untested)

PSRP over SSH has no disconnect, so a drop would end the terminal, and Linux needs a different host than ConPTY. The
ordinary SSH connection already gives a terminal there. Expected answer: not worth building. One test on each OS
should confirm it before it is closed.

## The gate

### 24 December 2026: no holder process

`drop.ps1` on a throwaway Server 2025 VM, Windows PowerShell 5.1 endpoint, administrator, client and server on one machine
through `Proxy.cs`, lease of 10 s. Three keys were typed and acknowledged before each fault.

| Case | What happened |
|---|---|
| `A-crash`: client killed, a new one tries every 10 s | Listed as `Disconnected/Busy`, and every connect was refused ("not in the Disconnected state, or is not available for connection"), from the first look 17 s after the kill until 118 s after it. At 128 s the session was no longer listed. |
| `G-crashQuiet`: client killed, no attempt for 215 s | The session was no longer listed at the first look. So the attempts in `A-crash` are not what ended it. |
| `E-stall330`: link stalls 20 s into the case, for 330 s | The runspace went `Broken` ("Processing data from remote server failed", `PSRemotingTransportException`) 91 s after the case's first key, so roughly 80 s into the stall (its start is not logged). The client did not get as far as trying again. |

An earlier run of the same cases is void: `lib.ps1` passed the relay's target address unquoted, so the relay connected to the wrong
address. That is fixed here.

### 25 December 2026: the holder process, and the client-side settings

`gate-vm.sh` on a throwaway Server 2025 VM, same endpoint, client and server on one machine, all cases side by side, one run each.

**Holder: passed.** `front.ps1` stands for the BeagleTerm server and was killed with `Process.Kill`. The holder's own link was not
disturbed in this case.

| Step | Result |
|---|---|
| First server killed, second started at once | Attached in 7 ms; keys d-f acknowledged on the first try |
| Second server killed, none for 5 min 24 s | The third attached in 201 ms; keys g-i acknowledged on the first try |
| Check at the end | Server and holder hold the same 71,381 bytes, identical to the target's; keys a-i once each; no gaps, no holes |

**Link faults of 330 s: failed in all nine cases.** The time is from the start of the fault to `Broken` on the client.

| Client-side setting | Stall | Cut |
|---|---|---|
| Defaults (`OperationTimeout` 180 s, `CancelTimeout` 60 s, `MaxConnectionRetryCount` 5) | 73 s | 245 s |
| `OperationTimeout` 1200 s | 72 s | not run |
| `MaxConnectionRetryCount` 50 | 69 s | 82 s |
| `CancelTimeout` 600 s | 79 s | not run |
| `IdleTimeout` 24 h | 81 s | not run |
| All four | 184 s | 123 s |

In each case the listing of the target's sessions, taken over 30 s after the link came back, was empty. So there was nothing left to reconnect to.
All four settings together broke later in the stall and earlier in the cut than the defaults. With one run each, that is not evidence
that any setting helps.

**Link faults of 45 to 180 s: up to 60 s is survived.** `steps.ps1` through `gate-vm.sh` on a throwaway Server 2025 VM, default
settings, ten cases side by side, one run each. The time is from the start of the fault to `Broken` on the client.

| Fault | Stall | Cut |
|---|---|---|
| 45 s | The same connection went on | The same connection went on |
| 60 s | The same connection went on | The same connection went on |
| 90 s | **Lost**, `Broken` after 82 s | The same connection went on |
| 120 s | **Lost**, `Broken` after 71 s | **Lost**, `Broken` after 80 s |
| 180 s | **Lost**, `Broken` after 105 s | **Lost**, `Broken` after 76 s |

In the five cases that went on, server and target hold the same bytes, keys a-f were applied once each, and there were no gaps or
holes. In the 90 s stall the target refused every connect after the link was back ("not in the Disconnected state, or is not
available for connection"), and about 2 min 40 s after the link was back the session was no longer listed. So a terminal is safe for
one minute; between 70 s and two minutes it depends on when the client gives up.

Both editions gave the capability check what it reads: Windows PowerShell 5.1 answers `BuildVersion` = `10.0.26100.1591` and no `OS`,
PowerShell 7 answers no `BuildVersion` and `OS` = `Microsoft Windows 10.0.26100`.

**Not established:** why WinRM ends the session, when during the fault it goes, and whether a clean disconnect started by the client as soon as output stops would save it. A clean disconnect needs a working link, so
it cannot be assumed.

### What the window has to say

"Expected" is what follows from the results so far and is not measured.

| What happens | Terminal | What the window says |
|---|---|---|
| Drop of up to 60 s | Comes back, nothing lost (measured) | "Connection interrupted. Reconnecting." |
| BeagleTerm restarted or upgraded | Comes back, nothing lost (measured, clean disconnect) | Nothing |
| BeagleTerm's server killed | Comes back with the holder, nothing lost (measured) | With the holder, nothing. Without it: "The terminal on HOST ended when BeagleTerm stopped unexpectedly." |
| Drop between 60 s and 120 s | May be lost: of two drops of 90 s one was (measured) | Say "Reconnecting" until the target answers; then what applies |
| Drop of 120 s or more | Lost (measured at 120, 180 and 330 s) | "The connection to HOST was away too long, and Windows ended the terminal there." Offer a new terminal in the same folder. |
| The holder killed, or the PC restarted | Lost (expected) | "The terminal on HOST ended when this PC restarted." Offer a new terminal in the same folder. |

## Work split

| PR | Content | Estimate |
|---|---|---|
| 1 | Idle limit: request it, show the granted value | On main |
| 2 | Remote host source, capability check, refusal reasons, tests on the VM | 3-4 days |
| 3 | `PsRemotePtyConnection`, the terminal runspace, spawn routing, input and resize | 4-5 days |
| 4 | Reconnect, ledger, daemon restart and live upgrade, with the drop tests automated | 4-6 days |
| 5 | UI: session length, optional endpoint setup, listing and ending sessions; docs | 3-4 days |

## Remaining tests, on one VM

`Proxy.cs` makes link drops over loopback, so a second machine is not needed.

1. ~~Killed client, 330 s stall, holder process, client-side settings~~: done, see "The gate".
2. A full-screen program with resize; the standard-user refusal on the 7.x endpoint.
3. Constrained language, JEA, an AppLocker or WDAC policy, Defender on; `Add-Type`'s files.
4. Register the dedicated endpoint; reboot and WinRM restart; lowered quotas.
5. SSH remoting to Windows and Linux.
6. Question 9, with an RDP client in a container on the runner.
