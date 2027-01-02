# Entered and Ready to run

An item that has not started has one of two statuses:

- **Entered**: it was taken in. It does not start, however urgent it is.
- **Ready to run**: it can start at any time, in any order, beside every other ready or running item.

Only a ready item starts. "Being planned" and the reason an item is not ready are details of an entered item, not a
third status. The daemon decides both; every client shows what it says.

The states, their moves and what must always hold are the statewalk model
`tests/Statewalk/models/checked/backlog-ready.kdl`. Its variants, in the same file, each leave one protection out and must fail.

## The plan

An item becomes ready through a plan (`WorkPlan`), kept with it on the host: what will change, the files and folders it
touches, what it relies on without changing, the commit it was checked against, how it is tested, what it needs from a machine, which items
must be on main first, how large it is and what is refactored first, and open questions. A plan with a path outside the repository, a wildcard, or more than the limits
allow is refused with a reason. Nothing is cut off.

Work that leaves the repository as it is, such as a report kept elsewhere, says so (`changesNothing`). It has no files, so it waits for nobody's,
nobody waits for it, and main never makes its plan wrong. An item it names in `dependsOn` it still waits for. An empty list of files without
that word is refused, since it may be a mistake. If its agent changes a file all the same, the item holds that file like any other
(statewalk model `tests/Statewalk/models/checked/backlog-changes-nothing.kdl`).

## Questions

What a plan asks is a question like any other: one round among the posts (`PostRound`, bound to the item), with a card per question, linked to its project
and item by `Post.Work`. It stands in the panel, in the Inbox, on the phone and under "Needs you", and is answered there through `post:answer`. The project
page shows the question and opens that round. It has no form and keeps no answer of its own.

- The planner, or an agent that sends a plan, gives a question as a text or with options, a recommendation and one line that says why
  (`WorkPlan.Choices`). The user can always write an answer of their own.
- `BacklogPlanQuestions` keeps the item and its round in line. The item decides whether it asks (`BacklogService.AsksUser`) and what was answered. The round
  is keyed by the item and the plan's revision, so a new plan asks in a round of its own.
- An answer is on disk with the item before anybody is told that it counts, and the item is planned again at once. The two are in different files, so
  the round is brought in line at every change of the item, at the start, after a live upgrade and at every look at the backlog.
- A new plan, a changed task, or an item that is held, removed or finished withdraws the round. A late answer to it is refused with the reason, and what
  was written stays in the card.
- Closing the panel means "not now": the round stays open.
- Only a window or a paired device answers. An agent cannot, nor can it take the question away by sending another plan.
- Questions of an older build get a round at the first start, with what is still unanswered in it.

The orders in which these can meet, and what must always hold, are the statewalk model
[`plan-round`](../../states/plan-round.md).

## The rule

`BacklogReadiness.Weigh` answers for one item against all others. In this order, an item is not ready when:

| Reason | Meaning |
|---|---|
| `no-plan` | Nobody has written a plan yet |
| `waits-for` | It has no plan yet, and the overview says that another item must be on main before it is planned |
| `held` | Somebody put it back; what the user put back, only the user lets go on |
| `planned-again` | A new plan was asked for and is not written yet |
| `question` | The plan has a question only the user can answer |
| `needs-missing`, `waits-for` | An item it depends on is gone or was given up; or it is not on main yet |
| `unplanned-work` | An item without a plan works in the same repository, so nobody knows which files it needs |
| `overlaps` | A ready or running item, one whose work is not on main yet, or one before it whose plan is looked at again, changes more than three of the same files, or one of the two may change any |
| `code-changed` | Nothing else is in the way, but main changed in the plan's area after the commit it was checked against, and an agent may look |

