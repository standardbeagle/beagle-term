# Project view

What every project is doing, across every host the window is connected to: a mini view in the dock
sidebar (one line per project) and a page for each project. A project's
name, in the dock's line, the Projects lens or on the page All projects, opens its page, and so do **Project summary**
in the lens row's menu and the leader's project commands ([leader-key.md](leader-key.md)): the next step,
what waits for you, its pieces of work with a detail beside them, pull requests, issues, tasks, runs,
checks and BeagleTerm's own backlog of it.

## Where the data comes from

Each host's session server answers `project.summary` (capability `projectsummary`,
`SessionServer/Capabilities/ProjectView/`). It aggregates what that daemon already holds, per project
(the repository's `ProjectRegistry` key: `origin:` for a repository with a remote, `repo:` without one,
`folder:` for a registered folder):

| Section | Shows | Source on the host |
| --- | --- | --- |
| Waiting on you | first, and only while something waits: each question as the daemon read it, longest wait first, who asks it, and one button that opens the terminal at the question | `ActivityWhy`, the one why-line `process.listActivity` also sends (`terminals[].why`) |
| Timing | time the project has had terminals; agents' time working / waiting on the user / idle; when an agent last waited | `ActivityLedger`, fed by `ActivityPublisher`'s 1s classification tick (in memory; a gap over 30s is not charged) |
| Agents ("Also here" while something waits) | the terminals and agents that do not wait on the user, by state, each with its branch, state duration and time split; a button to show the terminal | live `ManagedProcess`es, `ActivityClassifier`, `RepoIdentityCache` |
| Resources | CPU (% of one core), resident memory and process count of each terminal's process tree, listening ports, totals | `/proc` (`ProcessTreeProbe`) on Linux and WSL; Toolhelp and TCP tables on Windows; terminal's root process only on macOS |
| Tests & Builds | per check (kind + tool): last 12 outcomes, pass count, median duration, direction; flaky suspects (a test that failed and whose check later passed); recent runs | `CheckStore` (bounded: 100 finished runs, persisted in `checks.json`) |
| Features | each working tree (branch or linked worktree) with terminals in it, agent count, last commit | `RepoIdentityCache`; `git log -1` in detail mode only (cached 60s, 3s budget) |
| Prompts | each prompt an agent was given, how its turn ended, the files it wrote, the checks and operations that started while it ran; a jump to the terminal | `TurnLedger`, fed by `turn.report` |

Counts also include unread notices (`PostStore`) and operations started with `bctl op start` /
`run_command` (`OperationStore`, only those launched as operations).

**Which projects lists offer has one owner too.** `ProjectOffer` (`SessionServer/Projects/`) judges every project in the
registry and each one sent says `offered`. Lists, pickers and the phone show the offered ones and judge no path
themselves; `ProjectRegistry.ListOffered()` is the same list in the daemon.

- Offered: a pinned project; one that something holds (unread notices, backlog items and sources, a running terminal, chat,
  operation or check); one with a folder that is really there. A folder on a drive that isn't there now counts as there.
- Not offered: a project whose every folder is in a system temp directory, gone, or an agent's work folder (`.cache`,
  `.local/state`, `.local/share`, the agents' own dot folders and those named after them such as `.claude-empty-…`, and a
  folder named `scratch`, all under the home directory; and, anywhere, a `.tman` folder and Worktrack's copy of a task,
  `<repository>.tasks/<task id>`).
- One folder is one project: when its remote changes, or it gains one, the entry under the old key is listed no more. What is
  filed under it (backlog items and sources, posts, goals, sightings, dropped branches, the pin) moves to the new key once
  the old one has been out of use for an hour, unless the folder now holds a repository made since (another project). What
  is not moved yet keeps the old entry listed. Goals are shared by all hosts, so they are copied and stay under the old key too. Posts the user has dealt with move as far
  as the new project has room. A folder named in a request always means the project its remote says now.
- Removed, and written to the daemon's log: temporary ones a day after their last use, ones whose folders are gone after a
  week. Never one that is pinned or held, and none while something that could hold it can't be read.
- A checkout in a temp directory is recorded only once something is opened there.

A new feature that keeps something of the user's in a project adds an `OfferReason`, with a `Move` for a project whose key
changes ([page](../states/project-listed-once.md)). The life of one project is modelled in
`tests/Statewalk/models/project-offer.kdl` ([page](../states/project-offer.md)). In a picker, typing also finds what is not
offered, after everything that is.

**What a project is has one owner.** `RepoIdentity.ProjectKey` (`BeagleTerm.Capabilities`) is the key:
`origin:<url, lowercased>` for a repository with an origin, else `repo:<mainRoot>`, a path with every link followed: a shell
says its folder as it was typed, `/proc` and git with the links followed, and that is one project. What was recorded under a link's name
moves to the real one with its pin and what is filed there. A folder in no repository keeps the name it was opened by. The daemon's registry
(`ProjectRegistry.KeyOf`) and `project.summary` take it from there, and the identity carries it to the window as
`projectKey`, which the Projects lens groups by (`projectKeyOf`); both sides qualify a host-local key with the host
the same way (`windowKeyOf`). So a lens row and the project view's entry for it are one key, and the row opens its
page. The lens only rebuilds the key itself for an identity from a daemon older than the field.

**Routing.** The daemon dispatches every method by the handler that registered it (`SessionServer.HandlerFor`),
never by a method-name prefix. `project.summary` and `turn.report` shipped registered, advertised by
`server.capabilities` and tested at the handler, but dispatch went by prefix: `project.` belonged to the
project registry's handler and `turn.` to none, so every daemon answered "method not found". The window read
that as "too old to summarize" and the dock showed no Projects section at all, and every prompt the agent
plugin's hooks reported was dropped. `DaemonRoutingTests` holds the daemon to "registered means routed".

A project is listed while it has a terminal, a running check or operation, or one that finished in the
last 6 hours. A check or operation lists only a project that is pinned or has a folder outside the temporary and
agents' places above, judged by path (`ProjectOffer.ListedByRuns`): runs in a throwaway copy are hidden with it. A
terminal always lists its project, and `project.summary {key}` answers for a hidden one too. A listing carries no turns and reads no commits; `project.summary {key}` (detail) does.

## Pull requests and issues: `project.work`

