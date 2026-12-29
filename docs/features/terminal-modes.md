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
- A command `Get-Command` cannot find is sent to a PTY, where the host shell resolves it
  from its own PATH.
- Cmdlets and functions stay in the runspace.

The frontend asks the server; it does not keep its own list of TUI programs.

### Typing on a slow connection

When a program on another computer takes more than 40 ms to show what you type, the window shows
each letter at the cursor at once. The program's own answer then takes its place. If the program
shows something else, the letter goes away.

- Text a program hides, such as a password, is never shown.
- An Enter, an arrow or another key that does something waits for the program, as before.
- In a full-screen program such as `vim`, letters show at once only after the program itself has
  shown one you typed since the last Enter, arrow or other such key.

The rules are in [echo-prediction](../states/echo-prediction.md), the reasons and measurements in
[typing-latency](../design/typing-latency.md).

### Session commands

These are the slash commands that exist for PTY sessions (`BUILTIN_SLASH_COMMANDS` in
`src/BeagleTerm.Frontend/src/lib/utils/ai-commands.ts`, handled in `Terminal.svelte`):

| Command | Description |
|---------|-------------|
| `/x [command]` | Run a command, or a shell, in a PTY |
| `/tile [command]` | Open a command in its own desktop tab |
| `/sessions`, `/ls` | List PTY sessions |
| `/attach <id>` | Reattach to a session |
| `/detach` | Detach the current session |
| `/fg [id]` | Bring a backgrounded PTY tile forward and make it the foreground process; with no argument, the first backgrounded tile |
| `/bg` | Prints "PTY sessions are now inline. Use the collapse button to minimize a block." It does not background anything |
| `/kill <id>` | Kill a session |
| `/rename <name>` | Rename the current session |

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
