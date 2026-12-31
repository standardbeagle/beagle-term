---
id: terminal-modes
title: Terminal Modes
sidebar_label: Terminal Modes
sidebar_position: 1
---

# Terminal Modes

A BeagleTerm session runs commands in one of two ways: in the session's PowerShell runspace
(rich output), or in a pseudo-terminal (PTY) for programs that need a terminal.

## Rich output

Commands that run in the session's runspace return PowerShell objects. The daemon converts
them (`src/BeagleTerm.Services/Converters/`) and the window renders them instead of printing
columns of text.

- File listings, processes, services, network entries, code search results and database
  query results render as tables (`ObjectTable.svelte`).
- Git objects (`git status`, the DAG, blame, bisect, conflicts) also open a panel beside the
  terminal. See [Widgets](/features/widgets) and [Git Integration](/features/git-integration).

What the object table does today:

- Expand a directory row in place.
- Run a row action (for example Stop-Process on a process row, CD or Copy Path on a file
  row). Actions run on the session that produced the row.
- Watch a process list update live.
- Drop files onto a listing to upload them.

Click a column header to sort the object table; its toolbar filters, sorts and groups rows.
The grid widgets (`fileGrid`, `processGrid`, ...) also sort by column header; see
[Widgets](/features/widgets).

## PTY

Programs that need a terminal (`htop`, `vim`, `lazygit`, and so on) run in a PTY and render
in an xterm.js terminal. The PTY is created by the session server and survives the window
closing; reattaching paints the server's current screen rather than replaying output.

### Launching

```
/x htop            run one command in a PTY
/x                 open a shell in a PTY
/tile htop         open a command in its own desktop tab (survives reload)
```

A PTY block starts inline and can be expanded to full screen with the button on the block.

### Which commands use a PTY

You normally do not need `/x`. The session server decides per command
(`CommandAliasResolver.ResolveForPty`, `src/BeagleTerm.Core/PowerShell/`):

- Pipelines and multi-statement input stay in the runspace.
- PowerShell syntax and keywords stay in the runspace.
- A command that resolves (through aliases and thin wrapper functions) to a native
  application or external script runs in a PTY, unless it is a non-interactive shell
  invocation.
- A program named by a relative path (`./build.sh`, `..\tools\run.cmd`) runs in a PTY too. A `.ps1`
  stays in the runspace, and so does a path the host cannot start, so the session says what is wrong.
- A command `Get-Command` cannot find is sent to a PTY, where the host shell resolves it
  from its own PATH.
- Cmdlets and functions stay in the runspace.

The frontend asks the server; it does not keep its own list of TUI programs.

### Typing on a slow connection

When another computer usually takes 40 ms or more to answer, the window shows each letter you type
at the cursor at once, dimmer and underlined. The program's own answer then takes its place. If the
program shows something else, the letter goes away.

- Text a program hides, such as a password, is never shown. One exception: after `stty -echo` at the shell's own prompt the first letters
  show until the host has said that the shell left them out, since bash gives no sign of it before.
- An Enter, an arrow or another key that does something waits for the program, as before.
- In a full-screen program such as `vim`, and in a second `ssh` or a `tmux` inside the terminal,
  letters appear when the program shows them.

The rules are in [echo-prediction](../states/echo-prediction.md), the reasons and measurements in
[typing-latency](../design/typing-latency.md).

### Which shell and environment

A terminal opened without a command runs the default shell of the host it is on
(`ShellResolver.GetDefaultShell`):

- **Linux and WSL:** `$SHELL` when that file exists, otherwise bash, zsh or sh.
- **macOS:** zsh, otherwise bash or sh.
- **Windows:** PowerShell 7, otherwise Windows PowerShell or Command Prompt.

On Linux and macOS the session server also asks your shell, in the background, which variables
and aliases it has after its profile and rc files have run (`UserShellEnvironment`). So tools that are on
`PATH` only through `~/.bashrc` are found on an SSH or WSL host too. If the shell does not answer
in 10 seconds, the session starts without them and gets them once it has.

### When a folder is gone

- A command sent with a folder that cannot be entered is not run. The error names the folder.
- A terminal asked to start in a folder that is not there is refused.
- When the folder a console session is in is deleted, bash command lines are refused until you leave it with a plain `cd`,
  such as `cd ~`.

### Session commands

These are the slash commands that exist for PTY sessions (`BUILTIN_SLASH_COMMANDS` in
`src/BeagleTerm.Frontend/src/lib/utils/ai-commands.ts`, handled in `Terminal.svelte`):

| Command | Description |
|---------|-------------|
| `/x [command]` | Run a command, or a shell, in a PTY |
| `/tile [command]` | Open a command in its own desktop tab |

Terminals that already run are managed in the window, not by a typed command:

| To | Use |
|----|-----|
| Find a terminal, or bring it forward | Go to, or the sidebar |
| Take a terminal off its desktop and keep it running | the dock |
| Rename a terminal | its row in the sidebar |
| End a terminal | its row in the sidebar, or its card in the dock |

There are no `/pty` or `/exit` commands. A PTY ends when its process exits.

## Troubleshooting

### A TUI program does not start correctly

```
/x echo test
/x printenv TERM
```

If a program needs a specific terminal type, set it for that command:

```
/x env TERM=xterm-256color htop
```

### Slow PTY startup

The first connect to a remote host can include deploying and starting the session server.
Later connects reuse it.