`project.work {project, refresh?}` (capability `projectwork`, `SessionServer/Capabilities/ProjectWork/`) answers a
project's open pull requests, open issues and recently merged pull requests on GitHub. `bctl project work` and the
`project_work` MCP tool show it. `project` is a name or key from `project.list`, or a folder.

- **It uses the login you gave `gh`** on the host that has the repository. BeagleTerm asks `gh` to make the requests
  and never asks it for the token. It only reads. An origin that is not on github.com is asked about only when `gh`
  has a login for that host.
- **One read per repository, shared.** An answer up to 60 seconds old is given as it is. After that a conditional
  request asks whether any pull request or issue changed, which costs nothing when none did. The lists are read again
  when one did, while a check or the merge queue is under way (unless it is `stalled`) or a pull request just changed has
  no checks yet, and at least every 5 minutes. A finished check that is run again changes no pull request, so it can show its old result for
  up to 5 minutes: `readAt` is the age of the checks.
- **`refresh`** is answered by a read that started after it was asked, so a push made just before it is in the answer
  ([model](../states/shared-read-refresh.md)).
- **Your hourly GitHub allowance stays yours.** One read costs about 4 of its 5000 points, and 4 more for each further 100
  open pull requests; the question whether anything
  changed has an allowance of its own. Below 1000 left of either, reading pauses until GitHub fills it up
  (`rate-limited`, with `resumesAt`), for `refresh` too.
- **Limits:** the 350 open pull requests changed last, the 50 issues changed last, and the 50 merged pull requests changed
  last, in the order they were merged. Open pull requests past the first 50 are marked `brief`: their labels and the names
  of their checks are not read. They are read at most every 10 minutes, for `refresh` too, so one that was closed can be
  listed that much longer. Where some of them could not be read, the next read comes within 3 minutes. A pull request that
  was read before `github.readAt` has a `readAt` of its own, in `project.attention` too. The totals count all of them. A fork's project shows the fork's own pull requests, not the ones it opened in the original repository.

`github.state` is `ok`, `not-github`, `not-installed`, `not-signed-in`, `not-found`, `rate-limited` or `error`, and
`github.text` says what to do about it. A read that fails keeps the lists of the last good one: `readAt` is when they
were read, `checkedAt` when GitHub last confirmed them.

**Tasks.** Where the host has worktrack (a task tracker with its own server), `tasks` holds the project's open tasks, read
through the `worktrack` program with that host's own settings and login. BeagleTerm never reads the token.

- A workspace belongs to the project whose repository it names. A project without one, or a host without worktrack,
  loses nothing else: `tasks.state` says so (`no-workspace`, `not-installed`, `not-connected`, `not-signed-in`, `reading`, `error`).
- `ok` with no tasks means none are open.
- Tasks come by status (doing, blocked, todo, backlog), then the most urgent, then the oldest first. The first 200 are
  listed; `total` and `counts` cover all that were read. `more` says there are others: one read stops after 20 pages of
  100 tasks or a minute for a workspace, the least urgent last.
- An answer up to 60 seconds old is shared by everyone who asks. `refresh` and failed reads work as for GitHub.
  A new workspace shows after up to 5 minutes, or at once with `refresh`.
- A slow server holds nothing back: after 5 seconds the answer goes out with `reading` and the last tasks, if any, while
  the read goes on for the next ask.

**Pieces of work.** `pieces` says which of these, the host's live terminals and its [backlog](../design/backlog/DESIGN.md)
belong together. Only a fact joins them, and each part names it in `by`; nothing is matched by similar names or times.

| `by` | The fact |
|---|---|
| `itself` | The piece is about this very thing |
| `branch` | A pull request's head branch, or the branch checked out where the terminal stands |
| `terminal` | The backlog started this terminal for the item |
| `pull-request` | GitHub closes the issue when the pull request merges |
| `backlog` | The backlog item was imported from the task |
| `seen` | This host saw the agent with the branch checked out where it stood |

- The default branch joins nothing: three agents on `main` are three pieces. Without GitHub's answer any branch may be
  the default one, so it joins only with a pull request open from it, or in the worktree the backlog made for it.
- A fork's pull request is a piece of its own, whatever its branch is called.
- A plain shell joins the work of its branch, and is no work by itself.
- `mergedBefore` names the last merged pull request from a branch of the same name, where none is open. It is left out
  where more pull requests are open than were read.
- A terminal the backlog started stays with its item after it moves to another repository.
- `earlier` names the agents that were on the branch and are not now, the last seen first: at most 10, and
  `earlierTotal` counts them all. `now` is `ended` (its terminal is gone), `quit` (the terminal is open without it) or
  `left` (it runs, and the branch is not checked out where it stands). Where an agent stands is
  noted when it takes a prompt, when its turn ends (through `turn.report`) and when `project.work` is asked, and kept in
  `work.db` for the 5,000 last seen. An agent that changes branch and back within one turn is not noticed.
- `finish` says when a piece's pull request is likely to merge. It is measured, on the repository's last 50 merged pull
  requests: of those that took longer to merge than this one has been open (from the first commit, or from the opening
  where that was earlier), half had merged by `halfBy`
  and 8 in 10 by `mostBy`. That includes the time they waited for people, and assumes this one merges at all. `state` is
  `estimated`, `longer-than-usual` (fewer than 3 took longer than this one already has) or `no-basis` (fewer than 3 merged,
  or its first commit is not known). Work without a pull request has no `finish`. `usual` is the repository's own measure.
