# Smart cd (zoxide)

In a BeagleTerm console, `cd` does what zoxide's `z` does when the words you type are not a directory:

```
cd agnt          # not a directory here: goes to ~/work/core/agnt and prints "→ ~/work/core/agnt"
cd personal      # from ~/work/core/dev-setup: goes to ~/work/personal, visited before or not
cd src           # src exists here: plain cd, exactly as before
z agnt           # the same lookup, by zoxide's name
zi agnt          # choose from a list (also: cd -i agnt)
cd ag<Tab>       # frecency matches first in the completion list, then the usual ones
```

It works the same in bash mode and PowerShell mode, on every host the console runs on (local, WSL, SSH),
because each host's own daemon answers it. A program's own shell in a terminal (bash, zsh, pwsh) keeps its own
`cd`: see *Limits*.

## What `cd <words>` means

The shell function passes only the words and the current directory. The daemon of the host decides
(`SessionServer/SmartCd/SmartCdResolver`):

1. **An existing path is never redirected.** One word that names a directory from here (relative, `~`,
   absolute) goes straight to the plain `cd`. In PowerShell options and history (`-LiteralPath`, `cd -`) go to
   the plain `cd` as well. The plain `cd` is whatever `cd` was before: ps-bash's `Invoke-BashCd` when ps-bash is
   loaded, otherwise `Set-Location`.
2. **A project named exactly that word.** The project registry (`ProjectRegistry`) knows every checkout of a
   project: the main tree and each worktree. If there is one checkout, or one you visit clearly more than the rest
   (at least twice the score), `cd` goes there. If several are near-equal, `cd` shows the picker and does not guess.
   An exact project name beats a fuzzy frecency match. The projects are every host's the window reaches (see
   *Other hosts*), each checkout scored by its own host's frecency. A project checked out only on other hosts comes
   after step 3, so `cd` does not leave this host while a folder above you has the name.
3. **A folder of that name above you.** For one plain word, each directory above the current one is looked at,
   nearest first, for a folder of that name (see *Folders above*).
4. **The best frecency match on this host**, as `z` would pick it.
5. **A project whose name or checkout path matches the words.** One match is gone to; several are offered.
6. **Another host's frecency match.** One clearly ahead is gone to; otherwise they are offered.
7. **Nothing matches:** the plain `cd` runs, so you get its own error and stay where you are.

`zi` and `cd -i` always offer everything that matched, best first, up to nine: this host's projects of that
name, then every folder of that name above you, then other hosts' projects of that name, then the rest.

### Folders above

From `~/work/core/dev-setup`, `cd personal` looks for `~/work/core/personal`, `~/work/personal`, `~/personal`, and so
on up to the root (`SmartCdFoldersAbove`). It does not need a visit or a project.

- **It goes before frecency**, even when a folder of exactly that name elsewhere is visited a lot. Where you are
  decides, not how often you were somewhere. `zi personal` lists both.
- **One exception:** a folder directly below the root (`/tmp`, `/bin`, `D:\data`) is above every directory. There the
  best frecency match goes first when its own name is the word (upper and lower case ignored), and so does another
  host's project of that name.
- **Upper and lower case:** the exact name first, at every level. If no level has it, the name ignoring case counts,
  but only when a single folder has it.
- **Hidden folders** are found only by their exact name.
- **Not looked for:** several words, and a word with a separator, a wildcard or a drive, or one starting with `-` or `~`.
- **It is bounded:** 32 levels, 5,000 entries of one directory, half a second in all. A slow or dead network folder on
  the way up costs that half second, and the lookup goes on without this step.
- It is part of the smart cd: with the setting `off`, or `zoxide` on a host without zoxide, nothing is looked up.

### How long it may take

A `cd` waits at most five seconds for its answer, and Tab two for the visited folders. Whether a visited folder or a
checkout still exists is asked of its disk, and a dead network mount can hold that question for minutes: the plain `cd`
then runs instead. At most four `cd`s are left waiting for such a disk, and four lookups for Tab and other hosts; until
one returns, the next of its kind are answered "nothing" at once. The folders above are counted the same way, apart for
`cd` and Tab. A folder above you is gone to without asking other
hosts, except one directly below the root.

## Other hosts

`cd agnt` typed on one host can land on another. For example, you are on a laptop and `agnt` is checked out at
`~/work/core/agnt` on a build machine. The daemon cannot reach other hosts' daemons, but the window can. So
the daemon hands its lookup to one window (`smartcd.forwardRequested {forwardId, words}`, through
`WindowRequests`).

1. The window asks every other host it holds a live bridge to (`smartcd.lookup`) at the same time, with a
   3-second budget. A host that is slow or refuses is left out.