**Ended, not solved.** Its agent or the user can say so at any time from the moment it runs until its tracker is told that it is done: in the
window, or with `bctl backlog done ID --given-up` (`backlog.finish {landed: false}`). The word is kept on the item (`unsolved`) and wins over an
exit code of 0, so the task goes back to be done instead of being closed. It stops nothing: the terminal goes on, and the files are held
until the agent's turn is over. Saying that the work is on main takes it back, and so does a retry.

**Ended without closing.** Nobody said either, and no merged work shows it: the task is not done ([DESIGN.md §5.4](DESIGN.md#54-a-finished-session-closes-itself)).

An item holds its files from the moment it is ready until its work is on main or was given up. What its agent really
changes counts beside what the plan names. When two ready items turn out to overlap, the one that would start later goes back.

**A few common files hold nothing back.** Every agent has its own copy and merges through a pull request, so a common file costs a merge at worst, and
waiting costs far more. Items that change up to three of the same files (`BacklogReadiness.MaxCommonFiles`) go side by side. The later one's agent is told which files
those are, whose work changes them, and how to merge. It is a count, not a share of the plan: a share would hold back a small plan for its one file.
A folder that both name counts once, or as the files in it that are known to be common, so a plan names files where it can. A plan that names the whole repository, and work
whose changes git can't list, go beside nothing that changes a file.
What a plan only relies on holds nothing back either; when it changes on main, the plan is marked as below.

A ready item keeps its place over an entered one. The exception is an urgent item: ready items that overlap with it are Entered again,
in the same step, so that it can start. Other urgent items, one the user asked to start, and work that has begun keep their place.

**Shared files.** Lock files and the changelog are changed by almost every piece of work. They are named per project with
how to merge them (`SharedFiles`). They neither make two items overlap nor a plan wrong.
That holds at once for plans already marked: whoever asks what changed since a plan was checked gets it without the files shared by now
(`BacklogReadiness.ChangedSince`), so naming one lets the items go that waited only because of it.

`bctl backlog plans --project P` proposes documents to share: those that at least 14 of main's own commits changed in the last 7 days
(`SharedFileProposals`). It counts changes over time, not the share of commits, because a plan that names a document is out of date after its next
change. Only documents are proposed, and nothing is shared by itself. A list given with `--shared` replaces the project's own.

**A base branch.** Work starts from the repository's default branch and ends there, unless the item names another (`bctl backlog add --branch`) or its
project does (`bctl backlog plans --project P --branch B`); the item's own wins. Then that branch takes main's place in all of this page: it is planned from, plans are
compared with it, the worktree is made from it, and work has landed once it is there (`BacklogService.BaseBranchOf`). The plan records it, so for another branch
the whole plan is out of date. Once an item runs, its worktree's record says which it is, whatever the project says later. A branch that is not there is an error that names it: the default never
takes its place. A move to another host takes the branch along, the project's too. The upstream of a `cwd` checkout is never taken for it. When a plan can't be written, the reason names the branch and the commit that was read.

**Without git** there is no main to compare with and no copy to work on, so the whole folder is one area and items run one
after the other.

## When main moves

The daemon reads the remote's main at most once a minute, and only while an item depends on it (`BacklogMain`). It
compares the changed paths with each plan's area. No match: the plan now counts as checked against the new commit. A match: the item is
Entered again, and an agent looks at the plan again, but only when nothing else is in its way. That is limited
per item (three times in 24 hours, 30 minutes apart, the first plan included), and the count outlives a rewritten plan. What cannot be told counts as changed.

**What a look costs.** What git says about commits alone (where work left main, what differs between two commits) is asked once and kept
(`RepositoryGit.AboutCommitsAsync`); no failed answer is. Where the branches are is read once per repository for everyone who asks, and again when a file
behind its references changed (`RefsReading`); a look goes by the one that held when it began (`GitRefs`), and each item that may have landed begins anew. The folder of an agent at work is read at most every 30 seconds. That of one that
rests or has ended is read once, and then only when something was said of the item, its commit, branch or index moved, another terminal in the folder did something, or after ten
minutes, because nobody says that a person changed a file by hand (`FolderReading.Next`; model [backlog-folder-read](../../states/backlog-folder-read.md)). When only references of the
repository moved, what was read is compared with main again and git does not read the folder. A reading from before may say that an item holds more, and never that it holds less or is over: then, and
for a word, a landing and letting go of files, the folder is read. Where git cannot say what is in a folder, it is asked again after 30 seconds. Looks asked for during one, or within ten seconds of one, are one look (`WatchSoonAsync`). Its line in the server's log says who asked, and how many folders were read, of agents at rest, only compared, and left alone.

**No item waits for that limit.** While an agent may not look again, planning is turned off, the AI account is short, or a look gave no plan, the item is ready all the same: it starts on main
as it is then, and its agent is told which paths changed since the plan, to compare the two before it edits. Overlaps are still checked. While an item
waits for its look, or is looked at, items behind it that change more than three of its files wait for it: they would change them once more, and so on for ever. Where nobody
is going to look (no planner, or the project paused), it keeps nobody waiting. The statewalk model is
`tests/Statewalk/models/checked/backlog-moving-main.kdl`.

Known limit: an item that needs many files can be passed by smaller ones that share only some of them and start as these come free. Make it urgent, or
put the smaller ones back.

**What an item holds** is what its plan names and its open work, read anew at each look and never only added to: of the files its commits changed since they left
main, and of the files that are not committed, those that main never had since then exactly as they are (`BacklogMain.NeverOnMainAsync`). What is in the folder counts, not the index;
a file in conflict, and one of which git can't say it, is held. So what an open merge, a cherry-pick or a checkout brought from main holds nobody up, though the folder still has uncommitted
work and nothing takes it for landed. And a squash merge frees its files, also when
main has changed them again, and work that came in several merges has landed when the last one has. A file that git alone put together in a merge, such as in a trial of
several branches that have all landed, is nobody's open work, but what somebody wrote in a merge is; only whoever deletes branches still counts it. An item whose start
came to nothing is read in the same way as long as files are on record for it: a look may have met its folder while that was being made, when git can't say what
changed and all of the repository counts. `bctl backlog show` names the files an item
waits for, and whether the plan or the branch of each item brings them.

**Releasing files.** A started item keeps its plan. Its own agent, or the user in a window, can let go of files of it that the item will not change (any more):
`backlog.releaseFiles {id, paths}`, `bctl backlog release-files ID PATH…`, `backlog_release_files`. A path is one the plan names, or one inside a folder it names.
The daemon first reads anew what the item changed. It also reads what no other look does, since a release comes within a turn: branches the agent committed on and left again (from git's
record of its folder), branches named for the item, and its other worktrees with the files nobody committed there. A worktree that is nobody's and was made since the item started counts as its own here. It refuses all of the call when one of the paths has a change that
is not on main, or when git can't say. Otherwise it keeps the paths with the time (`releasedFiles`) and weighs the waiting items at once. The plan's word no longer holds
those paths; a change does, so a released file that the item changes later is held again from the next look, and one that already started beside it goes on. A file released
inside a planned folder is free for items that name that file, not for those that name the folder. The release ends with the start it was made in: a retry and a reopened item begin with the whole plan.

An item's work is on main when its last commit is, or when none of its files is open. An agent may also work on a branch it made itself, in another folder: every branch its
terminal was seen on when it took a prompt or ended a turn (`WorkSightings`) counts beside its own folder, for the files
it holds and for whether its work is on main. Not seen are files it never committed in such a folder, and a branch it never
stood on. A branch or folder that is gone counts with the last commit seen on it; when git has thrown that away, with the files on record. Someone else's branch it only visited counts too, so the item may wait too long; the user can say its work is done.
An item whose plan says that it changes nothing has nothing to land: it is over once its folder was looked at after its end and shows no change, commit or open file.
When git gives no answer, nothing is taken for landed. A commit made while main was read keeps the item waiting.

**An agent whose terminal stays open** holds nothing either once it rests and all its work is on main, for the files and for the items
that depend on it. Its session and its source's lease stay as they are, and one that never said how its turn ended gives up its place among the running ones too (DESIGN.md §5.2). It counts as resting when it said that its
turn is over and nothing is left (`BacklogSlotRule`), or after 15 minutes at its prompt when it did not say, with nothing known to run, to be scheduled
or to be asked. One that asked something, or only waits for something that is not work here (its slot is free), rests too: with no commit or file left off main it keeps nobody from
those files. It need not have a commit of its own, but then the items that depend on its work still wait while it asks or waits. Where only its screen says
that its turn is over it must have one: it may not have begun. The user can always say that it is done (`backlog.finish`, "It is on main"). Its own agent may say so
within its turn: that is kept, and carried out two minutes after the turn is over.

It holds its files again in the step that sees it go on: a new turn, something of its own that runs, a new commit or a changed file. Every start looks at
the agents again when it takes the item, and once more before its terminal opens. An item that was only ready is Entered again. One that had already
started is not stopped: both work, each in its own copy, so nothing is overwritten and the later one merges; nothing else starts there meanwhile. When the terminal
ends, git is asked again. Where the user had said that it is done, its folder is looked at once more, and their word stands if nothing was done since and
no file is left uncommitted.
An agent that stands at a prompt within a turn (a permission, a question) has not stopped: it holds its files until its slot is free and git shows nothing left, and nobody but itself can say that it is done.

Known limit: a daemon that takes over and can't read an open agent at once lets it hold its files again. What git shows frees them again after the
same rest; what the user had said must be said again. An older daemon that takes over counts an open agent whose work was on main as holding its files,
but as landed for the items that depend on it, also after it goes on.

"Retry" gives up what the earlier attempt left off main, so its files are free. Should that be merged after all, main has moved
like any other time. An item whose agent is at work can't be removed: nothing else says which files it is changing. When a
landed item is cleared, the plans that waited for it no longer name it. A plan may not wait for an unknown item, itself, or one that waits for it.

## The start

1. An item is chosen as before: priority, order, fairness between projects, room on the host.
2. Main is read for it, outside the lock.
3. Under the lock, in the step that marks it as starting, the rule is asked again. The item must be the one main was read
   for, with the same plan revision and commit. Otherwise it goes back to step 1.
4. Its agent works in a copy of exactly the commit the plan was checked against.

When main can't be read, the item waits and says so. A daemon that dies before the terminal opened leaves the item Entered;
the next one weighs it like any other.

## The overview

Before a plan is written, an agent looks over everything that waits for the same repository (`BacklogOverview`): titles, tasks and the paths of
what is planned or at work, and code only where these leave it unsure. For each item without a plan it says which others must be on main first, and
whether it should begin with a refactoring that serves several. That is kept on the item (`OverviewNote`). So an item is planned once, against
the code it will meet, and not before what it builds on is there.

- An agent looks when the next item to be planned has no note yet, over all items that have neither a plan nor a note. Items that came since the last look are
  covered together, and nothing is looked at while enough is planned.
- A note holds as long as its item's task is the one that was read, so the overview as a whole is never out of date. Items that land or go need no new look.
- It is a guess from descriptions. It only orders the planning; what a plan says it depends on is what counts for the start. An item does
  not wait for one that is gone, given up, held back or whose start failed, nor for one that waits for it.
- When a look gives no answer, the item is planned without. A lone item, an urgent one and one the user asked for go without a look.

The statewalk model is `tests/Statewalk/models/checked/backlog-overview.kdl`.

**Refactoring first.** A plan of size l or xl says what is refactored before the work and which items that serves, or in one sentence why nothing is
worth it; without that it is refused. The agent is told to land it first, as a pull request of its own that changes no behaviour. Several items that need the same
refactoring get it once: the overview gives it to the first of them, and names it as what the others need where they build on it.

Known limit: an item that needs another waits until all of that one's work is on main, not only its refactoring.

## Who writes plans

The user's own `claude` writes them, reading a copy of the code with file-reading tools only (`BacklogPlanner.cs`).
It runs restricted: the project's own settings, whose hooks would run commands, are ignored. A `claude` too old for that plans nothing and the item says so.

**When the Claude account would run out**, the user's `agy` writes them (`gemini-4-neon-high`, `AgyPlanWriter.cs`, kept to reading by `ReadOnlyAgy.cs`), unless its own
allowance would run out too. The turns, the tries and the time and size limits are the same. It is only ever the spare of the
Claude planner: a host without one plans nothing with agy.

- agy has no switch that keeps it to reading, so it is started in an empty folder of its own as an agent with one tool,
  `read_file`, whose permission rules name that folder and the copy of the code. Tried with 1.6.4 against a repository made to
  break out: it ran no command, wrote nothing, fetched nothing, and followed no link or `..` out. Hooks, MCP servers and
  instructions of the project were not used, and what the user's own agy settings allow did not count: with every read allowed
  there, it still read nothing outside. An older agy writes no plans, and neither does one on Windows, where this was not tried.
- A refused read ends agy's run with an empty answer (1.6.4), so it is told not to open a file the task names outside the project: what could be read of it is in its question. When it does so all the same, the item says that.
- It can't search, so it gets the list of the files, and is told to read at most 25. Without that budget it read until its time was up.
- A plan it wrote says so (`writtenBy`). The task and the files it reads go to Google, as with any agy session.

**Files the task names outside the project** (`PlanNamedFiles.cs`). The planner can open none of them, so the daemon reads them and gives their text
with the task, to either planner.

- Only paths in the item's own text count, `~/…` or absolute, and only documents (`.md`, `.txt`, `.rst`, `.adoc`, `.html`, `.diff`, `.patch`): a task can come
  from a tracker, and must not bring a key file to a model. A link is followed only to another document. Secrets the daemon holds are taken out;
  one it doesn't know, written in a document, is not noticed.
- At most 12 files, 48,000 characters of each and 120,000 in all. The planner is told what was cut or left out, and why.
- A file named after "read first", in the same sentence, must be there. When it is not, the plan fails with the path as its reason, before a planner is asked, so it costs no try
  and is looked at again five minutes later. Of any other missing file the planner is told; it names those it can't plan without (`missingFiles`), which fails
  the plan in the same way and counts as a try.
- A missing file is never a question for the user.

A client or an agent may also send a plan, and it goes through the same rule. What the user decided:

- Plans are written without being asked while the machine has spare room, and only for the next items of each project to start: two more than there are
  free places (`PlanTurn`). A plan written long before its start meets other code than it was written for. While no place is free, planned items that wait
  for others count too, but only beside one that is ready or being planned: a project with nothing that could start has its next item planned, so it is never passed for ever. An item whose plan is out of date is looked at wherever it is in line, because it keeps its files from others until then. There is no limit per day. Planning nobody asked for stops while the AI accounts of this host would all run out before one refills, even at the slower pace measured
  (`accounts.outlook`). A host that can't tell goes on.
- A second and third plan at the same time are written only where a capacity provider measures free room.
- Only a plan with an open question comes to the user, as described in [Questions](#questions). The answer goes to the planner, which plans the item again at once.
  Where a host has no planner, an agent may send the next plan (`backlog.setPlan`) once every question of the last one is answered. An answer counts for the plan that asked,
  not for a later one with the same words. A plan asks 20 questions at most.
- What the planner asked, whoever added the item may settle with a plan of their own, as long as the user has answered none of it (`BacklogItem.MayReplaceQuestion`):
  the terminal that added it, or for an item of a source or of a program outside a terminal, such a program. A question in a plan that was sent stays the user's,
  and so does any question on an item they added in the window, or on one of an older build, which did not record who added it.
- An urgent item is planned at once, ahead of everything and without waiting for room. It never starts without a plan.
- "Plan now" is outside every limit. Work can be added with it (`planNow` of `backlog.add`): an item that is held, or waits for a host, is planned when that is over.
- Who adds work can ask to be told (`notifyOnPlan`). When its planning ends, `BacklogPlanNotices` posts one notice in its project: planned, the plan has a
  question, or not planned and why. The notice is on disk before the item forgets that it owes one, and has the item's own key, so a restart between
  the two neither loses it nor gives it twice. An item that moves takes the wish along, and only the host that plans it tells.
- "Plan again" does the same for a ready item. It is Entered until the new plan is stored; when none comes, the old one counts again.
- "Back to entered" (`backlog.hold`) keeps an item from being ready, and from being planned, until the user lets it go on or has it
  planned. It never stops one that has begun.

## Behind an item that was put back

An item the user put back may never come, and neither may what depends on it. So nothing waits behind one without a word:

- Each item whose plan names it in `dependsOn` has its plan written once more (`BacklogService.IsPutBackNews`, which `PlanTurn` asks). The planner is told
  that the item may never come: do without it, plan only the part that does not need it, or keep the dependency and give the reason in the summary.
- Nobody asked for that plan, so it keeps to the limits of planning on its own: the setting, a pause, the AI account, the machine's room and how often one
  plan is looked at. Until then, and on a host without a planner, the item only says what it waits behind.
- It happens once for each time the item is put back. The item keeps which of these a planner was told of (`putBackTold`), so a kept dependency, a planner
  that gave no plan and a restart ask nobody again. A try that did not reach the planner told nobody and is made again, and a plan that this host's planner
  began before the item was put back is written once more. A plan from a client counts as told of what was put back when it came. A plan that asks
  the user something keeps its question; their answer has it written again anyway.
- Whatever keeps an item from being ready, its reason also names the put-back one it waits behind, however far up the chain
  (`BacklogReadiness.PutBackBefore`), and the put-back one says how many wait behind it. Clients that show something else of an item, such as its question, get
  the same sentence as `planning.waitsBehind`.
- Letting the item go on, or a plan without the dependency, ends the wait.

An item that is held for a move to another host, or came by one, is not put back. The statewalk model, driven against the service, is
[`backlog-put-back`](../../states/backlog-put-back.md).

One safeguard stays: the same item is not planned over and over (three times in 24 hours, 30 minutes apart). An item without any plan then says why
it is not ready; one with a plan goes on with that. A try that never reached the planner, or was cut short when the daemon stopped, doesn't count; one cut short by a hand-over to another daemon does. What each item's plans used (time, tokens, cost at list prices) is kept on it and shown.

A change of the task drops its plan. Each change of task, plan or answers counts up a revision; a plan names the one it began from,
so one written for the old task is never taken, and "Start now" never starts a plan the user has not seen.

## Items of an older build

Items in line become Entered when the daemon loads them; nothing is dropped or started. Running and ended items stay as they
are. An older daemon knows neither status and starts neither.

`plans "on"` in `backlog.kdl`, beside `backlog.db` on the host (`~/.config/beagleterm`), turns all of this on, at once
(`docs/design/live-settings.md`): what runs or is being started goes on as it began. It is off without it. The file wins over the variable `BEAGLE_BACKLOG_PLANS=on`, which lasts only as long as
daemons follow each other by live upgrade. A file that can't be understood when the daemon starts counts as on; later it changes nothing. The log and the backlog's list say so. Turned off again, entered and ready
items are in line as before, except those held back: they stay back until let go.

Known limit: an item removed while its plan is written leaves the planning copy behind if the daemon is killed in that moment.
