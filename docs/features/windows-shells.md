# Windows shells on a WSL host

A WSL distro can run Windows programs. When BeagleTerm is connected to one, on this computer
(`wsl://`) or on another over SSH (`workspace://`), it can open a Windows terminal on that computer:

| Command | Shell |
| --- | --- |
| `windows:pwsh` | PowerShell 7 |
| `windows:powershell` | Windows PowerShell 5.1 |
| `windows:cmd` | Command Prompt |
| `windows:ps-bash` | PowerShell 7 with the PsBash module loaded |

Windows needs no SSH server, WinRM or BeagleTerm install. The distro's session server owns the
terminal, so it survives closing the window and comes back on reattach like any other.

## Opening one

- **New session…** lists the shells of every connected WSL host with the Windows computer's name.
- In a session on that host: `/x windows:pwsh`, or `/tile windows:pwsh`.
- `beaglectl shells` lists them, `beaglectl op start -- windows:pwsh` starts one. MCP: `shells_list`,
  then `run_command`.
- On the phone: a project's Terminals tab, beside **New terminal here** (needs Full terminal).

The terminal is called `PowerShell 7 (Windows · COMPUTER)`, so it never reads as the distro's own pwsh.

## The folder

A folder on a Windows drive opens as that drive's path (`/mnt/c/src` is `C:\src`). Any other folder
opens as `\\wsl.localhost\<distro>\…`. Your Windows profile folder is used instead for cmd, which cannot
have such a path as its current folder, and for every shell when Windows cannot reach the distro's files
(seen when a scheduled task started WSL).

## When a shell is not offered

The picker and `beaglectl shells` give the reason and the fix:

| Reason | Meaning |
| --- | --- |
| `windows-interop-off` | WSL interop is off (`[interop]` in `/etc/wsl.conf`). |
| `windows-no-drive` | No Windows drive is mounted (`[automount]` in `/etc/wsl.conf`). |
| `windows-no-system` | Drives are mounted, but not the one Windows is on. |
| `windows-not-installed` | That shell is not installed in Windows. |
| `windows-no-ps-bash` | The PsBash module is not installed in Windows. |
| `windows-elevated` | WSL was started as administrator; see below. |
| `windows-identity-unknown` | Windows did not say which rights the shell would have. |
| `windows-blocked` | Windows refused to run a program, perhaps by policy. |
| `windows-no-answer` | Windows did not answer in time. |

Programs are found through the mounted drives and Windows' own variables, never through `PATH` or a
fixed `C:` (`appendWindowsPath=false` is common).

## Administrator rights

A Windows program started from WSL runs as whoever started the distro, with the same rights. If a
scheduled task "with highest privileges" started WSL, every Windows program opened from it is a full
administrator with no prompt. BeagleTerm checks the integrity level before every start and refuses
High or above. To get an ordinary shell, WSL has to be started without those rights.

## Policy and secrets

- BeagleTerm passes no `-ExecutionPolicy`. Execution policy, AppLocker, WDAC and Constrained Language
  Mode apply as they would to a shell you opened yourself.
- Under `RemoteSigned`, unsigned scripts under `\\wsl.localhost\…` do not run, because Windows treats
  that path as remote. Keep scripts you run from Windows on a Windows drive.
- A variable crosses from WSL to Windows only when `WSLENV` names it. The terminal's own token, stored
  secrets and everything BeagleTerm sets are taken out of that list, even if your `WSLENV` names them.

## PsBash

`windows:ps-bash` loads the PsBash module you installed in Windows (`Install-Module PsBash`), for that
shell only; your profile is not changed. The copy BeagleTerm carries inside the distro cannot be used:
its script files are unsigned and `RemoteSigned` refuses them from `\\wsl.localhost`. Windows
PowerShell 5.1 cannot load PsBash, which needs PowerShell 7.4.

## Limits

- An exit code arrives as its low 8 bits (300 reads as 44): WSL passes it on that way.
- Ending the terminal ends the shell and the console programs in it. A program started in a window of
  its own (`Start-Process`) keeps running, as in Windows Terminal.
- Ctrl+Break is not sent; Ctrl+C is.
- `beaglectl` does not run inside the Windows shell.
