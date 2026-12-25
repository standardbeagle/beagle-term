# The start page

What a desktop shows while nothing has been run in it: that the terminal is ready, and what was found on this
computer to start with. Nothing is started or connected until the person chooses it.

| Part | Where |
| --- | --- |
| What is found, in what order, with which limits | `src/BeagleTerm.SessionServer/Capabilities/Start/` (`start.found`) |
| Forwarding to the page | `StartProxy`, `StartMessageHandler` (`start:found`) |
| The page | `StartPage.svelte`, its words in `utils/start-found.ts`, its following in `stores/start-look.svelte.ts` |
| Whether the first task has happened | `src/BeagleTerm.SessionServer/FirstTask/` (`firstTask.*`) |

## What is looked at

The session server reads files, the registry and PATH. It starts no distro, contacts no host, runs no profile and no
agent.

| Source | Read from | Row |
| --- | --- | --- |
| `powershell` | `pwsh` on PATH, the installer's registry keys, the Windows PowerShell key | a command line |
| `wsl` | `HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss`, without Docker Desktop's distros | `wsl://` |
| `ssh` | `~/.ssh/config`, in file order | `workspace://` |
| `agents` | the agent programs' names on PATH | a command line |

A source answers `found`, `nothing`, `failed` or `timedOut`. The last two mean its contents are not known, and the page
says so instead of saying that there is nothing. Each source is read on its own thread, for 5 seconds at most, and
gives at most 50 rows.

## A look

One page opening is one *look* (a run). The first request starts it and is answered at once; each next one names the
revision it has and is answered when there is a newer one. For the first 1.5 seconds the rows are kept in the order of
the sources. After that the look is *settled*: rows keep their places, and a late one joins at the end. Retry reads one
source again and joins a read that is still going on, so a source that hangs never has two.

States: [start-found](../states/start-found.md).

## The page

The page shows in two places: above the command bar of a desktop whose own local terminal is connected and empty, and
on a desktop with no terminal. In the second, the input at the bottom is a stand-in for the command bar; the down arrow
or its button opens the list of connections, and so does typing.

The command bar has the keyboard from the start. Tab in an empty bar goes to the rows; there the arrows, Home, End and
1 to 9 move, Enter starts, and Esc goes back. After `clear` the page stays away.

## The first task

The first task has happened when a command the person started has finished without an error, or a terminal they started
has ended, with any exit code. Output alone is not enough. Work an agent, a
template or a relay started does not count. The local session server keeps that fact (`first-task` in its data
folder) and decides from it whether the usage-statistics question may show (`firstTask.get` with `unanswered`). The
session server a task ran on tells only the window that started it (`firstTask.happened`), so the other people of a shared
host hear nothing. That window notes it with its own computer's session server (`firstTask.note`), which tells every
window there to ask again (`firstTask.noted`). While the session server cannot say,
nothing is asked.

States: [first-task-question](../states/first-task-question.md).

## In tests

`BEAGLE_E2E_START_FOLDER` names a folder that stands in for the computer: `registry.json`, `ssh_config`, `path/`, and
`answers.json` with a delay in milliseconds or `"fail"` for each source. The installed app ignores it.
