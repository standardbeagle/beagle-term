---
name: beagleterm-backlog
description: Queue new agent sessions (claude or agy) for a project in BeagleTerm's backlog instead of starting them now - the session server starts each in its own terminal when there is room, in priority order, and the user can pause it - with bctl backlog add|assign|show|set-plan|done|list|remove|move|pause|resume|retry|clear or the backlog_add, backlog_assign, backlog_list, backlog_remove, backlog_reorder, backlog_pause, backlog_resume, backlog_retry and backlog_clear MCP tools; and import another tracker's ready tasks (worktrack) into a project's queue with bctl backlog source add|set|list|remove or backlog_source_add, backlog_source_update, backlog_source_list and backlog_source_remove. Use when you find follow-up work that deserves its own agent, want to hand off a task without starting it yourself, are asked to queue work for later, or need to see what is waiting or why something has not started, or want a tracker's tasks worked by agents as room frees.
---

# Backlog

The backlog is a per-project queue of agent sessions that have not started yet. Each item is a
prompt for an agent CLI (`claude` or `agy`; the host picks one when you name none). The session server on the host owns the
queue: it resolves the project, orders the items, and starts the next one in a new terminal on that
host when there is room. You never start a queued item yourself; adding it is the whole handoff.

Queue work instead of starting it when the user did not ask for it to run now, when several agents
are already busy, or when it belongs to a different project than the one you are working in.

## Queue one

    bctl backlog add -- Fix the flaky login test in tests/auth.spec.ts
    bctl backlog add --priority high --title "Upgrade the SDK" --prompt-file task.md
    bctl backlog add --agent agy --model gemini-helium-high -- Port the date helpers to the new API
    git log -1 --format=%B | bctl backlog add --project web --agent agy
    bctl backlog add --source github:owner/repo#12 --url https://github.com/owner/repo/issues/12 -- Triage issue 12

The prompt is everything after `--`, the file `--prompt-file` names, or stdin when neither is given;
up to 16000 characters. It prints the item's id (`bl_…`). Without `--project` the project is the
one your working directory is in; `--project` takes a project key, a name or a path inside a
checkout. The agent starts in the project's root unless `--cwd` names a directory.

Leave out `--agent` unless the user or the task asks for one: the host then picks when the item starts, claude, or agy while
claude is missing or its account is short. `--model` and `--effort` belong to one agent, so give them with `--agent`; without them the agent uses what its CLI is set to. `bctl backlog source list`
prints the models and efforts of each agent on that host, and a name that is not there is refused. A name of an agy model says
its effort, so give no `--effort` with it. Name a model only when the user or the task asks for one.

