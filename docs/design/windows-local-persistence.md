# Windows: local sessions that persist, and a window that recovers by itself

Status: the matrix in §2 is measured on main (e12a1058, 2026-12-14). The plan in §4 to §8 waits for
the decisions in §9. The PRs in §8 marked **open** change no default and ask for nothing.

The target: **a developer on a company Windows laptop never loses work to BeagleTerm, and never has
to know what a session server is.** Local only. Remoting (Windows to Windows) has its own plan.

## 1. What runs on a Windows machine

| Process | What it holds | Started by | What ends it |
|---|---|---|---|
| The window (`BeagleTerm.exe`) | nothing that matters; it draws | the user | closing it |
| The session server (`dotnet exec BeagleTerm.SessionServer.dll --local`) | PowerShell sessions, `/acp` agents, the desktops, history | the window | a crash, an upgrade, sign-out |
| The PTY host (`BeagleTerm.PtyHost.exe`) | every terminal and every `/claude` chat, with its last 1 MB of output | the session server | a crash, sign-out |
| A runspace host (`… --ps-host`), off by default | one PowerShell session | the session server | a crash, ten minutes with no server, sign-out |

The split is right for this job: what changes often (the server) holds little, and what holds the
terminals changes almost never. Most of the gaps below come from what happens *between* them.

## 2. The recovery matrix

Each event was run on real Windows 11 against an isolated instance, with one of each kind of work up:
a terminal running a build, an idle shell, a full-screen program, a PowerShell tab with a variable and
a module, a second one running a command, a `/claude` chat, an `/acp` chat (both against the test
agents), and an editor with an unsaved draft. "Back" means usable in the window with nothing pressed.
Events marked **sim** were simulated; what that leaves out is below the table.

| Event | Terminals (build, idle shell, TUI) | PowerShell tab: state / running command | `/claude` | `/acp` | Draft, desktops | What the user is told |
|---|---|---|---|---|---|---|
| Window closed and reopened | running; back in about 3 s | kept / still running | running; back | running; back | back | nothing, correctly |
| Window killed (its process ended) | running throughout | kept / still running | running | running | back | the crash dialog offers Try again after a crash; nothing after a kill |
| Server killed or crashed | **ended by the next server** (they had survived) | lost / lost, **still shown "Running..."** | lost, **still shown "Ready"** | lost, **still shown "Ready"** | back | new server in 2 s; at 8 s each terminal says "session lost: the session daemon restarted", with Restart |
| Server crashing again and again (killed 6 times) | as above | as above | as above | as above | back | **nothing while it loops**: 6 servers started in 29 s, with no bound |
| Server hung (suspended 75 s) | programs kept running; nothing shown, no input | frozen | frozen | frozen | back | **nothing at all**. All of it came back when the server did |
| PTY host killed | lost; **the tiles disappear** | kept / still running | lost: "Exited (-1)" | running | back | **nothing about the terminals** |
| Upgrade | running; reconnect in about 2 s | lost / lost, **still shown "Running..."** | running | lost, **still shown "Ready"** | back | "Reconnecting to pwsh…" for a moment |
| Server stopped on purpose | ended | lost / lost, **still shown "Running..."** | lost, **still shown "Ready"** | lost, **still shown "Ready"** | back | new server in 2.6 s; the same "session lost" markers at 16 s |
| Sleep, hibernate, resume (**sim**) | running | kept / still running | running | running | back | nothing, correctly |
| Sign-out, reboot, forced update restart, power cut (**sim**) | lost; a marker with Restart. **The screen is gone** | new session with its history; state lost, the cut-off command marked | read-only conversation; "Start over" | read-only conversation; "Start over" | back; the editor adds "Session '…' is not registered. Retry" | "lost its session when the session daemon restarted" |
| Database locked by another program (**sim**, 40 s) | lost | lost | lost | lost | back once it was free | **no server could start for as long as it lasted** |
| Data folder not writable: full disk, policy (**sim**) | lost | lost | lost | lost | back once it was writable | **no server could start for as long as it lasted** |

Not measured yet, and so not in the table: **a damaged database** and **a killed runspace host**. Both
runs were set up and did not complete. What the code says: nothing handles a `desktops.db` that will not
open, so the server should fail at every start; a lost runspace host fails the running command and
reports `sm.runspaceLost` (live-upgrade.md §11.7).

