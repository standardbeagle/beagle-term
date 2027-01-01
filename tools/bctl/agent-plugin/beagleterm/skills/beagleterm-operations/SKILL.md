---
name: beagleterm-operations
description: Run long builds, test suites and servers in the BeagleTerm session server so they outlive you, with their results in the window's Checks panel (bctl op start|wait|get|cancel, run_command and operation_* MCP tools); read build/test/lint results as file:line diagnostics and failed tests instead of scraping output (bctl check, checks_get, check_report); wait for whatever happens next - an operation finishing, a terminal needing input, a message - with bctl events watch or events_watch instead of sleep-and-poll loops; keep your status and badges on the dock true - set, update and close your own status records (bctl activity status, activity_report); react when the session server is about to stop (bctl shutdown status). Use when starting work that takes minutes, when your terminal still shows working after you finished, waiting for or checking on a build, test run or server, summarizing test results, or when you would otherwise poll with sleep or tail a log.
---

# Operations and activity

## Instead of polling

Before: `npm test > out.log &` then `sleep 30; tail out.log` in a loop, and a pasted summary of the
failures. After: `run_command {command: ["npm", "test"]}`, then `events_watch {types:
["operation.finished"]}` (or `operation_wait`), then `checks_get {repo: "."}` for the failed tests
with file:line - the window's Checks panel shows the same results to the user meanwhile. Report the
verdict with `notice_post` (beagleterm-notices).

## Run something that outlives you

    bctl op start --cwd <dir> -- <cmd> [args]           # returns at once with an operation id
    bctl op start --cwd <dir> --wait -- <cmd> [args]    # waits and mirrors the command's exit code
    bctl op start --report-to self -- <cmd> [args]      # mail THIS terminal when it needs input or ends
    bctl op start --end-with-parent -- <cmd> [args]     # ended when this terminal exits, is killed or swept
    bctl op start --service -- <cmd> [args]             # never ends (watcher, feed, local server): a tman service
    bctl op start --rerun -- <cmd> [args]               # run again by itself if the session server stops meanwhile
    bctl op start --keep 'out/*.html' --remove cache -- <cmd> [args]   # files wanted with its result; what it leaves outside TMPDIR
    bctl op list [--running|--unrepaired]
    bctl op get <id>                                    # state, exit code, output tail
    bctl op wait <id> --timeout 300
    bctl op cancel <id>
    bctl op repaired <id>                               # its failure is repaired: remove the output kept of it

The command runs in the daemon, not under your shell: it keeps going when this process, the chat
or the window ends. Everything after `--` belongs to the command. `op wait` exits with the
command's exit code; 122 means cut off (below), 124 still running, 125 unknown id, 130 cancelled, 75 the session
server had no place for another program (the run is not affected; a wait asks again until its time is over). Every `op`
verb takes `--host wsl://… | ssh://…` like `term`.

**A command never runs again by itself.** When the session server stops while your operation runs, or an
update restarts it, the operation stays ended: state `cut-off`, no exit code, and a `note` that says how to start it
again. That is not a failed build or test, so do not report it as one. Check what it already did and whether it is safe
to run twice, then start it again yourself. With `--rerun` (MCP `rerun: true`) the server runs it again from the start.
Use that only for something meant to keep running (a watcher, a local server) or safe to run twice. Command lines
that push, publish, deploy or merge never repeat, even with `--rerun`; they are recognised by their text only, so never
ask it for a script that does such a thing under another name. State `pending`: not settled yet, keep waiting. `--once` says "never" out loud and wins over `--rerun`.
`bctl serve run` asks for a re-run by itself, for servers only.

**Its output.** Each operation has a temporary folder of its own (`TMPDIR`, `TEMP`, `TMP`), which goes when it ends. Write what nobody needs there.
`op get` shows under `job` how it ended and the files kept of it: what you named with `--keep`, and after a failure also its logs, test reports and
crash files. They stay until you say `op repaired`.

MCP: `run_command` starts one (`keep`, `remove`), then `operation_wait`, `operation_get`, `operation_cancel`, `operation_repaired`.