Other options: `--title` (up to 120; default the prompt's first line), `--priority urgent|high|normal|low`
(default normal), `--branch B` (the branch its work starts from and is merged into, see "Where it runs"), `--desktop D` (the desktop to put its terminal on), `--cores N --mem MB` (what it
will use, so the server can wait until the machine has room), `--source KIND:REF --url URL` (where
the work came from), `--json` (the whole item).

    backlog_add {prompt: "Fix the flaky login test", priority: "high"}
    backlog_add {prompt: "...", project: "web", branch: "develop"}
    backlog_add {prompt: "...", project: "web", source: {kind: "github", ref: "owner/repo#12"}}

## Who does it, and where

An item the user added without a host waits (`unassignedHost` in the list, waiting for `no-host`) until a connected host that has the project
and room takes it; one without an agent (`agent` missing) gets one when it starts. Both happen by themselves. To decide it, while it has not started:

    bctl backlog assign bl_3f9a0c1d2e --agent agy --model gemini-helium-high
    bctl backlog assign bl_3f9a0c1d2e --agent any    # the host picks again
    bctl backlog assign bl_3f9a0c1d2e --here         # this host takes it

MCP: `backlog_assign` (`agent`, `model`, `effort`, `here`). What you add runs on the host you add it on.

## Entered and ready to run

A new item is **entered**. It is **ready** once it has a plan that fits the current main and changes at most three files that
another ready or running item changes too, so any ready item can start at any time beside the others. An agent on the host writes the plans while there is
room. If you know the code, send the plan along and save that run:

    bctl backlog set-plan bl_3f9a0c1d2e --file plan.json     # {commit, summary, touches: [...], testedBy, questions: []}
    bctl backlog show bl_3f9a0c1d2e                          # the plan, why it is not ready, what planning used
    bctl backlog release-files bl_3f9a0c1d2e src/a.cs docs   # your running item will not change these files of its plan (any more)
    bctl backlog done bl_3f9a0c1d2e                          # its work is on main; your own item: say it before your turn ends
    bctl backlog done bl_3f9a0c1d2e --given-up               # it ends without solving its task: at any time, also your own item while you work
    bctl backlog stay-open bl_3f9a0c1d2e 90                  # keep its terminal open for 90 minutes once it is finished; 0 takes it back

Name every file or folder the work changes in `touches`: an item that turns out to change more collides with its neighbours.
A started item's plan stays as it is. Release what it will not change after all (`backlog_release_files`), so that the items waiting for those files
start now and not when yours ends. It is refused while a file has changes that are not on main; a file you change later after all is held again.
Work that changes nothing in the repository, such as a report kept elsewhere, says `"changesNothing": true` in place of `touches` and runs beside any item.
Put a question in `questions` only when the user alone can answer it. The user gets one card per question, like any other question (panel, Inbox, phone),
and the item waits for the answer. A question is a text, or `{question, options: [{label, detail}], recommended: "a label", why}` where you know the
likely answers: `why` is one line, and the user can always write their own.
A question the host's planner asked about an item you added, you may settle yourself with `set-plan`. MCP:
`backlog_set_plan`, `backlog_done`. `bctl backlog plan-now` and `start` (`backlog_plan_now`, `backlog_start`) put an item before
the others, and `hold` / `release` (`backlog_hold`) keep a ready one from starting: do that when the user asks for it. `bctl backlog plans` shows whether plans are written and what they cost.
With `--project P` it also lists the project's shared files (a change there makes no plan wrong) and the documents that change so often on main that they
could be shared. Nothing is shared by itself, and `--shared` replaces the project's list, so name those it should keep as well.
A host that starts items without plans has neither state; its items are `queued`.

## When it starts

Ready items start highest priority first, then in queue order, when all of these hold:

- the backlog is not paused (globally or for that project);
- fewer agents are running than the server's limit (`running/maxRunning` in the list); an agent that finished and
  only waits for the user does not count (`finishedWaiting`), nor does one that has long waited for the user's answer
  or for work that uses nothing of this host; it counts again as soon as it goes on;
- the machine has capacity for its estimate.

A queued item says what it is waiting for (`waitingFor` and a sentence in `waitingText`): `paused`,
`project-paused`, `capacity`, `running-cap`, `no-session`, `no-host`, `no-agent` (none is installed, or every account is short), `retry-later`, `behind` (other items
are first), or `not-saved`. A command refused as `not-saved` changed nothing; its message says why (disk full, say).

## Item states

- **entered** - not ready to run; `planning.why` says why (no plan yet, a question for the user, the code changed, another item
  changes too many of the same files), and `planning.now` that its plan is being written.
- **ready** - may start as soon as there is room.
- **queued** - waiting, on a host without plans; may carry the `reason` of an earlier failed start.
- **starting** - its terminal is being made; it cannot be removed for that moment.
- **running** - its agent runs in a terminal (`processId`); `activity` is working, needs-input or ready.
  An idle one has a `slot`: `held: false` with "finished, waiting for you", or `held: true` with why it still counts
  (it asked something, a background job runs, or it did not say that it is done) and `idleSince`. A finished one's
  terminal closes by itself once its work is on main and nothing is open: no draft or open pull request, uncommitted file, unread
  message, begun line or window. `close.text` says what keeps it open. Something still to come that the host can't see? Say
  `stay-open` before your turn ends (`backlog_stay_open`). Need the user to type something at your own prompt (a slash command, a login, "go on")? Say
  `bctl activity report --state needs-input --evidence "type /login here"` (`activity_report`) before your turn ends, every time your closing message asks for that: your words alone keep nothing open.
  It holds until the user has typed there. If your own work is done, end your turn with a statement and no leftover background job; a closing
  question keeps the slot for 15 minutes, a posted card gives it up at once. An agy doesn't say whether it asked something, so its place is free only after 15 minutes.
- **finished** - the agent exited (`exitCode`), or its terminal closed by itself (`close`); `lastMessage` is what it said last. Hidden from the list unless `--all`.
- **ended without closing** (`unclosed` has the words) - its agent ended its turn, or exited with 0, and never said how the task ended. It was
  reminded twice first. The task is neither done nor given back. Look at what it did, then `bctl backlog done ID` or `--given-up`, or
  `bctl backlog reopen ID` to go on. It stays in the list without `--all`.
- **finished**, work not on main yet - other items that change more than three of the same files wait until it is (`planning.landing`).
- **failed** - it could not start (`reason`: `spawn-failed: …`, `no-folder`, `interrupted`).

## Where it runs

An item runs in its `cwd`, else the project's checkout on that host. If another backlog item or
any agent (a terminal's, a chat's) is still working in that checkout, the new one gets its own git
worktree in `.worktrees` beside it, on branch `bl/<id>` (`worktree` in the list); outside git it waits until the folder is free. When the item ends, a worktree whose
work is all on main is removed; one that holds work is kept and its state says why (`kept: 2 commits not on main`).

Work starts from the repository's default branch and ends there. Where the code is on another branch, say so: once for the project, or for one item, which goes before
the project's. Then the plan is written from that branch, the worktree is made from it, and "main" everywhere in this text means that branch. The branch of
your `--cwd` checkout is not taken for it. A branch the repository does not have is an error that names it; the default never takes its place.

    bctl backlog plans --project web --branch develop    # --branch "" is the default again; plans already written are checked again
    bctl backlog add --branch release/2 -- Fix the export on the release branch

## Your work ends on main, or is dropped

An item is finished when its work is on main, or its pull request was merged, into whatever branch. Commits made after that merge are unfinished again. End with work left on a branch and you are asked to go on; once your terminal is gone,
a branch that nobody touches for a day (an open pull request too) is left over: an item that settles it is queued, and no new item of
the project starts until it is merged or dropped. `remove`, `clear` and closing a thread are refused meanwhile.

    bctl branches                                    # what is not merged, where it belongs, and who is on it
    bctl branches merge bl/3f9a0c1d2e                # queue an agent that merges it
    bctl branches drop bl/3f9a0c1d2e --reason "main has it by another way"   # keeps the commits for 90 days
    bctl backlog add --settles-branches --project web                        # one agent for all that is left over

The last one is not held by the leftovers it is there to end. There is one in a project at a time, and while it waits or runs no other
agent is sent to a branch by itself. Give a prompt after `--` to say more than "merge or drop each" (MCP: `backlog_add` with `settles_branches`).
Never delete a branch or its worktree by hand. After the merge both go by themselves.
MCP: `branch_list`, `branch_merge`, `branch_drop` (`branch`, `reason`).

## See and change the queue

    bctl backlog list                # every project; --project P for one, --all adds finished
    bctl backlog move bl_3f9a0c1d2e --top            # or --bottom, or --before <id>
    bctl backlog plan                # when each item is likely to start and end
    bctl backlog plan --move bl_3f9a0c1d2e --top     # what that move would make later; changes nothing
    bctl backlog remove bl_3f9a0c1d2e                # a running agent keeps running
    bctl backlog retry bl_3f9a0c1d2e                 # a failed or finished one, queued again
    bctl backlog reopen bl_3f9a0c1d2e                # a finished one goes on in the conversation and folder it had; refused while paused or full
    bctl backlog clear                               # forget finished and failed items

MCP: `backlog_list`, `backlog_plan`, `backlog_reorder` (`before_id` or `position`), `backlog_remove`, `backlog_retry`, `backlog_reopen`, `backlog_clear`.
`--before` puts an item just above another and gives it that item's priority. A move prints the command that undoes it (MCP: pass the reply's `undo` priority, rank and from); it is refused once somebody else has moved the item.
To move only if the queue is still the one a plan showed, pass that plan's `order` (`--order`, from `--json`).
Before you move an item ahead of others, look at what it makes later. Times are ranges measured on earlier runs
here; "no basis yet" means too few runs were measured, so don't state a time.

