---
title: Cross-platform bash
description: Type one line that starts in bash and finishes in PowerShell, on Windows, Linux, WSL, and SSH hosts, and know where PsBash stops.
---

You can type one line in BeagleTerm that starts as bash and finishes in PowerShell, even on Windows with no bash, WSL, or Git Bash installed. BeagleTerm's built-in **PsBash** isn't GNU bash: it translates bash lines using its own versions of `ls`, `grep`, `ps`, `awk`, `sed`, `find`, `wc`, `sort`, and similar commands.

PsBash runs in the **session server** (the background program that owns your sessions), so the same line works locally on Windows or Linux and on a WSL or SSH host opened with `/wsl` or `/workspace` (see [Remoting](../remoting/)). The examples below expect the shell to be `ps-bash`, which is the default; the first button on the **command bar** (the box where you type) shows your machine's name followed by the shell, such as `<machine> · ps-bash`, and `Ctrl+Alt+H` changes it if you see `pwsh`.

## Find the biggest files in a folder

![BeagleTerm bash line piping ls and grep into PowerShell Where-Object and Sort-Object, leaving three logs](film:bash-and-powershell)

To list only files over 1 KB in the current folder, run this in the command bar:

```bash
ls -la | Where-Object { $_.SizeBytes -gt 1kb -and $_.IsDirectory -eq $false }
```

You get a file table where you can click a heading to sort (see [Live output](../live-output/)). If no file in the current folder is over 1 KB, an empty result is expected.

BeagleTerm notices the `{ }` block after `Where-Object` and runs the line as PowerShell. `ls` in it is still PsBash's. Bash and PowerShell share one pipeline, so `ls -la` passes on structured objects and PowerShell reads `SizeBytes` as a number. Folders have a size too, and `ls -la` starts with a plain "total" line that is text, not a file; `$_.IsDirectory -eq $false` drops both.

Watch the property name: the table's heading says "size", but the property is `SizeBytes`. PowerShell's own `.Length` is empty on these items, so a filter on `.Length` finds nothing and gives no error.

Now chain `Sort-Object` and `Select-Object` to pull the three biggest files in the folder:

```bash
ls -la | Where-Object { $_.IsDirectory -eq $false } | Sort-Object SizeBytes -Descending | Select-Object -First 3
```

Items stay structured objects when you pipe a bash command into PowerShell object cmdlets (`*-Object`, `Format-*`, `ConvertTo-*`, `Export-*`, `Get-Member`). Text readers such as `Select-String` or `Out-File` get plain text instead.

## More lines to try

You can mix bash and PowerShell, or stay in bash, for processes, a JSON file, and a text search too. The first line returns the five processes with the highest CPU value, and the second keeps the process table filtered to `node`:

```bash
ps aux | Sort-Object CPU -Descending | Select-Object -First 5
ps aux | grep node
```

In a folder with a `package.json` file and a `src` directory, the first line reads the package's `version` field (for more than one field, see [Limits](#limits)) and the second prints a number for how many lines under `src` mention `TODO`:

```bash
cat package.json | ConvertFrom-Json | Select-Object version
grep -rn TODO src | wc -l
```

## Find a property's name

To see the property names and types for a bash command's output, pipe it into `Get-Member`:

```bash
ps aux | Get-Member -MemberType NoteProperty
```

For `ls -la`, keep only files first, because that "total" line would make `Get-Member` describe text first:

```bash
ls -la | Where-Object { $_.IsDirectory -eq $false } | Get-Member -MemberType NoteProperty
```

`ls -la | Select-Object -First 5` counts the "total" line too, and also the folders `.` and `..`.

Here are the property names for items from `ls -la` and `ps aux`:

| Command | Property names |
| --- | --- |
| `ls -la` | `Name`, `FullPath`, `IsDirectory`, `SizeBytes`, `Permissions`, `Owner`, `Group`, `LastModified` |
| `ps aux` | `PID`, `PPID`, `User`, `CPU`, `Memory`, `MemoryMB`, `RSS`, `Command`, `ProcessName` |

## How a line runs, and choosing a shell

In `ps-bash`, PsBash reads each line as bash and translates it to PowerShell; `&&`, `||`, pipes, redirects, `export`, here-strings, globs, and `for` loops all work on one line. BeagleTerm decides this for each line, so you don't have to: a line runs as PowerShell instead when bash can't read it, when it pipes into a PowerShell command with a `{ }` block, or when it assigns a variable the PowerShell way (`$x = Get-Process`). Other PowerShell expressions can still be read as bash and go wrong (see [Environment variables](#environment-variables)).

To run lines strictly as PowerShell without bash translation, click the shell button on the command bar or press `Ctrl+Alt+H`, then pick `pwsh`. The chooser lists two shells: `pwsh` ("PowerShell") and `ps-bash` ("bash syntax, run by PowerShell (PsBash)"). In `pwsh`, each line runs as PowerShell exactly as typed. Whichever shell you choose, BeagleTerm saves the choice for that **desktop**'s **console**. Each desktop works like a tab, one per job, and its console is the list of commands above the command bar (see [Desktops, panes and the command bar](../desktops-and-command-bar/)).

## Environment variables

To set an environment variable for a desktop's session and for programs it starts, use `export`:

```bash
export PORT=3000
```

Don't run `echo $env:PORT` as a bash line: because bash reads `$env` as a variable, it prints `:PORT` instead of `3000`. Both `echo $PORT` and `Write-Output $env:PORT` work as typed in `ps-bash`, with no shell change needed; both print `3000`, and so does a program the session starts such as `node -p process.env.PORT`.

## Startup file

When a session starts, BeagleTerm reads `~/.psbashrc` in bash syntax and keeps the aliases, functions, and exported variables defined there. It skips `~/.bashrc` on purpose, because a `.bashrc` can hold things PsBash doesn't run. An error in `~/.psbashrc` doesn't stop the session from starting.

On a WSL or SSH host, BeagleTerm reads that host's own `~/.psbashrc`. For hosts that don't have one, **Settings › Shell** sets a default: none, your local home `~/.psbashrc` file, or a path. A Windows home file isn't applied to a Linux host, nor the reverse. Any startup file can be at most 256 KB.

## Limits

PsBash covers a large part of bash, not all of it. Check the [PsBash known issues](https://dev.standardbeagle.com/ps-bash/reference/known-issues/) and test a script before relying on it (see also [Limitations](../../reference/limitations/)).

- **Comma lists in BeagleTerm 1.2.0 beta 3:** A list with a comma such as `Select-Object name, version` fails with `A positional parameter cannot be found that accepts argument 'version'`. It's fixed for the next release; until then, a line that also has a `{ }` block takes comma lists, and so does `pwsh`.
- **Variables in arithmetic in BeagleTerm 1.2.0 beta 3:** A variable inside bash arithmetic reads as `0`, so `x=5; echo $((x*2))` prints `0` instead of `10`. That's fixed for the next release; until then, use `/x bash` or PowerShell for arithmetic with variables.
- **Platform reporting:** On Windows, `uname` reports `MINGW64`; elsewhere, it reports the host's kernel.
- **Where bash is off:** In PowerShell's Constrained Language Mode (some company-managed Windows machines), bash is off, BeagleTerm says so, and lines run as PowerShell. In a PowerShell Remoting tab (a session on another machine opened through PowerShell Remoting), lines also run as PowerShell only.

## When you need real bash

When a script depends on GNU bash details, open the host's own bash in a separate terminal (bash must be installed on that host):

```text
/x bash
```

You don't need `/x` for full-screen programs such as `vim` or `htop`: typing them in the command bar opens a separate terminal for them automatically.