- `late` says whether a piece is late, decided in `Capabilities/ProjectWork/LateWork.cs` for every view. `state` is
  `late`, `in-time` or `no-basis`; `limitAt` is the moment from which it is late. Its own date comes first (`by` is
  `date`): the day of the open goal it is under (`goal` names it), else the earliest milestone date of the open issues it
  closes, late once that day is over for the reader. Without
  one (`usual`) it is late when it has been open longer than 8 in 10 of the merged ones took, on `samples` of them; it
  is measured from its first commit, without a pull request too: there it is the branch's first commit that is not on
  `origin`'s default branch, read from the repository on the host and not fetched. A branch made from another unmerged
  one is measured from that one's first commit until it has a pull request. A commit counts from its author date, or from its
  commit date where that is earlier or the only one: a rebase commits everything anew and leaves the author date. So it is
  for branches, pull requests and the merged ones they are compared with. One that was picked from old work brings its old
  date with it. `no-basis` names what is `missing`:
  `too-few-merged` (fewer than 3), `merged-not-read` (GitHub was never read, or it has no repository there), `start-unknown` (no commit yet, no branch of its own, or it could not be read) or
  `start-not-read` (it is read behind the answer, so a later ask knows). `ofThoseRead` says that it closes more issues than
  the 20 that are read, so an earlier date may be missing.
  Only work that has not begun and work that is merged have no `late`; a merge is known from the last 50, and
  after that from `work.db`, which keeps when each branch was last merged for the last 5,000 branches this host read. A
  branch name used again after its merge is measured from its first commit that came after it, and a pull request opened
  from it from that merge at the earliest, for `finish` too: after a squash merge the branch still has its old commits.
  `waitedMs` is
  how long, at least, an agent on it has waited for the user. It is said beside the verdict and not taken off, because
  the merged ones waited too. Only waiting that was seen on this branch counts: where a terminal stands is noted when its
  agent takes a prompt, when a turn ends and when an answer lists it. It is left out where nothing is known: no agent of
  this host is on the piece, it waited before anybody saw where, or its folder is slow and only said earlier where it
  stood. A thread that rested goes on from what it had waited. Being late alone does not put anything in `needsYou`.
- `issuesMore` marks a piece whose pull request closes more issues than the 20 that are read.
- `terminalsNotPlaced` counts the terminals whose folder did not answer within 2 seconds (a network drive that hangs). They
  are in no piece, and one of them may be at work here. Only the first answer waits for such a folder; the next ones do
  not, until it has answered. What it says late places its terminals for 2 minutes, on a branch they may have left since, so
  that is not kept as a sighting.
- Terminals and backlog items are those of the host that answers, so a piece without a terminal may have one elsewhere.
  At most 200 pieces are listed; `piecesTotal` counts them all.

## What waits, and for whom: `project.attention`

`project.attention {project?, refresh?}` answers for the whole host, or for one project, two lists. `bctl project attention`
and the `project_attention` MCP tool show them. The daemon decides once which list a thing is in
(`Capabilities/ProjectWork/NeedsYou.cs`), so every view and every agent says the same. It stores nothing: it reads what
the notices, surfaces, terminals and GitHub's last answer say now.

**`needsYou`** holds only what nobody else can end:

| `kind` | What |
|---|---|
| `question` | An open question, an agent's turn that ended on one and was not read yet, or the questions of a backlog item's plan (`noticeId` is their round, `itemId` the item) |
| `decision` | A notice or card with a choice to make: a review, a consent, trusting a project's settings, a sign-in |
| `permission` | A program stopped at a prompt that could be read from its screen |
| `waiting` | A terminal that waits for the user, also at a question about its program's own setup. With `guess`, a model read that off the screen |
| `outage` | Something of BeagleTerm's own does not work for the user now |

**`forAgents`** holds what is stuck and is not the user's: pull requests with failed checks (`checks-failed`), sent back
(`changes-requested`), in conflict (`conflicts`), or passed and neither merged nor queued (`not-merged`); notices that want
something done and ask no question (`notice`); agents gone quiet in the middle of their work (`quiet`). `owner` is the
terminal that has it in hand. Without one, nobody on this host has.

- **One wait is one entry.** A card and the notice that announces it are one; so are an agent's card and its terminal's
  waiting. A prompt on the screen counts beside a card, because answering the card does not answer the prompt.