2. Each host answers with its matching projects and the existing checkouts of each, with its own score for
   them, plus its frecency matches.
3. The window labels each answer with how its console reaches that host (connection key, kind, URI, label) and
   answers `smartcd.forwardResult`.
4. The asking daemon decides over its own records and those (`SmartCdResolver`).

When the winner is on another host, the shell function cannot go there itself. It writes a
`BeagleTerm.SmartCdJump` row instead. The page shows that row as one line, `→ devbox:/home/me/work/core/agnt`,
and hands the jump to the console that owns the process (`smart-cd-jumps.ts`):

- If the host is already one of the console's machines, the console targets it (`desktop:setConsoleTarget`).
- Otherwise the console adds it, through the saved connection for that key when there is one
  (`desktop:addMachineShell`). Adding it also targets it and connects it in the background.

The console then runs `cd <path>` there. If the machine is still connecting, the command waits for it, like any
command for a connecting machine. With no window, `cd` only uses this host's records.

## The database: zoxide when installed, else BeagleTerm's own

- **zoxide on the host's PATH:** BeagleTerm uses it as the database. It runs `zoxide query --list --score` to rank
  and `zoxide add` on every directory change. Your existing zoxide history then works in BeagleTerm, and what you
  do in BeagleTerm shows up in zoxide.
- **No zoxide:** the daemon keeps its own record, `smart-cd.json` in its data directory
  (`BeagleTermPaths.SmartCdPath`, per instance). It follows zoxide's algorithm:
  - A visit adds 1 to the directory's rank.
  - The score is the rank times 4 within the hour, times 2 within the day, divided by 2 within the week, and
    divided by 4 after that.
  - When the ranks add up past 10,000, every rank is scaled down and ranks under 1 are dropped.
  - The record is also capped at 1,000 entries and its file at 1 MB.
  - A directory that no longer exists is dropped when a query meets it.

BeagleTerm never installs zoxide. Settings shows the install command.

## Where visits come from

The daemon records a visit whenever a session's directory changes. It records two kinds:

- A console session's directory after each command (`SessionManagerInstance`).
- A terminal shell's own OSC 7 report of a directory on this host (`ManagedProcess`).

Visits are queued and written by one worker, never on the command path. If the queue is full, the oldest
visit is dropped. Home is not recorded, matching zoxide's default. zoxide is told by a second worker, so a slow one
keeps no visit out of BeagleTerm's own record.

A daemon that stops writes the queued visits first, within two seconds. So does one that hands its terminals to a newer
one (a live upgrade). It then stops writing the file (`FrecencyStore.Freeze`), because the newer daemon reads it next and
keeps it from then on. A directory visited in the moment between that save and the newer daemon taking over is not
recorded. If the upgrade fails, the old daemon writes again, with what it noted meanwhile (`Thaw`). The order
is a model: [smart-cd-record-handover](../states/smart-cd-record-handover.md).

## Tab completion

`sm.completions` for the first argument of `cd`, `z` or `zi` adds the frecency matches ahead of
TabExpansion2's answers (`SmartCdCompletions`). They are answered by the daemon, never from the runspace,
so they still appear while a command holds the runspace. A superseded completion's cancellation also stops
its zoxide process. After TabExpansion2's answers come the folders above whose name starts with the word
(`z per<Tab>` offers `~/work/personal`), hidden ones left out, under the same bounds. The completion list draws the frecency matches as a "frequent places" group.

## The picker

`zi` uses the console's own question card (`PromptForChoice` → `ConsolePrompt`). With more than three choices,
or with long labels, the card draws as a list: one directory per row with its source beside it. Up/Down move
between rows, a digit picks a row, and Esc cancels.

## Setting

Settings › Shell › Console › **Smart cd (zoxide)** (`settings.console.smartCd`):

- `on`: the default. Uses zoxide where it is installed and the built-in record elsewhere.
- `zoxide`: zoxide only, on hosts where it is installed.
- `off`: plain `cd`, and nothing is recorded.

Each host's daemon keeps the last setting it was sent in `smart-cd.json`, so one that restarts does not record for a user
who chose `off` before a window connects.

The setting is sent on `sm:connect`, so it reaches a host the next time a session connects to it.

## Limits

- A shell running in a terminal (`bash`, `zsh`, `pwsh`, an SSH login) has its own `cd`, which BeagleTerm does not
  change, and a `z` only if you set zoxide up in it. BeagleTerm records the directories such a shell reports (OSC 7),
  and nothing more.
- A runspace hosted out of process (`BEAGLE_PS_HOST`, off by default) records visits through the daemon,
  but `cd` lookups run as a plain `cd`.
- A PowerShell-remoting console (`psremote://`) moves on the remote computer. The local daemon does not record
  those visits.