With `--report-to`, the parent gets mail from the child: `[op <id> exited <code>] <command>` with the last
lines of its screen, and, when the parent is you (or the window started it),
`[op <id> needs input] <name>: <what it asks>` once each time it starts waiting (15s apart at most).
Read it with `bctl msg recv`.

By default a command outlives you. `--end-with-parent` (MCP `end_with_parent: true`) is the opt-in:
the daemon ends the command when its parent ends, and that parent's own end-with-parent children
end too. The parent is `--report-to` when you give one, else your terminal. The spawn is refused
(`no-parent`, `unproven-parent`, `parent-gone`) when the daemon cannot prove the parent or the
parent is already gone. `op get` then shows `endedWithParent: "%3"`.

Where the host runs work under tman, an operation is a queued run booked at what tman measures for it. One that
never ends - a watcher, a status feed, a local server - takes `--service` (MCP `long_lived: true`): it is booked
as a service at a floor of nearly nothing instead of holding a core of the queue for as long as it lives. `bctl
serve run` does this for you, and a static server is recognised without it. Never put it on a build or a test:
BeagleTerm holds a service to 0.5 core / 512 MB, and one over that for 2 minutes, or one that exits on its own within minutes
having done a build's work, is reported to you and goes on the fleet's review list.

## Start a specialist from a template

An agent template is a named command line plus a role (a system prompt), kept as a `<name>.kdl`
file on the host that runs it. Give the name and a task; that host's daemon fills in the rest.

    bctl templates                                        # name, description, command (--json for all fields)
    bctl op start --template reviewer --name review "Review src/x.rs only. Read-only."
    bctl term split --template reviewer "Review src/x.rs only."   # a pane beside this terminal instead

The task reaches the agent as ONE argument, exactly as written: quotes, `$()` and newlines are not
interpreted, and nothing goes through a shell. Flags go before the task; a task that starts with
`--` goes after `--`. The new terminal is named `<prefix>-<n>` unless `--name` says otherwise, and
tagged `template:<name>` (so `events watch --select tag:template:reviewer` follows every reviewer).
A WSL/SSH host's templates are that host's files: `--host` picks whose. An unknown name fails with
the list command to run; a bad file is listed by `bctl templates` with the reason.

MCP: `templates_list`, then `run_command` or `terminal_split` with `template` and `task` (and
optionally `name`). Writing a template: docs/guides/agent-templates.md.

## Run something in Windows from a WSL host

A WSL host can open a Windows shell on its own computer: `windows:pwsh`, `windows:powershell`,
`windows:cmd`. The name is the command, anywhere a command goes; arguments follow it.

    bctl shells                                           # which it has, and why one is unavailable
    bctl op start --wait -- windows:pwsh -NoProfile -Command "Get-Service"

A Windows exit code comes back as its low 8 bits. A shell that would have administrator rights is
refused (`windows-elevated`): tell the user, never work around it. MCP: `shells_list`, then `run_command`.

`op cancel` refuses an operation whose terminal another client holds. When that is the user's
window, only the user can allow it: ask them, and if they agree repeat it with `--force user`, which
shows them an Allow / Deny question in the window (MCP: `force: "user"`). When it is another agent's
client the error names its id, and `--force <clientId>` overrides it — tell the user first.

## Build, test and lint results (checks)

BeagleTerm's daemon recognises builds, test runs and lints in its terminals (`dotnet build|test`,
`tman gate|test|vitest|check`, `cargo`, `go build|test|vet`, `pnpm|npm|yarn test|lint|build`, `vitest`,
`jest`, `eslint`, `tsc`, `svelte-check`, `pytest`, `ruff`, `mypy`, `make`) and keeps each outcome: state,
counts, diagnostics with file:line, failed tests by name. Read that instead of the screen:

    bctl check list --repo .                  # latest run per tool in this repository
    bctl check get <check-id> --json          # one run: every diagnostic and failed test
    bctl events watch --type check.finished   # wait for the next one to end

