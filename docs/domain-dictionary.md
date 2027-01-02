# Domain dictionary

The words BeagleTerm uses for its own things, one meaning each. New code, commands, screens, docs, tests and commits use them.
This file says what a word means; how the thing behaves is in the page each part of the docs has for it. Where the code still
says something else, the entry names it: the code follows later, and new code takes the word here.

## Where work runs

**Host**
A place BeagleTerm runs terminals on: **this computer**, a WSL distro or a computer reached over SSH, Mosh or PowerShell remoting.
- Avoid: remote, box, node. "Workspace" stands for an SSH host in `/workspace`, `workspace://` and the code's `Workspace…` types.

**This computer**
The **host** the **window** runs on. The code calls it `local`.
- Avoid: local machine, localhost (that is an address).

**Machine**
A computer of the **fleet**, with cores and memory to book. A **host** is where a terminal runs; a machine is what a run is given room on.
- Avoid: runner (a program that takes CI jobs), server.

**Session server**
The program that owns the terminals, chats, **desktops** and history of its **host**, and keeps them when no **window** is open.
This computer, a WSL distro and an SSH host each have their own; a host reached over Mosh or PowerShell remoting has none.
Docs for developers also say "daemon" for the same program.
- Avoid: backend (the window's own .NET part), workspace server.

**Host duty**
Work a **session server** does by itself, again and again, for the **host** it runs on, such as ending leftover processes, stopping
**idle containers**, the **disk clean-up** or the **clean-up after a merge**. Each has a
mode: `off`, `report` (it looks and says what it would do) or `auto` (it also does what its rules prove).
- Avoid: background job, janitor, cleaner.

**Leftover**
A process that a terminal, or an agent in it, left running after it ended, with everything under it. It is **clear** when its owner
provably ended (the **session server** ends it), or when it is a follower such as `tail -f` whose parent is gone and whose output
nobody can read, even while its owner runs; **detached** when it was started to outlive its owner (left alone while it works), and
**unproven** when nothing shows whose it is (left alone, a fault of ours).
- Avoid: orphan (losing its parent proves nothing), zombie.

**Lifetime record**
What a **session server** puts down before it makes a worktree, branch, terminal, helper process or temporary folder: its **owner** (whom it
was made for), its **end** (what ends it, or that it outlives its owner on purpose), what it **needs**, and what goes **with** it.
Clean-up reads it first, and ends nothing that another record still needs.
- Avoid: lease (room on a **machine**), lock, tag.

**Idle container**
A running container that nothing on its **host** has used for the idle time. It is stopped, never removed, and only when a setting or its own label
says that it may be. One of which that can't be told is *unproven* and stays.
- Avoid: unused, dead or orphaned container.

**Disk clean-up**
The **host duty** that removes what agents and test runs left in temporary folders, and **trims** old Claude **transcripts**. What can't be proven to
be left over is *unproven* and stays.
- Avoid: garbage collection, purge, sweep.

**Clean-up after a merge**
The **host duty** that removes a worktree, its branch and the branch's copy on the remote once the work is merged and whoever it was made for is over. Each is on
record and can be **brought back**. What can't be proven to be finished is *unproven* and stays. In the code: `MergedCleanup`.
- Avoid: prune, branch janitor, drop (giving up work that is not merged).

**Trim**
To take the long output of tools out of a Claude transcript that nobody uses, with a marker in place of each. The conversation stays whole and can be
resumed. Its **kept original** is the compressed file from before, with which it can be **put back** for some hours.
- Avoid: compact (Claude's own summary of a chat), truncate, delete.

**Window**
The BeagleTerm application a person looks at: a client that attaches to **session servers** and owns no work itself.
- Avoid: GUI (outside developer docs), app shell.

**Phone client**
The page a paired phone opens to read the **Inbox**, answer **questions** and use terminals.
- Avoid: mobile app, web client.

**Session**
One connection's PowerShell on a **host**, with its folder, variables and history, kept by the **session server** between connections.
The code calls it a session manager (`sm.*`, `SessionManagerInstance`).
- Avoid: workspace, connection (the link to the host, which can drop while the session goes on).

**Live upgrade**
Replacing a **session server** by a newer build while its terminals go on running.
- Avoid: hot reload, restart (a restart ends what runs).

**Compressed output**
Terminal output a **session server** made smaller before it sends it to a **window** that asked for it. Each terminal has a stream of its own.
- Avoid: compressed connection (requests and replies stay as they are), zipped output.

**Output turn**
The right of one **terminal** to send its next piece of output to a **window**, when several wait for the same connection. The terminal typed
in last needs none.
- Avoid: priority, slot.

**Echo prediction**
Showing a typed letter in a **terminal** before its program has answered, where that answer takes long. Never for text the program hides.
- Avoid: local echo (that is the program's host doing it), autocomplete.

**Instance**
One separate set of BeagleTerm data and **session servers** under a name, such as the installed app beside a development build.
- Avoid: installation. The id a session server gets at each start (`InstanceId`) is another thing.

## What a person sees

**Desktop**
A named set of terminals, chats and **panels** with their layout. It belongs to one **host** and is shown as one tab of the **window**.
- States: open (a tab), or detached, which the sidebar lists under "Closed here".
- Avoid: tab (only the strip's button for a desktop), workspace.

**Desktop layout**
A **desktop**'s arrangement as a file in a repository, from which the desktop can be made again.
- States of a terminal made from one: waiting (it shows its command and a Start button), then as any other.
- Avoid: session (Zellij's and tmux's word for a running one), template, profile. The code's `LayoutService` and `DesktopLayout` are about every desktop.

**Close**
To take a **desktop** or a chat out of view while its work goes on. For a desktop the code also says detach.
- Avoid: exit, end.

**Shut down**
To end the work of a **desktop** or of a **session server**, after saying what will end.
- Avoid: close, kill (for one terminal only).

**Terminal**
A shell or program with a screen, owned by a **session server** and known by one id and one name wherever it is shown.
- Avoid: PTY, process (the code's `ManagedProcess` and `process.*`), console.

**Console**
The one place on a **desktop** where commands for any of its machines are typed and their results stay. It is listed first, called "Console" with the machine it points at, and has an icon of its own: a prompt sign.
- Avoid: CLI (the code's and the design's word), command panel, shell (the console has one on each of its machines).

**Spare shell**
A second shell of a **console** on a machine it has a shell on already, left by an older build. It is kept until its history is merged and nothing runs in it.
- Avoid: extra shell, second console.

**Pane**
One area of a **desktop**'s layout, showing a terminal, a chat or a **panel**, or several as tabs.
- Avoid: tile (the code's word for a pane that holds a terminal), split (the act that makes one).

**Block**
One command and its output in a terminal's history, which can be folded, run again or moved to the **dock**.
- Avoid: execution (the code's word), cell, job.

**Sidebar**
The left side of the **window**, which shows everything open on every connected **host** through one of its **lenses**.
- Avoid: rail (the code's word for it).

**Lens**
One of the ways the **sidebar** groups the same work: **Inbox**, Desktops or Projects, and Fleet where there is one.
- Avoid: view, tab.

**Dock**
The right side of the **window**, with a card or icon for each terminal moved there from the current **desktop**, or shown on no desktop.
- Avoid: background tasks panel (removed), right rail, tray.

**Panel**
A page of the **window** beside the terminals, such as git status, checks, a browser or a file. It is bound to what it was opened for.
- Avoid: widget (what draws a command's structured output; the code also uses it for git panels), overlay.

**Allowed site**
A site (scheme, host and port) that the user lets read the clipboard in a browser **panel**. It is the page's real address, never that
of the panel's proxy. The user takes it back in Settings.
- Avoid: trusted site (it says nothing else about the site), clipboard permission (the web view's own, which no site gets).

**Widget**
A drawing of structured output, such as a table, list or chart, in place of plain text.
- Avoid: panel, component.

**Leader key**
The key (`Ctrl+'`) that starts a short key sequence for any command and shows a menu of the next keys.
- Avoid: prefix, chord.

**Status item**
One short entry in the status bar, put there by a program or by a command the **host** runs.
- Avoid: badge (a mark on a terminal's card).

**Action**
A command that a program or a person adds to the **window**'s menus and palette, run on the **host** that offered it.
- Avoid: plugin command, macro.

**What's new**
The list of recent changes a build of BeagleTerm carries, made from the titles of its merged pull requests. In the code: `changelog`.
- Avoid: release notes (written for a public release), update (the newer build itself).

## What needs a person

**Activity state**
What a terminal or chat is doing, as a person needs to know it. One set of five for everything.
- States: `disconnected`, `needs-input` ("Needs you"), `stalled` ("Quiet"), `working`, `ready` ("Idle"); the first that applies wins.
- Avoid: status (what a program says in its own words), health.

**Inbox**
The **lens** that lists what waits for the person on every connected **host**, and what ended unseen.
- Avoid: notification center, review list.

**Notice**
Something a program or agent told the person that stays until they have dealt with it. It belongs to a **project**.
- Avoid: notification (a toast or system message, which passes), alert. "Post" is the code's record behind notices and questions.

**Update notice**
What a deploy push leaves for the open window before it closes it, and the window shows as the update warning. It lives as long as the push waits.
- Avoid: notice alone (that one is kept until the person has dealt with it), shutdown alert (about a **session server**).

**Question**
A **notice** that asks for an answer: a choice, a text or files. The answer goes back to whoever asked. What a **plan** of a backlog item asks is one too.
- Avoid: prompt (what a person tells an agent), dialog.

**Interview**
Several **questions** from one agent, asked in rounds and closed by a summary the person confirms.
- Avoid: survey, form (a **surface** with fields).

**Surface**
Something a program shows beside its terminal: a note, table, chart, form, plan or page, with buttons that report back to it.
- Avoid: panel (one of the places a surface can be shown), popup.

**Page shelf**
Where the **session server** keeps the text of the large pages that **surfaces**, **notices** and **questions** show: in `posts.db`, read
when somebody opens one. A surface **holds** its page there while it is up. The code's type is `PageShelf`.
- Avoid: page cache (nothing else has the text).

**Permission request**
An agent's question whether it may use a tool or change a file, asked in its chat or terminal.
- Avoid: approval prompt, consent (another client asking to act on a terminal).

**Proposed change**
The lines a **permission request** would add to and remove from a file, compared with the file as it is.
- Avoid: preview, patch.

**Changes of a chat**
Every file an agent's **chat** changed as far as the agent reported it, each with all its edits as one change, against the file as it is
now. What a command changed is not among them, and the list says so.
- Avoid: thread's changes (what a thread's folder has that its start had not), working tree.

**Agent's plan**
What an agent intends to do, handed over in its **chat** for approval before it changes anything.
- Avoid: plan alone where the **plan** of a backlog item could be meant, proposal.

**Command approval**
A switch of each host, off until the user turns it on: BeagleTerm answers Claude's permission requests for Bash commands in its terminals. What
is on the **blocklist** is not run: the user is asked, or Claude is refused with **advice**, what to do instead. Not a *permission level*,
which is an `/acp` chat's, and nothing to do with *agent commands*, the slash commands.

**Permission level**
How much an agent chat may do without a **permission request**, from asking each time to Allow all.
- Avoid: permission mode (Claude Code's own setting).

## Agents and their work

**Agent**
A coding program that works from prompts, such as Claude Code or Copilot CLI, in a **chat** or a terminal.
- Avoid: assistant, bot, AI.

**Chat**
A conversation with an **agent** in its own **pane**, owned by the **session server**.
- Avoid: session (the agent's own conversation id is one), overlay.

**Conversation**
What an **agent** and the user said, under an id of the agent's own. It outlives the program: another terminal can resume it. Its id can change as it goes
on (Claude's `/clear`); those before are its *earlier ids*.
- An **open panel** has it while its terminal or chat runs, a desktop has that, or BeagleTerm can bring it back.
- Avoid: session, thread (in BeagleTerm's own texts).

**Draft**
What the user has written in a **chat**'s message box and not sent. It is kept until it is sent or deleted, or the chat is closed.
- Avoid: unsent message, pending message (a **chat**'s queue holds those that were sent).

**Prompt history**
What the user sent to **agents** in one folder of one **host**, walked and searched from the message box.
- Avoid: command history (the lines typed in a terminal), transcript.

**Chat phase**
What a **chat** can do now, said in its header: starting, ready, working, refuses, not ready or ended. The code's type for a Claude chat is
`ClaudePhase`.
- Avoid: status (the header's words for it), state (working, stalled or needs you, which every terminal has too).

**Refusal**
A **message** to Claude that it did not take, because it is signed out or its usage limit is reached. The message is the first in the
**chat**'s queue again, which waits for a sign-in on the chat's **host** or for the limit's end. In the code `ChatRefusal`.
- Avoid: failed turn (one that went wrong at its work), error.

**Thread**
A message of a **chat** that runs as separate work, in a chat and folder of its own.
- Avoid: task, subagent (made by the agent itself).

**Tool call**
One use of a tool by an **agent**, shown in its **chat** where it happened as a line that opens to the change, the command with its
output, or the file. The code's entry is `ToolCallEntry`.
- Avoid: action, step, activity (what a terminal or chat is doing).

**Subagent**
An **agent** that another one starts for a part of its work, and that reports to it. Its **tool calls** are shown under the one that started it.
- Avoid: child, worker, task (a **backlog**'s).

**Passing line**
A line of an **agent**'s output that is only of use while it is written: a piece of an answer. A **window** that watches gets it; the
**transcript** and the replay do not. The others are lasting lines. So is each prompt of the user's to Claude, which the **session server**
writes there itself: Claude does not repeat it.
- Avoid: partial message (what Claude Code calls it), delta.

**Transcript**
The kept record of a **chat** or **session**, which outlives a restart and is never deleted for age or size. The code's entry to a **chat**'s is
`ChatRecord`.
- Avoid: log, history (the list of commands).

**Stamp**
The id and the time the **session server** gives each entry of a **chat** as it writes it to the **transcript**. The window shows the
entry under both, live and read back alike. The code's type is `ChatStamp`; the window's is `RecordPoint`.
- Avoid: message id (the agent's own), arrival time.

**Page**
A stretch of a **chat**'s **transcript** that a window is given at once: the newest when it opens, the one in front of it as the user
scrolls up. Its **cursor** says where in the transcript the next older one ends.
- Avoid: chunk (a piece of the CLI's output), batch.

**Gap**
The entry that stands in a **chat** where the **session server** could not write a part down.
- Avoid: truncation, dropped output.

**Resume**
To go on with work that a restart of the **session server** ended, from what it recorded.
- Avoid: reattach (going back to something that still runs), restore (bringing back the layout).

**Template**
A named agent role on a **host**: the command that starts the agent and the instructions it starts with.
- Avoid: profile, persona.

**Message**
Text one terminal's program sends to another's mailbox, on the same or another **host**.
- Avoid: notice (addressed to the person), event.

**Input box**
Where an agent's terminal takes the next line for the agent. While a dialog, permission prompt or question stands in its place, nothing is typed by itself: a **message** waits in the mailbox until the box is back.
- Avoid: prompt (also the agent's own question), composer.

**Project**
What terminals, **notices**, tasks and runs are grouped by: a git repository on any number of **hosts**, or a folder a person pinned.
- Avoid: repository (its code), workspace.

**Goal**
Something the person works towards, with an optional day, that pieces of work of any **project** can be under.
- Avoid: milestone, epic.

**Backlog**
The work a **host** has queued for new agent terminals, grouped by **project** and ordered by the person.
- Avoid: task list, job queue.

**Backlog item**
One prompt in the **backlog**, which starts a new agent terminal when it is ready and there is room.
- States: `entered`, `ready`, `starting`, `running`, `finished`, `failed`.
- In the window's texts it is a *task*, the person's word for it; the code and the commands keep this one.
- Avoid: job, ticket.

**Task picture**
The **backlog items** of one **project** or of all as boxes, with a line for each wait, and the same as a list. The daemon works it out
(`backlog.graph`, `BacklogTaskGraph`), and a window only places it.
- A wait is for a *result* (the other item's work must be on main) or for *files* (both change the same ones).
- Avoid: board, dependency tree.

**Chain**
Backlog items that wait for each other's results one after another. The one marked in the **task picture** holds up the most.
- Avoid: critical path (nobody measured the times).

**Kind (of a task)**
Fix, feature, refactoring and so on: what the tracker said, else the word before the colon of the title, else other. In the code: `TaskKinds`.
- Avoid: type, category, label.

**Proof**
What the agent of a finished **backlog item** hands in to show its work: a video, a presentation, an executive report, or the facts for a press
release. It is *missing* while something that was asked for is not there; the user *accepts* it or *sends it back*.
- Avoid: evidence (what a claim in a text points to), deliverable, attachment.

**Draft**
A text a model wrote from **proof**: the press release of a task, or the *summary* of a project over a time. It is being written, *unwritten*,
*unreviewed* or *reviewed*, and it stays a draft: BeagleTerm sends it nowhere. In the code: `ProofDraft`.
- Avoid: article, announcement; report (that one the agent hands in).

**Plan**
What a **backlog item** will change, needs and waits for, written before it may start.
- Avoid: spec, estimate.

**Put back**
Said of a **backlog item** the person holds: it does not start until they let it go on, and may never come. What depends on it waits behind it.
- Avoid: paused (a project or the whole backlog), held (also said of an item on its way to another **host**).

**Released file**
A file of its **plan** that a started **backlog item** let go of, because it will not change it (any more). Changed after all, it is held again.
- Avoid: freed file (all files of an item whose work is on main), dropped file.

**Base branch**
The branch the work of a **backlog item** starts from and ends on, where that is not the repository's default. Named by the item or its **project**.
- Avoid: target branch, main (unless it is the default).

**Background fetch**
The one download a **host** runs in a repository to bring the remote's branches here for the **backlog**. It goes on when whoever asked no longer waits
("still being fetched"), and waits longer after each failure. In the code: `BacklogFetch`; a branch that failed more than once in a row is a `FetchTrouble`.
- Avoid: sync, pull (that changes a worktree), poll.

**Young agent**
One that started less than five minutes ago. The processor does not show yet what it will use, so the **backlog** counts it at what agents on
this **host** usually use. In the code: `BacklogCpuRoom.YoungFor`, `BacklogAgentUse`.

**Folder reading**
What git last said of the files in a **backlog item**'s folder that are not committed, and when. It is *stale* once there is a reason to read the folder again. In
the code: `FolderReading`, kept by `WorktreeFiles`.
- Avoid: snapshot, scan, cache.

**Agent slot**
Room for one working **agent** on a **host**. An agent that only waits can give it up and keep its terminal.
- Avoid: seat, worker.

**Not begun**
Said of a running **backlog item** whose **agent** has reported no work since it started: it stands at a page of its own (first run, trust, sign-in,
a used-up limit) that only the user gets it past. The item stays `running` and keeps its **agent slot**.
- Avoid: stuck, stalled (an agent that worked and went silent), blocked.

**Closing word**
What the **agent** of a **backlog item**, or the person, says of how it ended: its task is solved, or it was given up. Said with `bctl backlog done`. The code
keeps it as `LandingSaid` and `Unsolved`, and judges it in `BacklogClosingWord`.
- Avoid: result, exit status, close (that is the terminal's).

**Refused step**
A tool call of a **backlog item**'s **agent** that its own permission check refused. It may still be to do, so merged work does not stand in for the
**closing word** until that is given or the person types a prompt. In the code `BacklogRefusedStep`.
- Avoid: refusal (a **chat**'s message that Claude did not take), failed step, blocked.

**Ended without closing**
A **backlog item** whose **agent** ended and gave no **closing word**, with no merged work to show either, or with a **refused step**. It was reminded twice if it could be. Its task is
neither done nor given back until somebody says how it ended, or reopens it. In the code: `BacklogSilence`, `IsUnclosed`; on the wire `unclosed`.
- Avoid: abandoned, orphaned, failed.

**Close (of a backlog item)**
The end the daemon gives a finished **agent**'s terminal once nothing needs it. Until then the item says what keeps it open.
- States: `keptOpen`, `closing`, `closed`.
- Avoid: kill, reap, expire.

**Reopen (of a backlog item)**
A finished item goes on in the conversation and the folder it had, in a new terminal. "Try again" is the other act: it starts the task anew.
- Avoid: resume (it lets a paused backlog go on), restore.

**Prompt hold**
The word of a terminal's **agent** that it needs something only the user can do at its prompt. It stands until the user has typed there, and keeps the terminal from its close.
- Avoid: block, wait.

**Agent setup**
BeagleTerm's tools written into an **agent**'s own settings, with the user's yes: on the card that asks once, by the agent's switch in
Settings > Add-ons, or with `bctl agents setup`. An agent that gets the tools for one start needs none.
- Avoid: install, registration, integration (the code's `AgentIntegration` is one agent and whether it is set up).

**Agent shim**
The small program with an **agent**'s name that stands first on a **terminal**'s PATH and starts the real one with BeagleTerm's tools.
- Avoid: wrapper, proxy.

## Runs and long-lived programs

**Operation**
A command the **session server** runs for a program, which goes on after that program ends and keeps its result.
- Avoid: background task, job (a PowerShell job).

**Job**
An **operation** seen with what it writes: it has a temporary folder of its own, and for each way it can end a handler that keeps its output or removes it.
- Avoid: PowerShell job, for which say so in full.

**Ending**
One of the eleven ways a **job** can end, such as passed, crashed or lost.
- Avoid: exit status (only a number), state.

**Check**
A build, test run or lint that BeagleTerm recognised, with the **findings** it reported.
- Avoid: CI run (one that runs on the code's host), test result.

**Finding**
One thing a **check** reports: a failed test, or a message with its file and line. It is a result, never a failure of BeagleTerm.
- Avoid: error (something that kept a run from finishing), diagnostic.

**Round**
One rebuild or rerun inside a **check** that goes on watching, with the **findings** of its own. A check that runs once has one.
- Avoid: cycle, pass (a check's good result), run (the whole check).

**Service**
A program of the person's own that the **session server** keeps running by a rule and starts again after a restart.
- Avoid: daemon, background job.

**Add-on**
A program that is part of someone's BeagleTerm setup and is kept running as a **service** is, such as a status bar feed.
- Avoid: plugin (a package of skills and tools for an agent), extension.

**Fleet**
The **machines** a person's builds, tests and agents share.
- Avoid: cluster, pool.

**Lease**
One holder's turn on a **machine**, for a limited time. Others wait in line.
- Avoid: lock, reservation (room booked before a run starts).

## What is joined to what

The design is in [process-model/DESIGN.md](design/process-model/DESIGN.md), sections 4.3 to 4.14; the code follows.

**Part**
Anything a **connector** can join: a **terminal**, **chat** or **panel**, or a place such as a file or the **notices**. It has **outputs**, **inputs** or both.
- Avoid: node, endpoint, block (a command and its output).

**Output**
Something a **part** gives, under a fixed name: `build:findings` is what the checks in the terminal `build` report. It gives lines of text, or
records with named fields. Alone, "a terminal's output" is still all that it prints.
- Avoid: port (a network port), pipe (in the code, a process without a terminal), stream.

**Input**
Something a **part** takes, such as a **message** to an **agent**, rows of a table or lines of a file.
- Avoid: port, sink, target. What a person types is the **input box**'s or the terminal's.

**Connector**
One **output** joined to one **input**, with the **filters** between them. The **session server** of the output's **host** keeps it and runs it.
- States: `asking` (waits for the user's yes), `active`, `resting` (an end is missing or not clear), `paused`, `stopped`.
- Avoid: rule, automation, route, link. A connector of an AI account (Gmail, Slack) is another thing: say "account connector".

**Filter**
One step of a **connector** that keeps, drops or changes a record. What it drops was **held back**, and is counted.
- Avoid: matcher, condition, rule. The filter of a grid or list only hides rows there.

## Access

**Secret**
A key or password kept in Settings > Secrets, given to a command on an allowed **host** and never shown.
- Avoid: credential (also a sign-in), variable.

**Vault**
The encrypted store of the **secrets**, opened by the computer's own sign-in.
- Avoid: keychain, wallet.

**Recovery key**
The key a person keeps elsewhere, which opens a backup of the **vault** on another computer.
- Avoid: master password, backup code.

**Connection profile**
The saved settings for reaching one **host**.
- Avoid: bookmark, account. A browser profile belongs to an AI account.

## Words with two meanings

- "Session": alone, it is the entry above. An agent's conversation is a **chat**; a signed-in SSH or WinRM link is a connection.
- "Workspace": only the scheme for SSH hosts. What a person arranges is a **desktop**; what they work on is a **project**.
- "Close" and "shut down": the first keeps the work, the second ends it. A button never says one and does the other.
- "Task": on the planning pages a **backlog item**. Elsewhere a branch with a worktree in the **window**'s task list, or an entry of an outside tracker, which the pages say is the tracker's.
