---
name: beagleterm-browser
description: Show the user a web page from any BeagleTerm host - a dev server, a preview build, docs, a login or OAuth flow - in their own browser or in a browser panel inside the BeagleTerm window, with a remote localhost port forwarded automatically, then drive that panel (snapshot, click, type, eval, console, network) or watch its console, errors, network and navigations as they happen. Use when you started a dev server or preview and want the user to see it, are about to print "open http://localhost:5173" or ask the user to copy a URL, need a sign-in page opened, or want to test or debug a page in the window's browser panel.
---

# Pages, the user's browser and browser panels

## Instead of printing

Before: "The dev server is up - open http://localhost:5173 in your browser." From a WSL or SSH host
that address does not even work on the user's machine.

After: `bctl open http://localhost:5173` (or `--panel` to put it beside your terminal and drive
it, MCP `ui {domain: "browser", cmd: "open", args: {url: "http://localhost:5173"}}`). The port is
forwarded and the page opens where the user reads. Then watch its console instead of asking the user
what it shows.

This is for live web apps and sites. A report or design page you wrote as an HTML file goes to the panel
with `notice_post {html_file}` (beagleterm-notices): never start a server for it.

## Start a project's dev server

`bctl serve` lists what the current folder (or an `.html` page) can be served with - its
package.json scripts with the package manager its lockfile implies, deno tasks, Procfile, Django,
FastAPI/Flask from pyproject.toml, .NET web, Rust web servers, Makefile dev/serve targets, a static
server - the same list the file explorers' Serve menu shows, with what already runs marked.
`bctl serve run dev` starts one in that folder as an operation, waits until it listens and
prints its `url`; then `bctl open --panel <url>`. One already running is not started twice.
From MCP: `serve_list {path}` and `serve_run {path, entry}` (absolute path; `host` for another
connected host) answer the same JSON.

## Open a page where the user is

    bctl open http://localhost:5173           # where the user's setting says (system browser by default)
    bctl open --system http://localhost:5173  # always the user's own browser, on the window's machine
    bctl open --panel http://localhost:5173   # always a browser panel inside the BeagleTerm window

Without a flag the page goes where Settings > General > "Open web pages in" points: "System
browser" (the default) or "BeagleTerm browser" (a panel). The same setting applies to `$BROWSER`
and to links the user clicks in the window. An OAuth sign-in page (an address carrying
`client_id` with `response_type` or `redirect_uri`) opens in the system browser whatever the
setting says: the user's logins and passkeys live there, and Google refuses sign-in in an embedded
browser. Use `--panel` when you mean to drive a page with `bctl browser`. A panel has an "Open in system browser" button that hands its current page
to the user's browser.

On a WSL or SSH host a `localhost` address is forwarded to the user's machine first, so a dev
server you just started on the remote host opens on their screen. Only `http` and `https`.

`--panel` opens the panel on your terminal's desktop and prints one JSON line about it:

    {"target":"panel","panelId":"browser-…","url":"http://localhost:61000/","originalUrl":"http://localhost:5173/",
     "reused":false,"forwarded":true,"desktopId":"…","title":"","notes":["Port 5173 on the host is forwarded to local port 61000."]}

`url` is what the panel actually loaded: on an SSH host whose port landed on another local port it
differs from `originalUrl`, so show the user `url`. The panel lands beside your terminal. Opening the
same site again from your terminal, or from another terminal in the same project, takes the panel you
opened before and reloads it (`"reused":true`) instead of stacking a second one — wherever the user
has moved it; `--new` always opens another. Without a terminal identity (run outside a BeagleTerm
terminal) the panel opens on the active desktop and `notes` says so. `--json` prints a result for the other targets too
(`{"target":"system","originalUrl":"…","delivered":1}`). When a dev server restarts on a new port,
point the panel you already have at it by id, forwarded the same way and answered with the same fields:

    bctl browser navigate --panel <panelId> http://localhost:5174/

`bctl open --help` lists all of this.

