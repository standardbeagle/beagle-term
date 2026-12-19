---
name: beagleterm-widgets
description: Get structured data out of the BeagleTerm window instead of scraping text - run PowerShell in the window's session and receive typed objects as JSON, read variables, read the data behind a rendered widget (tables, git panels, file listings), read terminal status, open an HTTP request in the window's HTTP client panel or send one and get the response as JSON (beaglectl http, http_request), or open the problem-report form. Use when you need the objects behind what BeagleTerm draws, are about to parse a table or listing from screen text, want the user to see or edit an HTTP request instead of a curl line, or the user asks you to file a BeagleTerm bug report. To put your own table or chart in front of the user, see beagleterm-surfaces.
---

# Widgets, objects and reports

BeagleTerm's input bar runs PowerShell, and it draws command output as rich widgets: tables,
file listings, git status/log/diff panels and more. The objects behind them are available as JSON,
which is far more reliable than reading the rendered text. These talk to the running window
(the GUI control socket), so they need the window open.

To put your own data in the window as a live table, list or chart, publish it instead: `beaglectl widget
publish <name> --json -` or `widget_publish` (skill `beagleterm-surfaces`).

    beaglectl exec 'Get-ChildItem -File | Select-Object Name, Length'   # typed objects as JSON
    beaglectl var LASTEXITCODE                  # a PowerShell variable from the window's session
    beaglectl widget <id>                       # the data behind a widget the window drew
    beaglectl status                            # cwd, git branch/state, whether a command is running
    beaglectl list sessions|bg|jobs             # sessions, background executions, PowerShell jobs
    beaglectl report                            # open the problem-report form in the window

All take `--pretty` for indented JSON and `--session <id>` to pick a session other than the
active one.

MCP: `powershell_exec`, `powershell_var`, `widget_get`, `gui_status`.

## HTTP requests: beaglectl http

A `curl` or `wget` typed anywhere - the input bar, `beaglectl exec`, your own shell - always runs
the real program. To put a request in the window's HTTP client panel instead, or to send one and
get the response as JSON, use `beaglectl http`:

    beaglectl http -X POST https://api.example/x -H 'A: b' -d '{}'   # open the panel beside you, filled in, NOT sent
    beaglectl http curl -sS 'https://api.example/x' -H 'A: b'          # import a pasted curl command
    beaglectl http wget --header='A: b' https://api.example/x          # ... or a wget one
    beaglectl http --send https://api.example/x                        # send it from this host, open the panel with the response
    beaglectl http --send --json https://api.example/x                 # send it, print {request, response, exitCode}; opens nothing

The arguments are passed verbatim (no shell, no curl of your own involved) to this host's session
server, which parses them, sends from this host, and opens the panel beside your terminal - so it
works the same from a local, WSL or SSH terminal. beaglectl's own flags (`--send`, `--json`,
`--open`, `--desktop D`, `--env NAME`, `--host URI`) go first; put `--` before the request if it
starts with one of those names. With `--send` the exit status is curl's. Options the panel cannot
represent (`@file` data, `-T`, `--resolve`, several URLs) are refused with the reason. Put a stored
key in a header as `{{secret:NAME}}` and it is sent without you seeing it.

When the panel is saved with its desktop, or saved to a collection, typed credentials
(Authorization/Cookie/API-key headers, basic passwords, bearer tokens, API key values, a password
in the URL) are blanked and the panel asks the user to re-enter them; `{{secret:NAME}}` references
are kept.

MCP: `http_request` - `args` (curl's arguments as an array) or `url`/`method`/`headers`/`body`;
`send: true` returns the response and opens nothing unless `open: true`.

## Showing results to the user

Output that PowerShell can treat as objects renders as a widget: emit objects (for example
`... | ConvertFrom-Json` or `Select-Object`) in the input bar rather than formatted text. bash-style
pipelines such as `ls | Select-Object -First 3` keep their objects too. To put a page in front of
the user, use `beaglectl open --panel` (see the beagleterm-browser skill).