MCP: `checks_get` (`repo` or `id`). A run started with `op start` is recognised the same way.

When you ran something BeagleTerm cannot see (a CI job, a wrapper script), report it so the user's
Checks panel shows it; the daemon parses TRX, JUnit XML, vitest/jest JSON and eslint JSON itself:

    bctl check report --kind test --tool pytest --state failed --file report.xml
    bctl check report --kind lint --tool mylint --state passed --warnings 3

`testwalk` reports itself, one check per tier (`testwalk <tier>`), wherever it runs: read its result with
`bctl check list --repo .` and do not report it again.

MCP: `check_report`. `--state running` starts a run; report again with `--id` to finish it.

A tool that already knows its findings can pipe one JSON record - the `check_report` params, with
`diagnostics` (`severity` error|warning|info) and `failedTests` (or `failed_tests`) - and read the reply,
whose `id` finishes a running report. A missing `cwd` is the current directory; a refusal exits 1 and
names the field:

    mytool check --json | bctl check report --format beagle-json --file -
    echo '{"kind":"lint","tool":"mytool","state":"failed","diagnostics":[{"file":"a.go","line":3,"severity":"error","message":"bad"}]}' \
      | bctl check report --format beagle-json --file -

### A repository's own config (`.beagleterm/*.kdl`)

A repository can ship BeagleTerm config at its root in `.beagleterm/*.kdl`: `recognizer` entries,
plus `panel` and `notify` sections that are stored for later. The host's daemon reads the config.
**It applies only after the user presses Trust** on the notice it posts in the project's queue, and a
changed byte asks again. You cannot trust a config for the user. Check what the daemon read, and any
`file:line` errors, before you tell the user to trust it:

    bctl project config                       # this repository: files, trust, errors, recognizers
    bctl project config --repo ../kw --json
    bctl project config --ask-again           # forget an Ignore so the user is asked again

The same schema in `~/.beagleterm/config/*.kdl` is the user's own config and applies without a
question; trusted project config is tried first, then the user's, then the built-ins. A `recognizer`
maps an argv pattern (`match "kw" "check|verify"`, optionally with its own `kind=`) to a kind, a tool
and a parser: a built-in family, `json-lines` with a field map, or `exec <adapter>`, which reads the
run's output on stdin and prints one `beagle-json` check record (a failure is the run's
`adapterError`). The schema is in docs/features/project-config.md.

## Activity states

BeagleTerm shows each terminal as `needs-input` (blocked on the user), `working`, `idle` or
`exited`, in the dock, the tab and the OS. To see them:

    bctl activity list [--needs-input]
    bctl term wait <id> --until needs-input|working|idle|exited [--timeout <s>] [--after-change]

Each row of `bctl activity list` (and of the `process_list` MCP tool, as `why`) carries the daemon's
one-line answer to "is it stuck, and on what?" — `why.text`, e.g. `Working · 2 subagents running ·
last activity 40s ago`, `Waiting on you: permission prompt`, or `Quiet 12m · no tools running, no
busy processes, nothing queued, so it may be stuck`. Read it before deciding another agent is hung.

### Report it in-band: the Program Status Protocol (OSC 7501) — recommended

A program or script tells the terminal what it is doing by writing one escape sequence to its own
tty. It needs nothing installed and no daemon connection, so it works locally, in WSL and over SSH,
and any terminal that speaks the protocol shows it (others ignore it):

    bctl activity status working --app cargo --msg "Compiling 12 crates" --progress 40
    bctl activity status blocked --kind question --msg "Which branch should I rebase onto?"
    bctl activity status blocked --kind permission --app terraform --msg "Apply 3 to add?"
    bctl activity status done --app cargo --msg "Built in 41s"
    bctl activity status error --app cargo --msg "2 errors in src/main.rs"
    bctl activity status working --id test --title "Unit tests" --progress 70   # a child record
    bctl activity status clear --id test                                        # drop it

Or with no bctl at all (msg and title are base64 of one line of UTF-8):

    printf '\e]7501;state=%s:msg=%s\e\\' working "$(printf %s 'Syncing photos' | base64 | tr -d '\n')" > /dev/tty