## Pause

    bctl backlog pause                  # nothing new starts, on any project
    bctl backlog pause --project web    # only this project's items wait
    bctl backlog resume [--project web]

Pausing only stops new starts: agents already running carry on and finish. MCP: `backlog_pause`,
`backlog_resume`. Pause when the user wants the machine left alone; do not pause or resume on your
own judgment.

    bctl backlog limit 3                # at most 3 agents at once, from now on

A lower limit ends no agent: no new one starts until enough have finished. MCP: `backlog_limit`. Only when the user asks.

## Import work from a tracker

A source imports another tracker's ready tasks into one project's queue. Today the kind is
`worktrack`; its settings are `workspace` (required), `tag` (comma list: only tasks with every tag)
and `web` (the web UI base, for the link back).

    bctl backlog source add worktrack --project web workspace=alpha tag=agent
    bctl backlog source list                    # what each last pull found, and each kind's settings
    bctl backlog source remove src_4c1d2e3f4a   # its queued items leave the backlog

    bctl backlog source add worktrack --project web --rule neon=agy:gemini-4-neon-high --rule helium=agy:gemini-helium-high workspace=alpha
    bctl backlog source set src_4c1d2e3f4a --agent claude --model opus     # for what it imports from now on

    backlog_source_add {kind: "worktrack", project: "web", settings: {workspace: "alpha"}, rules: [{tag: "neon", agent: "agy", model: "gemini-4-neon-high"}]}