Linux-host terminals get `BROWSER` pointing at bctl, so `xdg-open`, a dev server's `--open`,
Python's `webbrowser` and CLI login flows already land where the user's setting says;
`bctl port forward 4000` holds this host's port 4000 at localhost:4000 on the window's machine while it runs, for a page something
else opens. `bctl open` forwards by itself; do not use both.

`bctl <url>` is the same as `bctl open <url>`. Do not tell the user to copy a URL from a remote host by hand.

## Drive a browser panel

Panels live in the running window, so these need the window open. They go through this host's
session server to the window, so they work from a WSL or SSH terminal too. Each verb acts on the
newest panel unless you add `--panel <id>`.

    bctl browser open https://example.com    # always a panel, whatever the setting; returns its id
    bctl browser open <url> --new            # another panel even if one already shows that site for you
    bctl browser list
    bctl browser snapshot                    # interactive elements, each with a ref
    bctl browser click <ref>
    bctl browser type "hello" --ref <ref> --submit
    bctl browser select <value> --ref <ref>
    bctl browser press Enter
    bctl browser wait_for --text "Signed in" --timeout 10    # seconds
    bctl browser text | html [--ref <ref>]
    bctl browser eval "document.title"
    bctl browser console --level error
    bctl browser network --limit 20
    bctl browser scroll --to bottom
    bctl browser navigate <url> | back | forward | reload | info | close
    bctl browser navigate --panel <id> <url> # point that panel at a new address (a restarted dev server)

Take a fresh `snapshot` after the page changes; refs from an old one go stale. Prefer refs to CSS
selectors.

A panel is a tile on its desktop like a terminal: the user can split it, move it to another desktop
and dock it, and `bctl desktop move|dock` take its panel id as they take a terminal's. Every
verb above keeps working wherever it is, docked included. To show it a particular way:

    bctl browser present --panel <id> modal   # a large overlay over the desktop; also tile | dock | front

## Watch a panel as it runs

`console` and `network` read what already happened. `browser watch` pushes what happens next, one JSON
line each: console messages, uncaught errors, requests and responses (method, URL, status, timing,
size), navigations and load states, and the panel closing.

    bctl browser watch --panel <id> --json                  # every line as JSON, until the panel closes
    bctl browser watch --types console,errors               # or network, nav; default all
    bctl browser watch --json --count 50 --timeout 60       # stop after 50 lines or 60 seconds
    bctl browser watch --bodies --json                      # add headers and text bodies (8 KB)

Every line has `type`, `seq` and `at`. Types: `start`, `console` (`level`, `text`, `repeat`), `error`
(`kind`, `message`, `source`, `stack`), `request` / `response` (`id` pairs them; `status`,
`durationMs`, `size`), `nav` (`kind`: load, push, replace, pop, hash, leave), `load` (`state`), `resync`
and `closed` (`reason`; the last line). A jump in `seq` is always followed by a `resync` line carrying
`lost` and where the page is now: you fell behind, or the page dropped events.

What crosses: never cookies, form values or URL credentials; credential parameters in URLs (an OAuth
`code`, `access_token` …) and bearer tokens or JWTs in text are replaced with `[redacted]`. Headers and
bodies only with `--bodies`, and even then `Authorization`, `Cookie`, API-key headers and password or
token fields in JSON and form bodies are redacted. A panel reports only while its desktop is showing.

## As MCP tools

The `beagleterm` MCP server exposes the panel verbs through its one `ui` tool, domain `browser`:

    ui {domain: "browser", cmd: "help"}                      # the verbs and their args
    ui {domain: "browser", cmd: "open", args: {url: "http://localhost:5173"}}
    ui {domain: "browser", cmd: "snapshot"}
    ui {domain: "browser", cmd: "click", args: {ref: "e7", panel: "<id>"}}

`args` are the CLI flags without `--`; `panel` picks a panel (omit for the newest).

`ui {domain: "browser", cmd: "watch"}` is the watch as a long-poll: the first call starts it and returns the `start` line;
each later call with the same `panel`, `types` and `bodies` returns every line since the last call,
waiting up to `wait_seconds` (default 30) when there is none.

    ui {domain: "browser", cmd: "watch", args: {panel: "<id>", types: ["console", "network"], wait_seconds: 30}}