States: `blocked` shows as needs-input (with its `kind`: permission, question, auth — it raises
attention like any needs-input), `working` as working (with `progress` 0-100, none = indeterminate),
`idle` as idle, `done`/`error` as idle with the result shown. Each report REPLACES its record, so
repeat `--app`/`--title` every time. Records with an `--id` (`build`, `build/test`) are separate
task lines on the dock card and inherit `app` from their parent; `clear` removes a record and every
record beneath it. `working`, `blocked` and `idle` go when the program exits or the shell shows its
next prompt; `done` and `error` stay, and a `done`/`error` record with an `--app` is listed as a run
on the Projects lens. A program that exits right after finishing should report `done` or `error`
just before it does. Records are on the `process.programStatus` event
(`bctl events watch --type process.programStatus`) and in `programStatus` on
`bctl activity list`. Full rules: docs/features/program-status.md.

### Your status is a promise: set it, keep it current, close it

The dock, the Inbox, the phone and `terminal_list` show what your records say until you change
them. A record you never close tells the user you are busy hours after you stopped, and a spinner
that never stops trains them to ignore yours.

- **Set** a record when you start work the user may look for: the root record for your main job,
  one `--id` child per parallel job (a background build, one deploy region). Give each an `--app`
  of your own (`--app deploy`, not your agent's name) and a `--title` that says in words what it is
  doing: `--title "Unit tests (3/5)"`, never the command line (`until grep -q END ...` is not a
  title).
- **Update** it when the step changes: title, `--msg`, `--progress`. Each report replaces the record
  whole, so repeat `--app` and `--title`. Work that runs for hours reports again at least every few
  hours: the daemon stops believing a `working` record nobody renewed for 12 hours.
- **Close** it when the work ends, however it ends:
  - finished: `done`, or `error` with what failed; the result stays as a line;
  - killed, cancelled or abandoned: `clear --id <id>`, in the same step as the kill;
  - in a script, close it on every path, an interrupt included:

        bctl activity status working --id sync --app photos --title "Syncing photos"
        trap 'bctl activity status clear --id sync; exit 130' INT TERM
        if rsync -a ~/Photos backup:/photos; then
          bctl activity status done --id sync --app photos --title "Photos synced"
        else
          bctl activity status error --id sync --app photos --title "Photo sync failed"
        fi

- **Say whether you wait on the user or on your own background work.** They look alike in a
  terminal, and the user cannot tell "my turn" from "still busy" unless you say:
  - Your turn is over and you need an answer: ask it as a question, `notice_post` with
    `question.options` and `wait_seconds`, or `interview_ask` (beagleterm-notices,
    beagleterm-interview). While it waits, the terminal shows needs-input. A question left only in
    your reply text, with background work still running, shows as "working in background", and the
    user does not know you are waiting for them.
  - Your turn is over and only background agents, shells or monitors run: do nothing. The Stop hook
    reports them and the terminal shows `working` with `phase: background` ("waiting on 1
    subagent"), which the Inbox lists as working in the background, not as busy. Do not report
    `working` yourself for that time.
  - A background job you reported on ends or is killed: close its record as above.

What the daemon cleans up by itself, so a record that outlives these is a bug to report, not
something to work around:

- the terminal's process exits, or its shell shows its next prompt: `working`, `blocked` and `idle`
  records go (`done` and `error` stay);
- the agent running under a shell quits: its `working`, `blocked` and `idle` records go;
- Claude Code opens a child record per background shell and subagent: when this plugin's Stop or
  SubagentStop hook reports a task ended, or no longer lists it, that task's `working` record goes;
- a `working` record nobody renewed for 12 hours expires. `blocked` never expires: a question the
  user has not answered keeps asking.

The older `OSC 1337;BeagleState=` / `BeagleStatus=` and `OSC 9;4` still work; the daemon maps them
onto the same records (they stop mapping once the program sends a real OSC 7501 report).

To report your own state from an agent hook over RPC instead (uses `BEAGLE_PROCESS_ID`, set in every
terminal; the newest of this and the program's OSC 7501 records wins):

    bctl activity report --state needs-input --evidence "Approve the migration?"
    bctl activity report --state working --status "running tests" --progress 40
    bctl activity report --state idle --notify "Tests passed" --notify-title "Build"

`--progress` takes 0-100, `clear` or `indeterminate`; `--notify` raises a desktop notification.

For Claude Code, this plugin's hooks are what decides the state, not the screen
(`bctl activity hook <event>`, reading the hook's JSON on stdin): `UserPromptSubmit`,
`PreToolUse` and `PostToolUse` say `working`, `Stop` says `idle`, a permission `Notification` says
`needs-input`, and `SessionStart` (a resume included) says `idle` until the next prompt. Each report
holds until the next one; the daemon log names the hook behind each change (`activity: <id> working
-> idle (hook:Stop)`). Other agents report with `bctl activity status` / `report`; the screen is
read only for a program that says nothing.

If you say nothing about your state, BeagleTerm may show a model's guess from your screen on your
dock card, marked "inferred". Your own report (`bctl activity status`, `activity report`, the
hooks) always replaces it, so the way to correct a wrong guess is to say what you are doing.

An agent whose turn is over while background agents, shells or monitors it started still run is
`working` with `phase: background` ("waiting on 2 subagents, 1 shell"), not idle: each of them will
wake it. This plugin's Stop and SubagentStop hooks report that work for Claude Code
(`bctl activity hook stop|subagent-stop`, reading the hook's JSON on stdin); `term wait --until
idle` therefore waits for the background work too.

### Status badges

A terminal can show up to four short `key=value` badges on its dock card and its desktop's row in
the rail (ellipsized, full text on hover), so a tool needs no status row of its own:

    bctl activity report --badge proxy=:3000 --badge-action proxy=open-proxy --badge errors=2
    bctl activity report --clear-badge errors          # remove one; --clear-badges removes all
    bctl events watch --select process:$BEAGLE_PROCESS_ID --type process.badgeClicked --json

A badge is your terminal's own: the daemon checks your terminal's token, so no other terminal can set
or clear it. It is cleaned and bounded: a key is a letter then letters, digits, `_ . -`, up to 24;
a value is up to 48 characters, without control characters or markup. Badges go when the terminal
exits. Setting a key again replaces the badge in place. Clears are applied before sets, so
`--clear-badges --badge a=1` replaces the whole set. A badge with `--badge-action key=<id>` is
clickable, and only the user's window can press it. Each click arrives as one `process.badgeClicked`
event about your terminal, with `data: {key, action, value}`. Wait for it with `events watch` as
above, or with the MCP tool `events_watch`. A badge never asks for attention. If you need the user,
report `--state needs-input`.

MCP: `activity_report` takes `state`, `evidence`, `status`, `badges` (`[{key, value, action?}]`),
`clear_badges` (keys) and `clear_all_badges`, about the terminal the MCP server runs in.

`bctl hooks install claude|codex|gemini [--project] [--dry-run]` merges ready-made hooks
into that CLI's settings so its state is reported automatically (it backs up the file first;
`hooks print` shows them).

## Events: wait for whatever happens next

Each daemon reports what happens on its host as events: `process.started`, `process.state`
(needs-input / working / idle), `process.turnEnded`, `process.notify`, `process.badgeClicked`, `process.exited`,
`message.received`, `message.typed` (a `--when-ready` typed message's outcome), `operation.finished`, `desktop.changed`, `pane.opened`, `pane.closed`,
`server.shutdownPending` / `server.shutdownCancelled` / `server.shutdownProceeding` (the session server is about to stop or be replaced: see
"Shutdown alerts" below), and `custom`. They are facts about terminals, never their output (use `term read` for a screen).

    bctl events watch --select pane:%3 --type process.exited --count 1 --timeout 600
    bctl events watch --type 'process.*' --json            # one JSON event per line, until Ctrl-C
    bctl events query --since 1h --type operation.finished
    bctl events emit build.done --payload '{"ok":true}'    # a custom event about your terminal

Selectors (any matches): `*`, `process:<id>`, `pane:%N`, `sm:<id>`, `desktop:<id>`, `tag:<tag>`. Types: an
exact type, a prefix such as `process.*`, or `*`. `watch --since <id>` resumes after an id you saw.
If the daemon no longer holds that id, or has restarted, it says so as a gap. `watch` exits 0 after
`--count` events and 124 on `--timeout`. All take `--host`. Terminal states are looked at about once a
second, so a state that comes and goes between two looks makes no `process.state` event.

Tags label terminals so a team can be watched as one. Set them with `bctl tag <id|%N|self>
team:refactor role:tester` (`--remove <tag>`, `--clear`; with no tags it prints the set), or with
`op start --tag <t>` (MCP: `run_command {tags}`). Every event about a tagged terminal carries its
tags, including its exit. A tag is a label, never a permission.

MCP: `events_watch` long-polls. It returns as soon as events arrive, or `timedOut` after
`wait_seconds`. Pass its `lastId` back as `since_id` and no event is missed between calls.
Read `gaps` to learn when one was. `events_emit` raises a custom event.

## Leftover processes: what you leave behind is cleaned up

When your session ends, the session server ends what you left running, with everything under it: servers and builds
as well as a `tail -F`. It knows your processes by your terminal and your agent's pid, waits two minutes (none when your
terminal itself ends), and asks nobody. What has a running agent or an open terminal in it is never touched.

- **Something that must outlive you** belongs in `bctl op start`, `bctl service` or a tman run, which own their processes while they run.
- **A job you detach** is left alone while it works. `setsid` always shows; `nohup` shows when bash or zsh runs it, but a
  Node program started by `nohup` inside an `sh` script does not, so use `setsid` there. It counts as over after 30 minutes without
  processor time and without an established connection; listening on a port alone does not count as work.
- **A detached job that waits longer than that** (a long `sleep`, a watcher) needs its end given when it starts:
  `BEAGLE_UNTIL=2027-01-05T18:00:00Z nohup ./watch.sh &`. It is left alone until then, and ended after it.
- **A follower nobody reads** (`tail -f`, `grep`, `cat` and the like, its parent gone, its output a pipe without a reader) is ended
  within half a minute, also while you run. One that writes to a file, or that a program still writes into, stays.
- **50 or more processes with one command line** in your terminal bring you a message from BeagleTerm: stop what starts them.

`bctl procs leftover` (MCP: `leftover_list`) shows what is left on this host and why, and what was ended;
`bctl procs leftover --reap` (MCP: `leftover_reap`) ends the clear ones now.

## Containers: started when you need them, stopped when nobody does

The session server may stop a container that nobody has used for a while (never remove it). Before you use one that is down, ask for it:
`bctl containers start <name>` (MCP: `container_start`) returns when its health check passes. A long run that needs one only now and then says so
with the label `container=<name>` on its tman run; that keeps it up, and starts it. When you make a container for a project, label it
`beagleterm.owner=<project>`, and `beagleterm.used-by=<repo>` when the repository's runs use it: without either nobody knows whom it is for.
`bctl containers` (MCP: `container_list`) says why each one stays up.

## Add-ons: something that starts with the session server

A program that should run whenever this host's session server runs - a status-bar feed (`bctl status set` in a loop),
a watcher - is an add-on, not an op you start by hand after every restart: `bctl addon add <name> -- <command> [args]`.
The server starts it once (a copy still running after a restart or live upgrade is kept, never doubled), as a tman
service booking where tman runs work, restarts it after a crash (5 s up to 5 min), and stops it after three crashes in
ten minutes with an Inbox notice. `bctl addon list` shows state and last error; `enable`, `disable`, `restart`,
`remove` do the rest; every one takes `--host`. What runs with the server is the user's to choose, so add, remove, enable
and disable ask them in the window, wait up to 10 minutes (stderr says so) and fail on anything but Allow: `user-declined`
(they said no: do not ask again), `user-no-answer` (nobody answered: ask them before you repeat it), `user-no-window`
(BeagleTerm is not open, nobody was asked) or `user-not-asked` (too many open questions: try later). Say why in your terminal first and add `--about "what it does"`. Never put a key on the command line;
name a stored one with `--secret NAME`. `bctl addon list --all` lists everything hooked up on the host.

## Services: a program of your work that should stay on

An agent that loops, a dev server or a worker that must come back after a crash, a server restart or a reboot is a service:

    bctl service add <name> [--restart always|on-failure|never] [--cwd <dir>] -- <command> [args]
    bctl service list                                   # state, rule, terminal, last error
    bctl service stop|start|restart|remove <name>

MCP: `service_add`, `service_list`, `service_control`. The server never runs two copies, waits longer before each restart,
and stops one that crashes three times in ten minutes, with one notice. `never` is one run each time it is started: use it
for what must not run twice. A stop stays a stop until someone starts it again, so never start one the user stopped
without asking. add, remove, stop and start ask the user, as for add-ons; restart does not. When something else already
restarts the program, declare it with `--outside` and run `bctl service attach <name>` in its terminal: BeagleTerm then
only shows it.

## Shutdown alerts: the session server is about to stop or be replaced

Replacing or stopping a session server (the window's Replace now, `tman stop-daemon`, `--stop-local`, a redeploy) ends
every terminal on that host - yours included. Before it does, the daemon warns everything under it and waits, up to a
deadline, for you to reach a stopping point. You hear it three ways, all from the daemon:

- **Your mailbox**, once: a message from `beagleterm` starting `[beagleterm shutdown]` with the reason and the deadline.
  Read it with `bctl msg recv` (MCP: `message_read`).
- **The event stream**: `server.shutdownPending` (reason, `deadline` as unix ms, `whenIdle`, and every terminal's state),
  then `server.shutdownCancelled` (carry on) or `server.shutdownProceeding` (it is going now). An `untilIdle` plan
  has no deadline: it waits until no terminal is working or waiting for input ("Replace when idle" in the window), so
  finish your current task normally, then go idle instead of starting long new work.
- **Status**, any time: `bctl shutdown status` (MCP: `shutdown_status`) says whether one is pending, how long is
  left, and which terminals are still `working`, waiting on the user (`needs-input`) or `idle`.

What to do when one is pending:

1. Stop starting long new work. Finish or park what you are doing.
2. Save what you would need to resume: commit or stash, write your notes and next steps to a file or a notice
   (`bctl notice post`), leave tests and servers in a known state.
3. Go idle (end your turn; do not leave a command running or a question open). The user may have chosen "when all
   idle", in which case the server proceeds the moment every terminal is idle or waiting on them - sooner than the
   deadline - so going idle promptly is what lets it go ahead.
4. You do not need to wait for the outcome. When the new server is up, BeagleTerm opens your terminal again by itself
   and resumes the conversation you had, if it knows which one that was. If you were working when the shutdown was announced it
   types a message telling you to continue - so park and go idle. If the shutdown is called off instead, a working agent
   is told to carry on the same way. Commands do not come back: a build or test the stop cut off stays ended, and you
   start it again if you still need it. `bctl op wait` (or `operation_wait`) reconnects across the replace and returns
   at once with state `cut-off` (exit 122). Only an operation started with `--rerun` runs again. That is a new run:
   `op get` / `operation_get` show `attempt`, `restartedFrom` and `note` ("restarted after server replace (attempt N)"),
   its old id still works, and a wait on the old id returns the new run's result.

    bctl shutdown status              # pending? why? seconds left? who is still working
    bctl events watch --type 'server.shutdown*' --count 1 --timeout 120

You cannot postpone, trigger or cancel it: `bctl shutdown announce|cancel` (MCP `shutdown_announce`,
`shutdown_cancel`) are the user's window and the operator's shell, and the daemon refuses them from a terminal.
Do not try to work around that. If the user asks you to announce one for them, tell them to run it from a shell that
is not a BeagleTerm terminal, or use the window.