The server pulls each source about once a minute and queues every claimable task as an item with
the source's agent (`--agent`, default claude; `--model`, `--effort`), or with that of the first `--rule` whose tag the task has.
`source set` (`backlog_source_update`) changes these for later imports: `--rule` replaces all rules, `--no-rules` removes them,
`--model default` goes back to the CLI's own. agy asks only before risky commands (sudo, force push, publishing, deletes outside, secrets), always in a worktree of its own, and each time where
none can be made (`permissions` on the item says which). `--ask-permissions` has a source's agy ask, for what it imported
already too; after that only the user, in the window, can end it or remove the source (`window-only`). In the list an imported item carries `source` (kind, ref, url) and, once
it starts, `lease`. Pause, priority and removal work on imported items as on any other.
Removing a queued import keeps it from coming back; a task closed or taken in the tracker leaves
the queue at the next pull.

The task's lease is taken just before the item starts, never earlier, so queued work stays free
for others. If someone else took it meanwhile the item is skipped without a word (the source's
counters say so). While the agent runs the server renews the lease. When it ends with the word that the task is solved, or with
its work on main, the task is closed (or moved to review when the tracker will not close it yet); when it fails, was given up or is
removed, the task goes back to todo with a comment saying why. An exit without a word leaves the task taken until somebody says. The started agent's first prompt names its
task and lease holder, so it can comment on the task or set its status itself.

## When you are an item's agent

Say how it ended as the last thing you do: `bctl backlog done ID` when the task is solved and what you changed is on main, `--given-up` when it is not
(`backlog_done`, `landed: false`). An item that changes nothing needs the word too. Need the user first? Post a question card instead. The
word outlives a turn that a message begins, and ends when the user gives you more to do.

Your first prompt may ask for proof of the work. Hand it in before that word: `bctl proof add ID KIND FILE --shows "one line"`, or
`bctl proof skip ID KIND --why "the reason"` (`proof_add`, `proof_skip`). KIND: `video`, `presentation`, `report`, `press-release` (the facts only;
another model writes the text). Show the real product at the finished commit, with made-up data, and nothing private. When the user sends it back,
their comment comes to you: change it, hand it in again, and say again how the task ended.

## After it starts

A started item is an ordinary terminal running the agent: find it with `bctl term list` or
`terminal_list` by its `processId`, and message it like any other agent (beagleterm-messaging).
When the started agent needs the user - a permission prompt, a question - it surfaces through the
window's normal question UI and the terminal shows needs-input, exactly as if the user had started
it. You do not relay its questions.
