# How a job ends, and what becomes of its output

A **job** is an operation: a command the session server runs for a program (`bctl op start`, the MCP tool `run_command`). It can end in
eleven ways. For each there is a handler that uses what the job wrote or removes it, so that nothing is left for somebody to find weeks
later. Ordinary terminals are not jobs.

## The endings

| Ending | When | Kept |
| --- | --- | --- |
| `passed` | It ended well. | what it declared |
| `failed` | It ran, and its result is no good. | what it declared, and what helps to repair it |
| `crashed` | It ended by a crash of its own. | the same |
| `timed-out` | tman ended it at a time limit. | the same |
| `out-of-memory` | It was ended at its memory limit. | the same |
| `killed` | Somebody killed it, and nobody says who. | the same |
| `lost` | It went with its machine or session server, or nobody saw how it ended. | the same |
| `could-not-start` | Its program never ran. | the same |
| `disk-full` | It failed when less than 1 MB was free where it writes. | the same |
| `cancelled` | Somebody cancelled it. | nothing |
| `taken-back` | It made room for more urgent work, or its session server was replaced, and it runs again from the start. | nothing |

What helps to repair it: the end of its screen (`screen.txt`), and from its temporary folder the crash files, test reports (`*.trx`,
`junit*.xml`) and logs (`*.log`).

The list is `JobEnding`, the handlers are `JobHandlers`. An ending that is added without a handler does not build.

## Its temporary folder

Each job gets a folder of its own, and `TMPDIR`, `TEMP` and `TMP` name it. Its path is short, since .NET programs put sockets there. When the
job has ended the folder goes, with all that is not kept.

## What a job can say

```bash
bctl op start --keep 'out/*.html' --remove build-cache -- make report
```

- `--keep` names files wanted with the result: a path below the folder the command starts in, or below its temporary folder, with `*`
  and `?` in the last part only. What was there before the job started is not its output.
- `--remove` names what it writes outside its temporary folder and nobody needs after it. It must be below the folder the command starts in or
  the temporary folder, must not be there yet when the job starts, and no link may lead to it. No other job that has not ended may remove the same path.

A declaration that reaches further is refused, and nothing is started. At most 32 of each. MCP: `keep` and `remove` of `run_command`.

## The result

`bctl op get <id>` shows it under `job`: the ending, the folder with the kept files, and how many were too large. One result holds 10 MB at most:
crash files come first, then reports, then logs; a log that is too large keeps its end. After a restart the id still answers.

A result stays until somebody says that it is needed no more:

```bash
bctl op list --unrepaired     # what failed and still has its output
bctl op repaired <id>         # remove it
```

There are at most 200 results and 500 MB of them; the oldest make room.

## When something goes wrong

- **The session server goes.** Each job is on disk before its folder is made. The next server takes over a job that still runs, goes on with a
  handler that had begun, and begins the handler of a job that is gone.
- **A handler fails**, because a program still holds a file, for example. It is tried at once, after 5 seconds and after 30 more. Then it is our fault: a
  notice says what is left and why, `bctl op list --unrepaired` lists it, and `bctl op repaired <id>` tries once more.
- **A job put a link in the place of its temporary folder.** Only the link goes: what it leads to is not the job's.
- **Nobody can tell whether it still runs**, because its terminal does not answer. Nothing is removed until it is known to be gone.
- **The same command is started again at once.** The start waits up to a minute for the handler that still clears the same paths away.
- **A run that was cut off is run again.** Its output goes right before the next run starts. So it is gone too when that one's program turns out
  to be missing.
- **The disk is full.** What it does not take is left out and counted: the job's folder goes all the same.
- **A record is damaged.** One that does not add up, or that names a folder that was not made for the job, removes nothing.
- **The disk takes no record.** The job is not started.

What no handler covers is found by the [disk clean-up](disk-cleanup.md), by its age. Each such thing counts as a missing handler, and Fleet's **Efficiency** says how
many there were.

## Runs on other machines

A run that `tman` or `fleet-run` starts on a runner has no session server beside it, so those two do the same there: each run has a temporary
folder of its own that goes whichever way it ends, its log and test reports come back to the machine that asked, and the next `tman` command
there removes the folder of one whose supervisor was killed. Started as an operation, it is a job here too, and its ending is the one that `tman`
has on record.

## Where

`src/BeagleTerm.SessionServer/Jobs/`: `JobEnd` (how it ended), `JobEnding`, `JobHandlers`, `JobDeclaration`, `JobKeeper` (when each step is
done), `JobOutput` (the files), `JobStore` (one folder for each job in `jobs` in the data directory). The states: [job-life](../states/job-life.md).
