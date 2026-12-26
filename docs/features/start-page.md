# The start page

Until something has been run in a desktop, it shows the start page. The heading is "Your terminal is ready", or
"Start a terminal" on a desktop that has none. Below it the page lists what was found on this computer to start with. Nothing starts or connects until the person chooses it.

| Part | Where |
| --- | --- |
| What is found, in what order, and with what limits | `src/BeagleTerm.SessionServer/Capabilities/Start/` (`start.found`) |
| Forwarding to the page | `StartProxy`, `StartMessageHandler` (`start:found`) |
| The page | `StartPage.svelte`, its text in `utils/start-found.ts`, update tracking in `stores/start-look.svelte.ts` |
| Whether the first task has happened | `src/BeagleTerm.SessionServer/FirstTask/` (`firstTask.*`) |

## What is looked at

The session server reads files, the registry, and PATH. It does not start any distro, contact any host, or run any
profile or agent. Folders on another computer are left out before anything in them is opened: network shares and
mapped drives on PATH, as a PowerShell install folder, or in an SSH config's `Include`. An SSH config that is itself on
one is `failed`. Outside Windows, a mounted network folder cannot be told apart from a local one.

| Source | Read from | Row |
| --- | --- | --- |
| `powershell` | `pwsh` on PATH, the installer's registry keys, the Windows PowerShell key | a command line |
| `wsl` | `HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss`, without Docker Desktop's distros | `wsl://` |
| `ssh` | `~/.ssh/config`, in file order | `workspace://` |
| `agents` | agent program names on PATH | a command line |

WSL's registry key lists distros, not WSL itself. When there is no distro to work in, the reason is `no-distro`, also
when only Docker Desktop's are there. An SSH config is `nothing` only when it does not exist, and is read up to 1 MiB,
included files counted. Each PowerShell version is one row, even when it is installed twice.

Each source returns `found`, `nothing`, `failed`, or `timedOut`. The last two mean its contents are unknown, so the
page reports that instead of saying nothing was found. Each source is read on its own thread with a 5-second limit and
returns at most 50 rows.

## A look

Opening the page starts one *look* (a run). The first request starts the look and is answered right away. Each later
request includes its current revision and is answered when a newer one is ready. For the first 1.5 seconds, rows stay
in the order of the sources. After that, the look is *settled*: existing rows keep their places, and late rows are
added at the end. Retry reads one source again. If a read for that source is still running, retry joins it so a hanging
source never has two reads running at once.

The session server keeps the eight looks used last. A look that a page is waiting on is not dropped for another page's.
If a look is dropped, the page starts a new one and keeps its rows until the new ones have their places.

States: [start-found](../states/start-found.md), [start-looks](../states/start-looks.md).

## The page

The page appears in two places: above the command bar on a desktop whose own local terminal is connected and empty, and
on a desktop with no terminal. In the second case, the input at the bottom stands in for the command bar; the Down
arrow, its button, or typing opens the list of connections.

The command bar has keyboard focus from the start. Pressing Tab in an empty command bar moves focus to the rows. In the
rows, the arrow keys, Home, End, and 1 to 9 move selection, Enter starts the selected item, and Esc returns to the
command bar. Tab goes on from the rows through the Retry buttons to the command bar, and from there to what follows
it. After `clear`, the page stays hidden.

## The first task

The first task has happened once a command the person started has finished without an error, or a terminal they started
has ended, with any exit code. Output alone is not enough. Work started by an agent, a template, or a relay does not
count. The local session server remembers that fact and uses it to decide whether the usage-statistics question can be
shown (`firstTask.get` with `open`: the question was neither answered nor closed). It writes the fact to disk
(`first-task` in its data folder) only when the question is due, so a restart does not lose it. Nothing is written in a
build without usage statistics, where they are turned off, or after an answer. A session server on another host never
writes it.

Closing the card with its X is not an answer. Nothing is counted from then on, and the question does not come back, in
any window or after a restart. The choice stays available in Settings, where turning statistics on starts at zero.

The session server that ran the task tells only the window that started it (`firstTask.happened`), so other people on a
shared host are not told. That window records it with the session server on its own computer (`firstTask.note`), which
tells every window there (`firstTask.noted`). Until the session server has said that the question can be shown, it is
not shown.

States: [first-task-question](../states/first-task-question.md).

## In tests

`BEAGLE_E2E_START_FOLDER` names a folder that stands in for the computer. It holds `registry.json`, `ssh_config`,
`path/`, and `answers.json` (a delay in milliseconds or `"fail"` for each source). The installed app ignores this
variable.
