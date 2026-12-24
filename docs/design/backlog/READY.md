# Entered and Ready to run

An item that has not started has one of two statuses:

- **Entered**: it was taken in. It does not start, however urgent it is.
- **Ready to run**: it can start at any time, in any order, beside every other ready or running item.

Only a ready item starts. "Being planned" and the reason an item is not ready are details of an entered item, not a
third status. The daemon decides both; every client shows what it says.

The states, their moves and what must always hold are the statewalk model
`tests/Statewalk/models/checked/backlog-ready.kdl`. Its four variants in `unprotected/` each leave one protection out and must fail.

## The plan

An item becomes ready through a plan (`WorkPlan`), kept with it on the host: what will change, the files and folders it
touches, what it relies on without changing, the commit it was checked against, how it is tested, what it needs from a machine, which items
must be on main first, and open questions. A plan with a path outside the repository, a wildcard, or more than the limits
allow is refused with a reason. Nothing is cut off.

## The rule

`BacklogReadiness.Weigh` answers for one item against all others. In this order, an item is not ready when:

| Reason | Meaning |
|---|---|
| `no-plan` | Nobody has written a plan yet |
| `question` | The plan has a question only the user can answer |
| `code-changed` | Main changed in the plan's area after the commit it was checked against |
| `keeps-changing` | The same, and an agent has looked again as often as it may for now |
| `needs-missing`, `waits-for` | An item it depends on is gone, or not on main yet |
| `unplanned-work` | An item without a plan works in the same repository, so nobody knows which files it needs |
| `overlaps` | A ready or running item, or one whose work is not on main yet, needs the same files |

An item holds its files from the moment it is ready until its work is on main or was given up. What its agent really
changes counts beside what the plan names. When two ready items turn out to overlap, the one that would start later goes back.

**Shared files.** Lock files and the changelog are changed by almost every piece of work. They are named per project with
how to merge them (`SharedFiles`). They neither make two items overlap nor a plan wrong.

**Without git** there is no main to compare with and no copy to work on, so the whole folder is one area and items run one
after the other.

## When main moves

The daemon reads the remote's main at most once a minute, and only while an item depends on it (`BacklogMain`). It
compares the changed paths with each plan's area. No match: the plan now counts as checked against the new commit. A match: the item is
Entered again at once, and an agent looks at the plan again. That is limited per item (three times in 24 hours, 30
minutes apart), and the count outlives a rewritten plan. What cannot be told counts as changed.

An item's work is on main when its last commit is, or when one of main's commits has every file it changed exactly as the
item left them (a squash merge). Work an agent does outside the folder it was given is not seen by this.

## The start

1. An item is chosen as before: priority, order, fairness between projects, room on the host.
2. Main is read for it, outside the lock.
3. Under the lock, in the step that marks it as starting, the rule is asked again. The item must be the one main was read
   for, with the same plan revision and commit. Otherwise it goes back to step 1.
4. Its agent works in a copy of exactly the commit the plan was checked against.

When main can't be read, the item waits and says so. A daemon that dies before the terminal opened leaves the item Entered;
the next one weighs it like any other.

## Who writes plans

The user's own `claude` writes them, reading a copy of the code with file-reading tools only (`BacklogPlanner.cs`), one at a time.
A client or an agent may also send a plan, and it goes through the same rule. Limits (`PlannerSettings`): none ahead of six ready
items, 20 in 24 hours, none while the AI account would run out before it refills. An urgent item is outside the first two limits.
"Plan now" is outside all of them.

## Items of an older build

Items in line become Entered when the daemon loads them; nothing is dropped or started. Running and ended items stay as they
are. An older daemon knows neither status and starts neither.

`BEAGLE_BACKLOG_PLANS=on` turns all of this on. It is off until the window shows it. Turned off again, entered and ready
items are in line as before.