- **A plan's questions are one wait**: one round among the posts, answered where every question is
  ([READY.md, Questions](../design/backlog/READY.md#questions)). An item the user put back, or whose plan is being
  written again, asks nothing. Nor does any on a host that starts items without a plan.
- **What the user put away stays away**: a dismissed notice, a question cleared or marked read without an answer, a cleared
  wait, an ignored terminal. The terminal that asked such a question is not listed in its place, unless it stops at a prompt or
  says itself that it waits for something that came up later. A guess read off its screen does not count: it may be of the same question.
- **Empty is an answer.** Drafts, running checks and pull requests in the merge queue are in neither list.
- **An agent's notice is the user's only when it asks**: a question, a title, summary or last line that ends on a question
  mark, or `--demand decide`. Kind `action` alone, or calling itself blocked, makes it an agent's.
- **It stays until it is answered or put away**, never because it was seen: opening it or looking at its terminal takes it off
  nowhere. A reply to it ends it, and so does typing in its terminal, read before or not, for an update that asks in words
  ([its states](../states/question-in-words.md)). A message of kind `action` with nothing to press ends only with a reply: its
  agent may have asked several things at once.
- For one project GitHub is read as for `project.work`. For the whole host the answer holds what was read before.
  `readAt` on a pull request is how old the statement is, and `projectsNotRead` counts the projects that were never read
  or whose last read failed.
- Longest waiting first, at most 200 in each list; the totals count all. `forAgentsAtLeast` says that more pull requests are
  open than were read, so there may be more. `terminalsNotPlaced` is as in `project.work`.
- For one project, `needsYou` holds what stands in it and what waits in a terminal that is on one of its pieces, even
  after that terminal moved elsewhere. Such a wait is counted in both projects, and once for the host.
- **One count in the window.** The bar's "need you", the planning pages, the Inbox with its badge and Ctrl+Alt+J go by the same
  list (`utils/needs-you-list.ts`; its rows in the Inbox: `utils/inbox-needs.ts`):
  each host's `needsYou`, asked as `plan:attention` every 15 seconds and a second after a card, an answer or a prompt is
  pushed. The window adds its own dialogs, a chat panel's question, a terminal another window holds, a question that came up
  since the host was last asked, and what it sees itself of a host without this method. A question it saw answered or put away
  goes at once, and an older answer does not bring it back ([its states](../states/needs-you-one-list.md)). A message that wants
  something done and asks nothing is in the Inbox under "To review" and is not counted. So is a terminal another window holds
  while its own question is listed: the question is what waits, and the terminal can still be taken over there.
  The phone's pages go by `project.overview`.
- **Missing:** a permission question inside a chat panel (`/acp`, `/copilot`) is known only to the window that shows it.

## What the user works towards: goals

A goal is a title and, if the user wants, a day (`dueOn`). It is not tied to a project: any piece of work of any project
can be under it, and a piece is under one goal at most. `project.work` and `project.overview` name it on the piece
(`goal`), beside what agents suggested (`suggestions`). `project.goals {project?, deleted?}` lists them with their pieces.

**The user sets goals, agents suggest.** `goal.create`, `edit`, `delete`, `restore`, `link`, `unlink`, `take`, `refuse` and
`merge` are for the window on the user's own computer, which is that window to every host it is connected to. A phone and a
connection that ever showed a terminal's token are refused with `window-only`, whatever they claim. `goal.suggest` needs that token, and the suggestion carries the terminal it proves. `bctl project goals` and
`bctl project suggest-goal`, and the MCP tools `project_goals` and `project_goal_suggest`, are all an agent has.

- **A suggestion interrupts nobody.** It is shown with its piece and is not in `needsYou`. One the user refused is not taken
  again for that piece. 200 can wait, 20 of one terminal; the next is refused and says so. One for work that
  is gone or merged is not shown and does not count, and putting the piece under the goal by hand answers it.
- **A host keeps 5000 suggestions**, the refused ones among them. The one that was refused longest ago makes room for a new one,
  and after the refused ones an open one that is older than 30 days and for work that is gone or merged, where all of its project
  could be read. Work can look gone for a while, as during a rebase. One that waits for the user never makes room.
- **A piece keeps its goal** where something proves it is the same work: a branch that gets a pull request, a backlog item
  that starts on a branch, also after the item is cleared. A goal put on a terminal without a branch of its own stays with
  that terminal, and does not follow when the terminal goes to a branch: whether it made that branch for this work or went to
  one that was there is not known. The user puts the branch under the goal then.
- **Nothing is changed that the user did not see.** `goal.edit`, `delete` and `restore` take the `revision` that was shown;
  `link` and `unlink` take `seen`, the choice that was shown for the piece (`goalChoice` in `project.work`, `choice` in
  `project.goals`), null where there was none.
  `take` puts the suggestion's piece under a goal, so it takes `seen` too. When it is another by now the answer is `changed`,
  with the `goal` or `link` as it is.
- **`goal.edit` always takes `dueOn`**, null for no day, and refuses without it: many writers leave out what is null, and the
  old day would stay. A `title` or `state` that is left out stays.
- **A day is over when it is over for the reader**, in the time zone the window passed on, and in the host's own only when
  none ever was. `overdue` and `late` both follow from that one decision. A goal that is done holds no work to its day.
- **Kept in `goals.db`** in the daemon's data directory. No goal and no choice goes by age or size. A change is saved or refused with a
  `reason` (`not-saved`, `full`, `changed`, `deleted`, `newer`), and a file that cannot be read is said (`store` and `text` in a
  list, `not-read` elsewhere), never shown as no goals. A host keeps 1000 goals, 10,000 with the deleted ones, and the goals of
  20,000 pieces. No room is made for these by itself: at the limit a deleted goal can be restored under a new title, and pieces that have or
  had a goal can still be changed. A deleted goal can be restored, and has its pieces again.

**On several hosts** each keeps a copy, and the window carries changes with `goal.merge`: goals and links, 200 records in a
call. A host that was away catches up with `goal.records`, whose `next` says that there is more and is passed back as
`after`. What holds then ([model](../states/goal-copies.md)):

- **The higher `revision` wins**, which counts the changes, then the later `changedAt`. So the last change in time need not hold: a
  goal renamed twice on one host while it was deleted once on another comes back.
- **What the user chose and a merge replaced is kept** in `goal.history` on the host that held it: a goal's by `id`, a piece's links by
  `project` (its key) and `piece`, the last 20 of each (`kept`). A copy that was only older is not in there: every change has a
  `version` and names the 20 before it (`past`). One that is further behind is kept once more than needed.
- A deleted goal and a piece taken off its goal stay as records, so an old copy brings neither back. A link whose goal has not arrived
  is kept and shown once it has.
- **Links of a project without a shared address stay on their host** (`one-host` in `refused`). A repository without an origin, one whose
  origin is a path or this very computer, and a folder are known by their path, and another host can have other work there. An origin
  through a name of the user's own SSH configuration cannot be told from a shared one.
- **What a newer BeagleTerm wrote in a record** and this one does not know is kept and sent on, up to 4000 characters; a record with
  more is refused. One this build cannot read at all is named in `refused`, and the others in the call are taken.
- **A time far in the future is refused**: more than 30 days ahead of the host's clock. The next choice for a piece is made later than
  all before it, so one at the end of time would let none follow. A goal that was made while this host's clock was that far ahead
  gets a true time with the user's next change to it, and goes to the other hosts then. An earlier choice for a piece goes with the next one
  for it. When it was made is not known, so it counts as older than any other: its `changedAt` is on the first day of 1970, which a view
  shows as not known.

## What belongs to a piece, corrected by hand

`piece.correct {project, piece, part, belongs, seen, again?}` is the user's word on whether `part` belongs to `piece`. A part is a pull
request (`pr:`), a backlog item (`item:`), an agent's terminal (`terminal:`) or a tracker's task (`task:`). It is for the window
alone, as the goals are, and is kept beside them in `goals.db`.

- **The user's word beats every proof** until they take it back with `belongs` null. What is in a piece only by their word has
  `user` in `by`. `corrections` on the piece lists what they said, with the `version` that `seen` takes.
- **`belongs` true** puts the part in the piece. Anything but a task leaves the piece it was in. A piece's branch is set by putting
  its item or terminal in `branch:<name>`, which needs nothing else on that branch yet. The default branch is refused, and so is a
  task on a branch without work, where nothing would show it.
- **`belongs` false** takes the part out of that one piece. It is a piece of its own then, until something proves that it belongs
  to another one. Taking away what only the user had put there takes that word back.
- **An item and the terminal it was started in are one part**, named by the item while it runs.
- **A change is undone in one step**: `belongs` null with `again`, what the change named in `removed`, also when that is empty. The host has all of it back
  as it was, versions too, or refuses as `changed` when the part was put somewhere else meanwhile. A word that is gone already
  is answered with an empty `removed`, whoever took it back.
- **What cannot hold changes nothing**: a piece that has ended, or parts put to each other in a circle. The proof holds then,
  and the correction stands on the part's own piece, where it can be taken back.
- **A correction follows an item** to the branch it works on, and stays there after the item has ended, for as long as the
  backlog lists it.
- **Kept on one host.** Each host answers for its own terminals and items, and a correction of a pull request or a task is not
  carried to another host that lists the same one. A host keeps 5000; the next is refused as `full`.
- **In the window** a piece's detail says what was corrected, with "Take back", and "Correct what belongs to it" takes a part out,
  puts it with other work or on a branch, and adds a task (`piece:correct`). A task is added or taken out on every connected
  host that has the piece, and moved by putting it on those that have the piece it goes to and then taking it out on those that have
  the one it leaves. A pull request is corrected on every host that lists it. They are asked one after the other. A host that refuses keeps none of the
  others from it, and is named, as is one that gives no answer now. Undo puts back what was replaced, on
  every host that did it, also when one did it only on a second try. A host whose answer never came is named, and Undo leaves what it did not
  answer to. A task goes out of the piece it was put with only once a host has it back in the one it left, and there is no Undo where
  the only answer to taking it out was lost. It is not moved while
  no host that answers has the piece it leaves. A paired device shows the corrections and changes none.

## Every project at once: `project.overview`

`project.overview {refresh?}` answers for every project of the host: its counts, its pieces of work with their stage, and
the piece likely to merge next. `bctl project overview` and the `project_overview` MCP tool show it. It holds
`project.attention`'s answer for the same moment, and each project's "needs you" is counted from that.

- **It never waits.** It answers from the reads `project.work` holds, and reads what is old behind the answer: after a
  minute where something is under way, after five elsewhere, two repositories at a time, those under way first and then the
  longest unread. `refresh` has it look at all of them again. A repository read within the last minute is then only asked
  whether anything changed, and a check that was run again is no change. When nobody asks, nothing is read.
- **It leaves GitHub's allowance to those who wait.** Behind an answer, a repository that did not change is read again after
  an hour, or after 3 minutes while a check or the merge queue is under way. Where nothing moves there, that becomes 10
  minutes, and an hour once it is `stalled`. All of it may cost 1000 points an hour, and nothing once fewer than 2000 are
  left. A repository that was read within the hour leaves a quarter of the 1000 to the others, and one in which nothing
  changed for up to 6 hours leaves half, so the busy ones do not take it all. What is held back stays as it was,
  `rate-limited` with its `readAt` and `resumesAt`, and `project.work` still reads it. Once GitHub said that something
  changed there, it is not asked again until there is room to read it.
- **`reading`** counts the projects a later ask knows more about. That includes the first commits of branches
  without a pull request, which git on the host names: four are read at a time behind the answer, one for each working tree,
  each again after a minute, and a folder that hangs is given up after 10 seconds. A view asks again until it is 0
  ([model](../states/project-overview-reads.md)).
- **Unknown is not zero.** A count whose source was never read is null, and `github` and `tasks` say why, or how old it is.
  `counts.atLeast` names the counts that are only the least there is, because the project has more than one read goes
  through, or because some pieces could not be judged (`late`). It can name `piecesTotal` too.
- **`late`** in the counts is null where none of the pieces could be judged, and in `atLeast` where some could
  not, or were judged by only some of the issues they close.
- **`next`** is the first piece in the merge queue, whether or not a time can be measured for it, else the one with the
  earliest measured estimate that nothing holds up.
- At most 200 projects with 12 pieces each, and about 1 MB of pieces; the totals count all, and `attention` and `reading` are
  about all of them.

**The stage of a piece** (`stage`, in `project.work` too) is decided in `Capabilities/ProjectWork/WorkStages.cs`. `at` is the
step it stands at: `task`, `branch`, `pull-request`, `checks` or `merge`. `done` holds the earlier steps something proves.
`state` is the first of these that is true:

| `state` | When |
|---|---|
| `waits-for-user` | One of its terminals or backlog items is in `needsYou` |
| `in-merge-queue` | Its pull request is in the merge queue, by a read less than 15 minutes old |
| `working` | An agent works on it, or the backlog is starting one |
| `checks-failed`, `changes-requested`, `conflicts`, `passed` | What its pull request is stuck on, as in `forAgents` |
| `checks-running`, `draft` | What its pull request says; checks run only by a read less than 15 minutes old |
| `stalled` | Its checks or the merge queue were under way, and each read found them the same for an hour while all of them waited for their start, or for six hours where one had started or it is in the merge queue: GitHub ends a job on its own machines after six. `since` is the first of those reads. Reads 15 minutes or more apart do not count as one stretch |
| `idle` | Its agent is there and does nothing |
| `open` | A pull request without checks or a verdict |
| `queued` | In the backlog, not started: in line, entered or ready to run |
| `resting` | Nothing says that anybody is at it |

`since` is there only where something says since when. `unattended` marks a piece nobody is on, for which nothing runs, and
which has not changed for a day; one that waits in the backlog is not.

## Prompts: `turn.report`

**Installed on every host, with no setup.** The hooks ship inside the agent plugin that every package and every
WSL/SSH payload carries beside `bctl` (`agent-plugin/beagleterm/hooks/hooks.json`). The daemon names that
plugin in each terminal's `CLAUDE_CODE_PLUGIN_DIRS` (`AgentPluginEnvironment`, applied by `PtyEnvironment.Build` to
every PTY and pipes process), so every Claude Code 2.1.280+ started in a BeagleTerm terminal on that host loads
them for that session only. Nothing is written to the user's config. `agent_plugin_hooks_test.go` holds the file
to the CLI: each command is a real `bctl <verb> hook <event>`, under the event it was written for, and the
activity and turn hooks are all there. `verify-package` refuses a package or payload whose plugin has no turn
hooks. An older Claude Code ignores the variable; `bctl plugin install` covers that case.

The agent plugin's hooks (`hooks.json`) run `bctl turn hook user-prompt-submit | post-tool-use |
stop`, which send `turn.report {event: "prompt", prompt}` / `{event: "tool", files}` / `{event:
"stop"}` with the terminal's process token. The daemon refuses a report without a token that names a
live terminal (`no-identity`), files the turn under the project the terminal stands in at the prompt,
and links it to the checks and operations of that project that started between the prompt and the
stop. Turns are in memory only and bounded: 50 per terminal, 600 in all, 2000 characters of prompt,
50 file paths per turn (the total is still counted), 7 days.

Prompt text is returned only to a connection that declared itself the user's window
(`project.summary {window: true}`); everyone else sees `prompt: null` and `promptsShown: false`.

### A turn that ends on a question

The Stop report also carries the agent's last message. When it ends by asking the user something ("Shall I merge
it?"), and the terminal has no open question card, the daemon answers with a `nudge` (`Posts/TextQuestion.cs`), and
the hook hands it to the agent, which posts the question as a card (`notice_post` with options, or `interview_ask`)
before it stops. Questions in terminal text were never counted as cards and could not be answered from the phone.
Once per turn, never for a subagent or a `claude -p` run, and the message is not kept. `BEAGLE_QUESTION_NUDGE=off`
turns it off.

## The window

The backend's `project:summary` asks the local daemon and every connected host (never starting a
connect) and replies `{hosts: [{hostKey, label, kind, summary, error, unsupported}]}`; with `{hostKey,
key}` it asks one host for one project in detail. The page merges hosts by the window's project key
(`windowKeyOf`: an `origin:` key merges across hosts, `repo:` / `folder:` stay per host) in
`lib/utils/project-summary.ts`. States use the shared activity vocabulary (`activity-state.ts`,
`StateRing`).

**What waits on the user is said once, first**, with what is asked.
The question is `why.detail`, decided by the daemon and never worked out by a view; the dock's project line carries the
same text in its tooltip (`waitingReason`).

**A question can be answered where it is shown, when the daemon read all of it.** `ProjectTerminal.prompt` holds the
question, the text it is about and every choice in the program's own words (`PromptReader`: Claude Code's folder trust
question, its "Do you want to …?" / "Would you like to …?" menus, and what it asks about its own setup). Anything it is not certain of has no `prompt`, and
the terminal is the only place to answer. `PromptChoices.svelte` (page and phone) draws the choices alike and selects none.
A press sends `project:answerPrompt {hostKey, processId, promptId, choice, label}`; the backend passes it to that host's
`process.answerPrompt`, which takes it only from a window, reads the screen again, moves the pointer to the choice, checks
that it stands there, and presses Enter. When the question changed, another device answered it, or the terminal ended,
nothing is sent and the reason stands beside the choices. A reply that never comes says to look at the terminal, never
that nothing was sent. States and races: `docs/states/prompt-answer-race.md`.

**Claude Code's setup of auto mode** asks up to four things, and no hook reports the first three. Each makes the terminal wait on the
user (`ActivityClassifier`). The offer, and what to do with earlier entries, can be answered here. The form of switches and the
review are answered in the terminal: the review is longer than its screen, and saving it writes rules for every Claude session
on that machine, which the line says. None of them is a permission: their `kind` is `waiting`. The offer was never captured,
so its frame and key hints are taken to be those of the other dialogs. "Switch to bypass permissions?" is answered in the
terminal too: it ends all later questions.

An answered question has no buttons while it stays on the screen, also when the screen is empty for a moment as the program
draws it anew. The daemon watches it from the answer on, whether or not a window looks. Once it has been away for a second,
the same words are a new question with buttons of its own; asked again sooner, it is answered in its terminal
(`docs/states/prompt-asked-again.md`).

A program that is too busy to move its pointer within two seconds gets no Enter, and the arrow it has not read yet is
remembered, across a live upgrade too. Until the pointer moves, or the program has gone on without the question for a second,
every press is refused: an Enter typed behind that arrow would take another choice (`docs/states/prompt-late-arrow.md`).

On the page a question also says which program asks, on which branch, in which folder, and on which desktop its terminal is
or opens.

**A project's page is in tabs** (`stores/project-tabs.ts`, `PlanTabs`): Now, Tasks, Goals and pieces, Checks, Folders and branches,
Time and resources, Prompts. Each fills the panel, and one that has nothing is not there. The page always opens on Now, unless a link
names a section: `tabOf` knows the tab of every section, so a link needs to know only the section. The tabs say what waits for the user
and how many checks failed, whichever is open. Left and right, Home and End go between tabs, and next and previous section go on
into the next tab. A host is asked for a project in detail only while a tab shows it.

**The task picture** (`components/plan/graph/`) shows the tasks of one project, or of all on the page All projects. The daemon answers
`plan:tasks` (`backlog.graph`) with each task's state, its kind, the computer and agent it has or will have, what it waits for, and the chain that holds up the most. The window
works out none of that. A solid line is a wait for a result, a dashed one for files that both change. `task-graph-layout.ts` gives
each task a place from left to right and remembers it while the picture is open, so a change of state, or a finished task, moves
nothing. Grouped by state or machine, a task does move to its new group. The list has the same groups and says each wait in words;
a page narrower than 700 px has only the list. Finished tasks are folded under their group, and a search finds them too.

- **The kind** is the tracker's, else the word before the colon of the title ("fix: …"). Many titles have neither: those are "Other".
- **A task that ended** opens wide: its design (what was asked, the plan) beside its result (what its agent said last, how the files it
  changed differ from the plan, its pull requests, its proof). Pull requests are found by the branch of its folder; the code is one link further.
- **"Backlog"**, the third look on a project's page, is the line of work in its order, where it is moved and changed.

**What else goes on** stands under the page's next step: unread notices, checks and operations running, operations that failed
or found something. What is 0 is left out. Notices lead to the project's queue and checks to the page's list; no view lists
operations, so those are text. They are the summary's counts and no part of "Needs you", which is `project.attention`. Each agent's
line says how long it worked and waited for you and when it asked last. A host that did not answer is named, and what it
would have told is said to be not known.

**Opening a terminal has one owner**, `lib/stores/show-terminal.ts`, used by the pages and the dock's Unplaced section:
the pane that shows it, else its closed desktop brought back, else put on the desktop in front (an agent started from
the backlog is on none). When the window cannot, `whyNotShown` says why beside the button (`ShowTerminalButton`).

**Next days** (`lib/components/plan/NextDays.svelte`, sidebar, Projects) is BeagleTerm's own backlog across projects
and hosts, with the machines' runs and the AI accounts beside it. A project's page has the same lists for that project.
An account that two hosts are signed in to is one row, by its newest reading (`mergeAccounts`): the same `identity`, or,
where one of them has none, the same limit refills at the same moment, or the name and whose address it is (`whose`) are the same.
Different identities are never joined, and a name alone joins nothing. A row is called by the name of a host that knows it. Once a limit has filled up again, the
page says so instead of the old figure. A machine and its Windows side are one row too (`computerRooms`).
`WorkLists` draws both: what runs, what is ready to run in the order it starts, and what is entered with the reason it is
not ready, in the daemon's words ([READY.md](../design/backlog/READY.md)). A row offers what applies now: Start now,
Answer, Plan now, Terminal, Try again. The detail beside it has the plan, its questions, what planning used, the lease
and the folder. Answer opens the plan's round in the question panel, on the phone in the inbox: the page has no form for it. `work-list.ts` turns items and plan into rows, `work-acts.svelte.ts` sends what is pressed and keeps
what a host refused in sight, and `add-work.svelte.ts` holds the form "Add work", which opens over any page with no
host and no agent, and with the last chosen project and priority. Its "Plan immediately and notify" (`planNow` and `notifyOnPlan` of `backlog:add`) is
there where the chosen host has an agent that plans and says when it did (`plans.tellsWhenPlanned`); without a host, where one of them does.

On a project's page (`onEdit` of `WorkLists`) what waits is also changed in its row: its priority, its place by dragging or with Up and Down, and with Edit
its title and prompt, in the detail (`WorkEdit`). A row dropped among those of another priority takes that priority (`dropTarget`). One with a place in
the start line shows first what the move does, as below. A changed prompt has the item planned again, and the form says so. Next days has none of these.

A move has two steps:
`plan:backlog {hostKey, move}` asks that host's daemon what the move does and changes nothing, and `plan:move` makes it with
the `order` of that answer, so it is refused (`changed`) when the line is no longer the one on screen. The answer holds the
undo, which stays in sight until it is used or put away. The page works out no place and no time. An item can be placed
before one of its own project only; between projects the priority decides, and the menu says when a choice changes it. A
machine or account that is not read is said to be so and never counted as free, and only a reserved start is said as one.
A paired device may change the order when it has the "Start agents" permission (`mayMovePlan` of its session, the device
gate's own answer). Without it a preview says so, and where that is given, in
place of its button (`stores/plan-access.svelte.ts`). When the permission is taken away while the page is open, the gate
refuses the next move, the page says why and shows the line as it is, and the buttons go.

`plan:fit {project, agent?, hostKey?}` asks every connected host how well it could take one more agent (`backlog.fit`: is the
project there, is the agent installed, is there a place, how busy are the processor and the memory) and answers with the one to
suggest: a host with a place first, then the least loaded; about the same load keeps the chosen host. The Add work form shows
it. `plan:rehost {hostKey, id, to}` gives an item that waits to another host, where it is planned again; one that no host was chosen for also to the host it waits on.
The window's backend does the same by itself for those (`BacklogHostAssigner`, docs/design/backlog/DESIGN.md §9.2). It is held back on both
hosts while it changes hands, under a name of that move, so a host that gives no word, or a second move, can't lose it or start it twice (state model `backlog-rehost`). One whose
prompt, title or priority changes meanwhile keeps the change and stays. One cut short is held back, and says itself that the other
host may list it too. An item that waits for another of its host, or that one there waits for, stays. An
item that names a folder of its host, or was imported by a source there, stays.

**The user's goals** are on three pages. All projects lists the tasks, or the pieces of work by project or by goal; the window remembers
which. By goal the open goals come by their day, then those without one, and what is under no goal comes last. One project has
its pieces under the same goals, and is one plain list before the first goal. A piece's detail names its goal, changes it or
takes it off, and shows what an agent suggests; a suggestion is counted nowhere. A goal opens from its name. Deleting one and
taking a piece off have an Undo instead of a question. Next days says which goals a move would make late, from the finish times
that both answers carry.

`stores/project-goals.svelte.ts` holds the list and every change, `utils/plan-goals.ts` groups the pieces and words the rest.
How far a goal is counts its pieces that are no longer open, and only for projects whose open pieces were all listed. No daemon
says how such a piece ended, so the page says "1 of 3 pieces done or dropped", and "0 of 3 pieces done" while all are open. Pieces
without a time are named before the time of the others, so no date hides them. A change goes to one host: for a piece the one
whose `goalChoice` is shown, for a new goal this computer, or the piece's host when it is made there. `changed` means that
nothing was made: the page shows the goal or the choice as it is now and why. A failed change stays in sight until the next try.

The backend carries each change to the other connected hosts (`goal.merge`) and compares the lists when a host connects
(`goal.records`); `behind` in every answer names the hosts that have not got the last one yet
([model](../states/goal-carrier.md)). A change that got no answer may still be written later, so its host is asked an empty merge
before it is read again. The lists carry deleted goals too: a host that is away still has the goal, and only the newer record says
that it is gone. A change made by another computer's window reaches this one's other hosts at their next
connect. A paired device reads all of it and is refused every change, so its pages say why and have no buttons for it.

Components (`lib/components/project/`): `ProjectDockLines`, `ProjectRunSparkline`, and one component
per section that needs the detail (`ProjectMore`): `ProjectTimingSection`,
`ProjectResourcesSection`, `ProjectChecksSection`, `ProjectFeaturesSection`,
`ProjectPromptsSection`. Each takes a merged `ProjectView` so another client can reuse them.

### Plan work: a talk about the project

**Plan work** on the project's page starts a talk with an AI about the project, on the project's own host and in its folder. The
arrow beside it opens the choice: in a chat (`/claude` for Claude, `/acp` for the others) or in a terminal (the program's own
command line), the program, its model and its effort. The choice made last is one press after that. A phone has no such button:
there is no desktop to open it on.

- `plan:talkOptions {hostKey, project}` asks the host what it can start (`project.talk.options`). The programs and models of a
  terminal and of `/claude` are those of the backlog. `/acp` offers its own agents; such an agent names its models only once it
  runs, so the daemon keeps what each said last, and before its first chat here the menu says that. A program that is not
  installed is listed and cannot be chosen.
- `plan:talkLaunch {hostKey, project, way, agent, model?, effort?}` answers with what to open (`project.talk.launch`), and the
  window opens it as it opens any terminal or chat. It takes no place in the backlog. A refusal is shown in the menu, which keeps
  the choice.

The daemon writes what the AI is told (`ProjectBrief.cs`): the time, the open goals with work here, what waits for the user, the
running agents, the backlog with the reason each item waits, the open pull requests with their checks, the open issues, the
tracker, and the commands that read all this anew. It comes from what was read last and asks no network. A list has eight entries
at most and the whole 6,000 characters. The rules in it: change no code, start no work, and add a task only after the user
agreed to it. Titles and names were written by others, so each is one line in quotes it cannot close, and the brief calls
them data. These are rules the AI is given; what it may do is still decided by its own permission questions, which stay as
the user set them.

Claude gets the brief with `--append-system-prompt`, every other program in its first message. A line above the terminal or in
the chat, **Told about the project**, opens to show it. Like every argument, the brief of a terminal can be seen in the host's
list of processes. After a crash of the host the conversation of a Claude terminal comes back without the brief, which is
too long for the record a terminal keeps of itself.

## Mobile

**The planning pages** open over the phone's lists with the dock's **Projects** button (`src/mobile/components/PlanScreen.svelte`):
the window's own pages, which lay themselves out by their width, with All projects, One project and Next days as tabs at the
bottom and the same Add work form as a full page. They load with the first one opened and never bring the window's desktop,
sessions or terminals along (`mobile-import-boundary.test.ts`): which hosts can be asked comes through `stores/host-routes.ts`,
and opening a terminal, a web page or an inbox row through `stores/plan-shell.ts`. The window binds both (`host-links.svelte.ts`,
`plan-shell-window.ts`), the phone binds its own (`src/mobile/phone-plan.svelte.ts`). What the device may do is asked again
with every page. Whether it may answer an agent's question is told the same way (`mayAnswerPrompt` of its session). A device
that may not reads the question and its choices with one sentence in place of the buttons, and the gate stays the judge.
An app update waits while the form has text, and opens the same page again after its reload.
"One project" also reaches a project that only `project:summary` tells of: the summary is asked for there while an overview
could not be read or a host is too old for one. A project's notices open the **Messages** tab of its sheet, on the host with
the most that are unread.

A project sheet's **Summary** tab (`src/mobile/components/ProjectSummary.svelte`) shows the six
sections as one column of cards. A phone's project is one host's project, so it asks that host for
that project in detail, `project:summary {hostKey, key}` (in the device gate's Observe scope), and
reads the answer with `parseSummaryHosts` + `mergeProjects` (`src/mobile/project-summary-model.ts`).
It asks only while the tab shows and the page is visible, every 5s. A question's choices stand under
its row for a device that may respond (`project:answerPrompt` is in the Respond scope). Whole rows are the tap targets: an
agent opens its terminal, a prompt expands to what its turn did and opens its terminal. Bars are SVG,
since the phone's CSP allows no style attributes.

**Prompt text reaches the phone.** The phone is served by the web host, which every daemon knows as
the user's *remote window* (`window: true, remote: true`), so prompts come back with their text. That
is consistent with the device model (AGENTS.md, security item 6; `DeviceGate`): the web host enforces
the device's scopes, and Observe already includes watching any terminal's screen (`screen:watch`),
where the same prompt was typed. A host that withholds it (`promptsShown: false`) gets its turns
listed without text, with a line that names the host.

## Machines: `machines.outlook`

`machines.outlook` (capability `machineoutlook`, `SessionServer/Capabilities/MachineOutlook/`) answers what a plan for the
next days needs to know of the machines work runs on. `bctl machines` and the `machine_outlook` MCP tool show it.

- **Each machine**: what it has and what is free, what runs and waits there, and its maintenance in the next 7 days. One
  that does not answer (`away`) keeps what was last known of it, with the time (`asOf`) and without expected times.
  One that is switched off says "Off", not how its connection failed; one that is there but gave no report says that instead. `host` and `os` say which machines are sides of one computer.
- **A run's name** is the one tman has, else the one `fleet-run` was given (its label `size.family`, without the run number),
  else its program.
- **Expected times are estimates.** An end comes from how long the same work took before (`expectedSeconds`, from at least
  three runs); a run past that has none. A start comes from the runs before it, so it is no better known than their ends.
- **A lease or a reservation** is `held`: it takes the room without running anything, until it is released.
- **A computer on its own** answers for itself with what it measures (`schedules: false`), and lists no runs.
- **Something that schedules work** registers as `IMachineOutlookSource`. Core knows nothing of it but that interface.

## AI accounts: `accounts.outlook`

`accounts.outlook` (capability `accountoutlook`, `SessionServer/Capabilities/AccountOutlook/`) answers what each AI account has
left, of every provider the host can read. `bctl accounts` and the `account_outlook` MCP tool show it.

- **The source** is `ai-usage --json` on the host. Without it the answer is `available: false` with a sentence saying so.
  `claudeacct.usage`, which switches Claude accounts, reads `ai-usage pace --json`; `AiUsageCli` runs both.
- **Each account**: `leftPct` and `refillsAt` of the limit that ends first, and every limit. A limit on one model's share does
  not stop the account, so it counts only when there is no other.
- **When it runs out** (`emptyFrom`, `emptyUntil`) is a range from the measured pace. It is of the limit `emptyLimit` names, today
  always the week, and is given only when it starts before that limit's own refill. The limit with least left now can be another. `emptyFrom` alone: at a slower pace it lasts. ai-usage has that range for the Claude account in use; for others
  nothing is said.
- **Names, not addresses.** Every client may ask, agents too, so the answer has the name before the @ of the sign-in and an id
  that says nothing and lasts as long as the daemon. Two accounts of one provider with the same name also get the first part of
  their address' domain, to tell them apart; `whose` has that part of every account, for a window that reads several hosts. The full address and the provider's number of the account stay in the daemon.
- **One account on several computers** has the same `identity` in each daemon's answer: a hash of the provider's random number of the
  account, or of the fingerprint of an opencode key. It is left out where only an address, a name or a sign-in's token tells the
  account (agy, an account that is only named in the settings): those can be guessed or do not last.
- **No account is dropped.** One that cannot be read now is `old`, with its last figures and their time (`asOf`). One of which
  nothing was ever read is `unknown` for as long as ai-usage lists it. An account paid from a balance has no limits, so it is `unknown` too.
- **The providers are asked rarely.** A read happens only when somebody asks, at most every 5 minutes, and everyone who asks
  meanwhile gets the same one. After a read that failed, or that a provider answered with "too many requests" (HTTP 429), the
  next waits 10, 20, then 40 minutes. The accounts that were read are not called old for that wait.