What was read from the code rather than measured: the PowerShell state column for a closed window,
sleep and upgrade (the server that holds it was or was not the same process); and the window coming
back after its own process was killed (everything behind it was seen running throughout, but the test
setup could not start the window's process again).

What the simulated events do not show:

- **Sleep and hibernate**: every process of the stack was suspended for 90 s and resumed. The clock
  jump and a network that comes back late are not covered. Nothing local depends on either.
- **Sign-out and reboot**: every process was ended at once with no warning, which is what a forced
  update restart or a power cut does. Whether an ordinary sign-out gives the server a moment first is
  still to be measured on a throwaway VM; the design in §6 does not depend on the answer.
- **Full disk**: the data folder was made unwritable. A disk that fills mid-write is not covered;
  continuous writers already stop at 256 MB free (`DiskSpaceGuard`).
- **Low memory**: not run. Windows has no OOM killer; what it does is fail allocations, which ends
  the process that asked. The rows for a killed server and a killed PTY host are what that looks like.
- **Antivirus holding a file**: only the database case (a file locked by another process) was run.
  The copy steps already retry a refused rename for 10 s (`PtyHostRouting.MoveIntoPlace`).

### What the matrix says

1. **The terminals were alive and BeagleTerm ended them.** After a server crash every terminal was
   still running in the PTY host. The next server found them, could not tell what they were, and
   ended them.
2. **The window says things that are not true.** After a crash, and after a *live upgrade*, the open
   `/acp` chat says "Ready" with its agent gone, and the PowerShell tab says "Running..." for a command
   that will never finish. After a crash the `/claude` chat says "Ready" too. A page reload shows the
   truth; nothing else does.
3. **A lost PTY host is reported as if every program had quit.** The terminal tiles vanish from the
   desktop. Nothing says why.
4. **A server that hangs is never noticed.** Seventy-five seconds with every terminal and every
   command dead, and the window showed nothing at all.
5. **A server that keeps crashing is restarted for ever**, about every 4 s, silently.
6. **A graceful stop keeps a record of what it cut off; a crash and a reboot do not.** The shutdown
   ledger, which is what brings work back by itself, is written only when a stop is announced.
7. **Recovered terminals have no past.** A tombstone says "pwsh lost its session" and offers
   Restart. What was on the screen is gone.

## 3. Principles

- **Nothing is ended because we are unsure.** Work that cannot be identified is left or recorded,
  never killed by default.
- **Reopen a shell; never re-run a command by itself.** A shell opened again in the same folder does
  nothing. A command does. After a crash or a reboot the window offers, and the user presses.
- **Say what happened to the user's work, not to our processes.** "Your terminals kept running",
  never "the session daemon restarted".
- **The server owns the decisions.** The window reports what it shows, and draws the answer.
- **Never work around a control.** Where a policy stops us we detect it, say which one, and say
  what still works.

## 4. Recovering from a crash

### 4.1 Terminals survive a server crash (PR A, open)

The server leaves what its successor needs beside each terminal, in the PTY host's memory, while
nothing is wrong. The next server takes the terminals over through the live upgrade's own adoption.
Design: live-upgrade.md §10.7. A terminal that three servers in a row went down with is left out.

`/claude` chats survive the same way (PR E). Their state is their whole output, which can be longer
than the host's 1 MB, so the note names a position in the transcript file that is already on disk
instead of carrying it. An open chat attaches again by itself once the next server has it; what the
user was typing stays.

### 4.2 PowerShell sessions

Only a runspace host can make these survive. §5.

### 4.3 The window learns what was cut off (PR C, open)

When this computer's server is replaced, the window asks the new one about every open chat, process
and running command, instead of waiting for a page reload.

### 4.4 A server that hangs (PR F)

The window asks after 10 s of silence and again after that. After about 30 s it says "BeagleTerm's
background process isn't answering. Programs in your terminals are still running." with **Restart
it**. Restart ends that one process, never its tree, so the PTY host stays, and §4.1 brings the terminals back.
The button is the default because a hang looks the same as a machine that is swapping. Whether it
should also happen by itself is decision 4.

### 4.5 A server that keeps crashing (PR B, open)

Five losses in three minutes stop the automatic restart, and the window says so with **Start it
again**. It lifts by itself after ten minutes.

### 4.6 The PTY host is lost (PR D)

This one does cost the terminals. `process.exited` gains the reason, and each tile stays where it is as
"This terminal was lost: the process that runs terminals ended", with Reopen. One message for all of
them, not one each.

### 4.7 A database that cannot be opened (PR G)

A damaged `desktops.db` is moved aside (never deleted), the newest good copy is used, and the user is
told which desktops may be out of date. The server keeps one verified copy a day, for three days.
A locked one is waited for, then said: which file, and that another program is holding it.

## 5. Runspace hosts on by default?

**Recommendation: yes on Windows, after the work below, behind one release as opt-in.** It is the only
way a PowerShell tab's variables, modules and running command survive a crash or an upgrade, and
PowerShell is what these users live in.

What blocks it today, in order:

1. **An upgrade or a crash does not hand a runspace host on.** live-upgrade.md §11.6 is designed and not
   built. Without it a host just ends ten minutes later. (PR H, about 4 days)
2. **There is no warm spare**, so every new tab starts a process cold. Measured on Linux at about 1 s;
   on Windows the first host in a process took about 6.5 s in the server. (PR I, about 2 days)
3. **Memory.** About 150 MB per PowerShell tab, 40 MB of it private, measured on Linux. Windows has to
   be measured before the default changes. Decision 2.
4. **It is one more process that runs from the user's profile.** See §7.1.

A crashed server's runspace hosts are found again through the same kind of note as a terminal's:
the server writes each host's pipe and position beside the desktop's record.

## 6. After a reboot or a sign-in

Nothing survives a reboot. What can come back is a *record* of it, so the record has to be on disk
before anything goes wrong. No notice can be relied on: a forced update restart or a power cut gives none.

### 6.1 The record

Once a minute, and whenever a terminal opens or closes, the server writes what it would need to put the desktops
back: for each terminal its shell, its folder, its name and place; for each chat its conversation. The desktops and
chats are there already; the folder a shell has moved to since, and the screen, are not.

Built (part M) as `restart-record.json` in the server's data folder: `Shutdown/RestartRecord.cs`. It also names the program
a shell is running, and the start of the computer the server ran in, so the next server can prove a restart of
the computer, or say it cannot. A command keeps its arguments only where they are known to hold no secret, and is
otherwise kept as its program's name. Two servers on one folder take turns (`docs/states/restart-record-writers.md`). What an
announced stop or a live upgrade cut off stays the shutdown ledger's: where both name a terminal, the ledger answers
(`docs/states/restart-record.md`). A PowerShell tab's folder is not in it yet.

**The screen** (the last 500 lines) is new on disk, and a terminal's screen can hold anything that
was ever printed. It is encrypted with the user's Windows key (DPAPI, current user), bounded, kept
out of anything that syncs, and deleted when the terminal is closed. Decision 3.

Built (part N) as `Shutdown/RestartScreens.cs`: one file a terminal in `%LOCALAPPDATA%\beagle-term\screens`, under a key of
its own. On Linux that key is in memory only (`Shutdown/MemoryKeyProtector.cs`), so there the lines survive an update and not a
restart of the computer. Where the key has no protection nothing is saved, and there is no plain form. A stop or an update saves
the screens of the plain shells it ends once more, and the reopened shell names its last command without running it. The old file goes only once the
reopened terminal has one of its own (`docs/states/restart-screen.md`). Settings > Privacy turns it off, and so does the policy
value `SaveTerminalScreens`; both delete what was saved, and nothing else in the folder. Closing the terminal or dismissing a
lost one deletes its file at once; after a plain `exit` it can stay a few minutes. An older server neither deletes these files
nor honours the switch. The switch is one for all hosts: the window tells each connected host the choice and its age, and the
host keeps the newest (`docs/states/saved-screens-on-hosts.md`). A line with a credential is left out (`Shutdown/SavedLines.cs`). An uninstall leaves the files, encrypted, like all user data.

### 6.2 What reopens

| Work | After a reboot |
|---|---|
| A shell at its prompt | a new shell in the same folder, under the old screen, with a line between them: "Reopened after a restart at 03:12" |
| A shell with a program running in it | the same, and the line names the program: "`npm run dev` was running", with **Run again** |
| A terminal that was one command (`/tile npm test`) | the old screen and **Run again**. Never by itself |
| A PowerShell tab | a new session in the same folder with its history; a line says the variables are gone |
| A `/claude` or `/acp` chat | open on its conversation, resumed with no message sent. The agent waits for the user |
| An editor draft, the desktops | as today: back |

An announced server replacement follows the same rule: a command it cut off stays ended until the user
runs it again ([shutdown-alerts.md](../features/shutdown-alerts.md)). A command typed yesterday against a
database is not safe because it is not on a list of dangerous ones. The one exception is an operation
whose starter asked for a re-run (`bctl op start --rerun`).

Built (part O) in `Shutdown/LostWorkAnswer.cs`, the one place where a window is told about lost work. An orderly shutdown of the
computer also writes the ledger, so the ledger records the start of the computer it was written in and starts nothing but
conversations after another one; the restart record answers for the terminals. A shell whose folder is gone, or on a drive or
share that does not answer in 2 seconds, is not opened: its pane says why and offers **Reopen in…**. A command whose
arguments were withheld as a possible secret is named, without the button in a shell. After a sign-out Windows does not
say whether it also restarted, so the pane says "restarted or you signed out". Only the crash of the server keeps the plain Restart.

### 6.3 What starts by itself

Nothing that needs an administrator: no service, no scheduled task with elevation, no machine-wide key.

- **The restart that Windows itself offers.** `RegisterApplicationRestart` tells Windows how to start
  BeagleTerm again. Windows then reopens it after an update restart, and after a sign-in if
  the user has "Automatically save my restartable apps" on. It is the user's own Windows setting, it adds no startup
  entry, and only runs if BeagleTerm was open. **Done** (`WindowsRestart`), on by default (decision 1), for the installed app only: a named
  instance would come back as the ordinary one. After a crash our own dialog offers Try again instead, so there are never two windows.
- **Start at sign-in**, an ordinary per-user `Run` entry, in Settings and in Windows' own Startup Apps list. Opt-in.
  **Done** (`SignInStart`), for the installed app only. When Windows' own list or a Group Policy holds it back, Settings says which.

After an update restart both can start BeagleTerm. Each start says which of the two it is, and one window opens
(`WindowStart`). A window the user opens is never refused.

## 7. Corporate machines

Each of these is a requirement. "Today" was read from the code and, where marked, from a real install.

### 7.1 What runs, and from where

| File | Where it runs from today | Signed by the release |
|---|---|---|
| `BeagleTerm.exe`, `bctl.exe`, `beagle-web.exe`, `program-ask.exe`, `tmux-shim\tmux.exe` | the per-user install folder | yes (every packed `.exe` and `.dll`, when the signing secrets are set) |
| `Update.exe`, `Setup.exe` | the per-user install root | yes |
| `dotnet.exe` running `BeagleTerm.SessionServer.dll` | a copy per build in `%LOCALAPPDATA%\beagle-term\programs\server-images\<hash>\` | `dotnet.exe` by Microsoft; the DLLs as above |
| `BeagleTerm.PtyHost.exe`, its DLLs, `conpty.dll`, `OpenConsole.exe` | `…\programs\ptyhost\<hash>\` | checked file by file (`scripts/check-signatures.ps1`): a signed release with an unsigned program or script in it fails |
| `dotnet.exe` as a runspace host | `…\programs\pshost\<hash>\` | as above |
| The `tbl` module (`BeagleTerm.Tbl.dll`), loaded by PowerShell terminals | `…\programs\tbl\<hash>\` | as above |
| The ps-bash module (`.psd1`, `.psm1`, `.ps1xml`) | the install's `psbash` folder (a build without it unpacks to `%TEMP%\ps-bash`) | yes, with the package |
| BeagleTerm's own PowerShell functions | from inside the DLLs, as text | as their DLL |
| WebView2 | Microsoft's install | Microsoft |

- **AppLocker and App Control (WDAC).** Publisher rules follow a signed file wherever it is, so the copies
  are fine under them. Path rules are not: a company that allows `%LOCALAPPDATA%\Programs` does not
  allow `.config`. Scripts unpacked to `%TEMP%` are the classic thing to block. Plan: copies move under one
  folder beside the install, the module ships inside the install and signed, and the list above is
  published with a ready-made publisher rule (PR J, PR K).
- A blocked start is recognised (AppLocker, App Control and antivirus, by Windows' error number) and said where a
  missing program is said: the program, the kind of rule, what still works, whom to ask and where Windows recorded it
  (`WindowsBlock`, `ProgramBlockedException`). It is never retried from another place. **Done.** A PTY host
  that is blocked or does not start leaves new terminals inside the server, where an update or a crash ends them: a notice says so,
  with the cause, until a host is there again (`PtyHostTrouble`).

### 7.2 PowerShell under policy

- **Constrained Language Mode.** PowerShell sessions follow the computer's script policy. `PolicyRunspace` is the one place
  that opens a runspace: it asks Windows through PowerShell's own `SystemPolicy`, as `pwsh` does at its start, and applies
  PowerShell's own table. No answer from Windows counts as an enforced policy. A test fails on a runspace opened elsewhere.
  In limited mode the session is plain PowerShell: none of our functions are loaded (their names answer with the reason), nor
  is ps-bash, and the tab says so once, with the first command. We never ask for a different mode. PowerShell keeps the
  policy's answer for the life of a process, so a policy set later holds for sessions once BeagleTerm's server has restarted.
- **Execution policy.** BeagleTerm sets the process-scope policy to `Bypass` and children inherit it
  (`PowerShellHost`). Group Policy scopes win over the process scope, so a policy set by the company
  still applies. Under a company's `AllSigned` our signature alone is not enough: PowerShell also wants the signing
  certificate itself among the computer's trusted publishers, and ours changes every few days. What helps there is open;
  signing the module is for AppLocker and App Control publisher rules. A policy set with `Set-ExecutionPolicy` on the machine does **not**: we override it, and
  for every script the user then runs. That is broader than we need (our own signed module) and an auditor
  would call it evasion. Decision 5.
- **A refused script is explained.** After PowerShell's own message comes the rule, who set it (Group Policy, the account,
  the computer, the session), what still works and what to do; under Group Policy that is only "ask your administrator"
  (`PowerShellBlock`). The same for limited mode, antivirus, and a ps-bash module that PowerShell refuses to load, which
  used to count as loaded. **Done**, ahead of decision 5, so nothing is refused without a reason once the override goes.

### 7.3 Profiles and folders

- **Program copies: done.** About 100 MB per build, in `%LOCALAPPDATA%\beagle-term\programs`; the old ones in
  `%USERPROFILE%\.config\beagleterm` go once nothing runs from them. Not `%LOCALAPPDATA%\BeagleTerm`, as this plan first
  said: that is the installer's folder, and an uninstall deletes all of it.
- **Logs: done** (but for the PTY host's own small `ptyhost.log`, which stays beside its lock in the data folder). The window's debug logs and `server.log` are in `%LOCALAPPDATA%\beagle-term\logs`. The debug logs were in
  `%APPDATA%`, which a company may copy at every sign-in or keep on a network share, so every line could go over the network.
  Logs in the earlier folders still end by the same age rule.
- **Databases and transcripts stay in `%USERPROFILE%\.config\beagleterm`.** Decided by the user on 2026-12-24 (decision 6);
  don't propose the move again unless one of these reasons changes:
  - An ordinary profile is not copied anywhere, so the move gains nothing there.
  - A roaming profile copies this folder at every sign-in and sign-out. Moving it saves that, and stops saved connections
    and preferences from following the user to another PC.
  - With the policy "Delete cached copies of roaming profiles", `AppData\Local` is gone after every sign-out, and the
    desktops and history with it.

  A company that wants them elsewhere can set `data` (`BEAGLE_DATA_DIR`).
- OneDrive redirects Desktop, Documents and Pictures. We keep nothing there. The user's PowerShell profile
  lives in Documents; a profile that is slow or offline has to show as "loading your profile", not as a hang.
- A SQLite database on a network share is not safe. **Done:** when the data folder resolves to one (through a drive letter or a link
  too), a notice says so once and gives the steps to move it (`DataFolderPlace`). It is not moved for the user: on a computer that
  clears local folders at sign-out, the share is the only place that keeps it.

### 7.4 Network, antivirus, install

- **Proxies.** **Done** for updates (PR L, `SystemProxyHandler`). They go through the system's proxy. One that asks is offered the
  signed-in user's Windows sign-in, but only when a proxy variable, the typed-in address or the named setup script gives its address,
  the script only when it is fetched over https: Windows also takes a proxy from whatever network it is on, and that one (or one
  whoever runs the network wrote into an http script) gets nothing, and the message says what to change. Each failure says what stood in the way:
  the proxy, the server it refused, a certificate this computer does not trust and who signed it, or being offline.
- **Antivirus and EDR.** Every new build is new files that start processes and own consoles. Signing is
  what helps. The crash-loop message names security software because that is the usual cause.
- **No administrator rights** are needed for install, update or anything in this plan.

## 8. The PRs, in order

| | What | Effort | Needs a decision |
|---|---|---|---|
| **A** | Terminals survive a server crash | done, **open** | no |
| **B** | A server that keeps crashing is stopped and said so; Reconnect works locally | done, **open** | no |
| **C** | The window learns what a restart cut off (chats, running commands) | done, **open** | no |
| D | A lost PTY host is a loss, said once, with Reopen | 2 days | no |
| E | `/claude` chats survive a server crash (built, not yet run on Windows) | 3 days | no |
| F | A hung server is noticed, with Restart it | 2 days | 4 for automatic |
| **G** | A damaged or locked database: moved aside, daily good copy, said | done, **open** | no |
| H | Runspace hosts survive an upgrade and a crash | 4 days | no (still off) |
| I | Warm spare runspace host; Windows memory and start-up measured | 2 days | no (still off) |
| J | The file inventory as a test in the release (every file signed), and blocked starts explained | 2 days | no |
| K | Program copies and logs in `%LOCALAPPDATA%` (done; databases and transcripts stay, decision 6); the ps-bash module shipped signed in the install | 4 days | 6 |
| L | Proxy credentials for updates | 1 day | no |
| **M** | The restart record on disk: shells, folders, programs | done, **open** | no |
| N | Screens in the record, encrypted. Built; how ConPTY paints over them on Windows is not proved yet | 2 days | 3 |
| **O** | Reopen after a restart, with the lines in §6.2 (a PowerShell tab's folder is still to do) | done, **open** | 7, answered |
| P | Windows reopens BeagleTerm after an update restart; Start at sign-in in Settings | 1 day | 1 |
| Q | Execution policy: decision 5 (Constrained Language Mode is done: 7.2) | 2 days | 5 |
| R | Runspace hosts on by default on Windows | 1 day | 2 |

About 45 working days in all. A to D and F are the ones a user feels in the first week.

## 9. Decisions

1. **Should Windows reopen BeagleTerm by itself after an update restart?** *Recommended: yes, through Windows' own restart
   registration, with "Start at sign-in" as a separate opt-in.* It only happens if the window was open.
2. **PowerShell sessions in their own process by default, at about 150 MB a tab?** *Recommended: yes on Windows, after H and I, one
   release as opt-in first.* The memory buys variables and running commands that survive a crash.
3. **Save the last 500 lines of each terminal to disk so a reopened one shows its past?** *Recommended: yes,
   encrypted for the Windows user, with a switch in Settings and a policy an administrator can set to off.* **Answered: yes**, 24 December 2026, on by default.
4. **Restart a hung server by itself?** *Recommended: no. Show it after 30 s with a button.* PowerShell sessions
   in it are lost, and a machine short of memory looks the same.
5. **Stop overriding the machine's execution policy for the user's own scripts?** *Recommended: yes.* Keep
   `Bypass` to our own signed module. Someone on the Windows default will see their unsigned scripts
   refused in BeagleTerm as in any PowerShell window; the message has to say how to change it.
6. **Move BeagleTerm's files from `.config` to `%LOCALAPPDATA%` on Windows?** **Decided 2026-12-24: only the program copies and
   the logs. The databases and transcripts stay where they are.** This plan first recommended moving everything; 7.3 has the
   three reasons against it. `BEAGLE_DATA_DIR` keeps working.
7. **After a reboot, reopen shells by itself, or show the old desktop with a button per terminal?** *Recommended: reopen shells and resume
   chats without sending anything; ask for every command.* **Answered: yes**, 24 December 2026. A command is only shown, with
   Run again, a terminal that was one command included.
