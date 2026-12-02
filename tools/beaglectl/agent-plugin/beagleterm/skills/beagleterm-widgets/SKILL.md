---
name: beagleterm-widgets
description: Get structured data out of the BeagleTerm window instead of scraping text - run PowerShell in the window's session and receive typed objects as JSON, read variables, read the data behind a rendered widget (tables, git panels, file listings), read terminal status, or open the problem-report form. Use when you need the objects behind what BeagleTerm draws, or the user asks you to file a BeagleTerm bug report.
---

# Widgets, objects and reports

BeagleTerm's input bar runs PowerShell, and it draws command output as rich widgets: tables,
file listings, git status/log/diff panels and more. The objects behind them are available as JSON,
which is far more reliable than reading the rendered text. These talk to the running window
(the GUI control socket), so they need the window open.

    beaglectl exec 'Get-ChildItem -File | Select-Object Name, Length'   # typed objects as JSON
    beaglectl var LASTEXITCODE                  # a PowerShell variable from the window's session
    beaglectl widget <id>                       # the data behind a widget the window drew
    beaglectl status                            # cwd, git branch/state, whether a command is running
    beaglectl list sessions|bg|jobs             # sessions, background executions, PowerShell jobs
    beaglectl report                            # open the problem-report form in the window

All take `--pretty` for indented JSON and `--session <id>` to pick a session other than the
active one.

MCP: `powershell_exec`, `powershell_var`, `widget_get`, `gui_status`.

## curl and wget in the input bar

A standalone `curl …` or `wget … -O -` typed in the input bar (bash mode, the default) is sent by
the session's host itself and drawn as the HTTP client widget (`httpRequest`), not as curl's
text. `beaglectl exec 'curl -s https://api.example/x'` therefore returns ONE object whose
`properties.response` holds `status`, `headers` and `body`, and `beaglectl widget <id>` reads the
same object later. Any flag the panel does not implement (`-o`, `-w`, `@file` data, pipes,
`$VAR`…) runs the real program unchanged. To force the real program, write `command curl …` or
`curl.exe …`. Your own terminal's shell (bash, zsh) is never affected - this is only the
window's input bar.

## Showing results to the user

Output that PowerShell can treat as objects renders as a widget: emit objects (for example
`... | ConvertFrom-Json` or `Select-Object`) in the input bar rather than formatted text. bash-style
pipelines such as `ls | Select-Object -First 3` keep their objects too. To put a page in front of
the user, use `beaglectl open --panel` (see the beagleterm-browser skill).
