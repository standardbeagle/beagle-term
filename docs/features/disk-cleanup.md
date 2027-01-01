# Old transcripts and temporary folders are cleaned up

Agents and test runs leave things on the disk: temporary folders of runs that were cut off, and Claude transcripts that are mostly the output of
tools. The session server of each Linux host (WSL and SSH hosts included) can clean both up. There is no script, timer or installer for it.

It is a host duty with a mode of its own, and it ships in **report**: it writes down what it would do, and changes nothing.

| Mode | What it does |
|---|---|
| `off` | It does not look. Nothing else happens either: the kept originals of trimmed transcripts stay until it is switched on again. |
| `report` | It looks every ten minutes and writes down each thing it would clean up. |
| `auto` | It cleans up what is due, at most *limit* files and folders in one pass (20 unless you change it). |

Change it in the Fleet panel under **Old transcripts and temporary folders**, for each connected host, or with `bctl cleanup setting auto --limit 50`.
The variable `BEAGLE_DISK_CLEANUP` in the server's environment fixes the mode, and the setting can then not be changed. Only the main server of a host
does it: one with an instance name of its own, or one a test started, says that it does not.

## Temporary folders

Each file and folder at the top of a temporary folder is one thing, and goes whole or not at all. In Claude Code's own temporary folder each
session's folder is one thing.

| It goes when | |
|---|---|
| its [lifetime record](lifetimes.md) says that it ends with a server that has ended | at once |
| it names a process in an owner file (`owner.json` or `owner`), and that process has ended | 10 minutes after the last change in it |
| nobody says whose it is | 12 hours after the last change in it, or 3 when the disk is 75 % full |

It stays when a process has it or something in it open, runs in it or has a file in it locked; when its owner runs; when its record, or another
record that needs it, says so; when a Claude session that runs uses it; when it is another user's; and when it is on the keep list. A cache in use
(`node-compile-cache`, `playwright-transform-cache-*`) stays, and the files in it that nobody wrote to for 20 hours go.

A folder that was removed can't be put back.

## Claude transcripts

A transcript is trimmed, never deleted. Tool output and pictures of more than 4 KB are replaced by a marker that says how much was there. What you
and Claude wrote, every call, every error, the reports of helpers and your answers stay, so the conversation can still be read and resumed.

It is trimmed when nobody wrote to it for 20 hours and at least 16 KB would go. It stays when its thread runs, has a chat or a terminal in any
window or one that can be brought back, when it goes on from a thread that has one, when a process has it open, and when it is on the keep list.
When it can't be told which threads are in use, no transcript is trimmed.

The original is kept, compressed, for 12 hours, and is then deleted. Until then it can be put back:

```
bctl cleanup undo <id, path or thread id>
```

or **Put back** in the Fleet panel. What was written to the transcript since comes along. One that was put back is not trimmed again. This is the
only thing that can be undone.

## Settings

`cleanup.kdl` in the server's data folder (`BeagleTerm.SessionServer --paths`) adds to what is built in. A change counts at the next look:

```kdl
folder "/var/tmp"                                // another temporary folder
folder "/srv/builds only=run-*"                  // only what has such a name
keep "/tmp/notes my notes"                       // a path, with what is in it, and why; * and ? stand for any characters
keep "0b0f6c1e-0000-4000-8000-000000000000 why"  // a Claude thread
cache "my-cache-*"                               // a cache in a temporary folder: goes by file
owner-file "lock.json"                           // another file that says which process a folder belongs to
transcripts "off"
transcript-idle-hours "20"
original-hours "12"
folder-idle-hours "12"
cache-idle-hours "20"
full-percent "75"                                // when the disk is this full,
full-idle-hours "3"                              // this stands for the two ages of temporary folders
```

A name it does not know is a mistake, since it may be a misspelt `keep`. A file with a mistake keeps what counted before; at a start nothing is
cleaned up until it is mended. A home folder or the top of the disk is refused.

An owner file holds JSON with `pid`, `startTicks` (the start of that process, in .NET's UTC ticks) and `machine`, or the lines `pid=` and `start=`
(in the kernel's clock ticks since the start of the computer).

## What it did, and why something stays

`bctl cleanup` shows what a pass would do and what was done; `bctl cleanup list <path>` says what is made of one thing and why. Agents have the MCP tool
`cleanup_list`. A pass now (`bctl cleanup run`), putting back and the setting are the user's and the operator's; a terminal is refused.

Each thing is written to `cleanups.json` before it is touched. One that was cut off, by a restart of the server or an error, is finished by the next
pass, or taken back when somebody uses it by then. Right before each step it is judged once more.

The Fleet panel's **Efficiency** shows the space that the connected hosts freed in the days it covers, without what the kept originals take up.

What can't be proven (`unproven`: files of another user, a folder that can't be read) stays. That is a gap in this duty and not a question for
you: it is put on the list for whatever reviews the state of your machines ([fleet-allocation](fleet-allocation.md), `unproven-leftover`).

**What it can't see:** files that another user's processes have open. A folder of yours that only root's process uses counts as unused when nothing in
it changes. Put such a folder on the keep list.

## Where

`src/BeagleTerm.SessionServer/Cleanup/`: `DiskCleanup` (the passes), `TemporaryFolders` and `TranscriptCleanup` (what may go), `TranscriptTrim` (what is cut
from a transcript), `OpenThreads` (which threads are in use), `CleanupLog` (the record), `CleanupRpcHandler` (`cleanup.*`). The mode and the passes
are `HostDuties/HostDuty`'s. The states: [disk-cleanup](../states/disk-cleanup.md).
