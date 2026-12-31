# Separate requests get their own thread (`/claude`)

Status: decided 2026-12-23: direction B (§5), every part of §6 in the first version, Sonnet as the judge. Built so far: steps 1 to 6 of §6. §4.1 to §4.5 say how they work in the code.

## 1. In short

- **It is worth doing, for a smaller reason than hoped.** About 1 message in 4-5 starts something unrelated. With perfect sorting, a long chat would read roughly 25-35% fewer tokens. With the judge we measured, the figure is about 10%.
- **The judge should answer one question: "here or new?"** Asked to also pick among existing threads, it was wrong more often than right.
- **Only a message that is waiting may move by itself.** Those moves cost no time, and Undo is free until the thread starts. A message to an idle chat is sent at once, as today; the user can get a hint while typing.
- **Every thread works in its own copy of the project** (a git worktree). The chat keeps the project folder.
- **Recommended: B (moves by itself) plus A's typing hint**, built from the manual button up, so each step is useful without the judge.

## 2. What we measured

Read-only, on recordings from one machine. Message text went only to the model provider already in use. **Everything here is an estimate:** two samples (288 and 231 judged messages) from long sessions of one user, with a large model's labels as the truth and no human check.

| Question | Result |
|---|---|
| Messages typed while a turn runs | 632 of 3,174 (20%) |
| Start something unrelated | 60 of 288 and 60 of 231 (21% and 26%); a second labeller said 15% on the first sample |
| Go back to an earlier thread | 39 of 288 and 27 of 231 (12-14%) |
| Two labellers agree on "new or not" | 267 of 288 (93%) |

**Judges.** The rules in §3.2 run first; the judge sees the rest.

| Judge | Moves it made | Right | Should have stayed | Went back to an older thread | New requests caught | Time, median / 90% | API price each |
|---|---|---|---|---|---|---|---|
| Haiku, "which thread?" (sample 1) | 49 | 22 | 17 | 10 in a wrong place | 11 of 60 | 3.4 / 5.2 s | $0.0016 |
| Haiku, "here or new?" (sample 2) | 13 | 11 | 1 | 1 | 11 of 60 | 2.7 / 3.6 s | $0.0014 |
| **Sonnet, "here or new?" (sample 2)** | 33 | **29** | 2 | 2 | **29 of 60** | 3.1 / 6.6 s | $0.027 |

- "New requests caught" counts right moves over the 60 messages the labels call new. For "which thread?", right includes a right older thread, so its two columns do not add up.
- Models: `claude-haiku-5-5` and `claude-sonnet-5-6`. The second question was written after sample 1 and tried once on sample 2, whose messages it had not seen.
- 29 of 33 means the true rate is probably between 73% and 95%.
- Of Sonnet's 33 moves, 8 were typed while a turn ran, and all 8 were right. That is too few to promise anything.
- The rules kept 100 of 231 messages here without a judge. They also held back 16 of the 60 new requests. That is the price of never splitting off an answer.

**Tokens (simulated).** Each labelled thread was replayed with its own context, starting at 61,000 tokens (the median first call). The simulator shows 3-4% "saved" with no split at all, so subtract that.

| Input tokens saved, after subtracting | Sample 1 | Sample 2 |
|---|---|---|
| Every message in its right thread | 23% | 35% |
| Sonnet's moves, all accepted | not run | 12% |
| Sonnet's moves, only messages that were waiting | not run | 2% |

- So **moving only waiting messages saves waiting time, and hardly any tokens.** The token saving comes from the typing hint.
- Most of these are cached reads, which cost less than fresh input. The judge's own cost is not subtracted.
- In the largest session most context came from background-task notices and agent messages. Splitting the user's messages does not touch those.

**Memory.** A new idle chat takes about 173 MB. Seven smaller running ones took 149-374 MB each; the largest took 2.1 GB. Threads therefore **add** memory while they run. Memory falls only if finished threads stop and the long chat stays shorter. We have not measured the second part.

## 3. How it works

### 3.1 When a message can move

| Situation | What happens |
|---|---|
| The chat is idle | Sent at once. Never judged after sending. |
| A turn is running | It joins today's queue. The judge looks at it meanwhile. "New" moves it (B) or marks it (A). |
| The turn ends before the judge answers | It is sent here. The late answer is dropped. |
| The user is still typing (optional hint) | After a 1 s pause the judge looks at the draft. The hint says "Alt+Enter runs it in its own thread". Enter still sends here. |
| Alt+Enter, or the button on a waiting message | Moves with no judge. |

### 3.2 What always stays

No judge is asked, and the message stays, when:
- the agent has an open question or permission prompt, or its last message ended with a question;
- it has four words or fewer, is a slash command, or has an attachment;
- it starts like an answer or correction ("yes", "no", "actually", "also", "that"…);
- it was edited, sent with Interrupt, or brought back by Undo;
- an earlier message in the queue has not been settled yet. The judge takes them in order.

The word list is English. Other languages rely on the judge until the list grows.

### 3.3 The judge

- **Sees:** the new message, the chat's last four user messages (200 characters each) and the end of the agent's last message (400 characters). No transcripts, files or tool output.
- **Answers:** `here`, `new` with a short title, or `unsure`. Anything but a clear `new` stays.
- **"An existing other thread" is not automatic in the first version.** The judge sent 15 messages to other threads that belonged here. The user can type in the thread itself. Revisit with a better measurement.
- **Model:** Sonnet by default, Haiku as a setting. Haiku costs a twentieth but finds one new request in five; Sonnet finds about half.
- **Provider (decided):** the judge is a small wrapper around a command-line tool the user is already signed in to, so a subscription pays for it. `claude` comes first. OpenAI and Google models join the same way, through their own CLIs, or through an API where the subscription covers it. Each one is measured before it is offered.
- **Runs** like the summarizer: the user's own `claude -p`, no tools, no saved session, an empty folder, message as data on stdin. One at a time per chat, stopped after 10 s. Three failures in a row switch it off for 10 minutes, and the chat header says so.
- A message that says "send this to a new thread" can at worst cause a move. The judge has no tools.

### 3.4 What a new thread starts with

- The user's message, word for word.
- The same host, model, permission level and project; its own copy of the folder.
- One short note: which chat it came from, that it works in a copy made from the last commit, and that it should ask if something is missing.
- No history from the chat. If the message needed it, that is a wrong move, and Undo is the answer.

### 3.5 Seeing and undoing a move

- The message stays visible where it was typed, as "Runs in its own thread: *title*", with its state and **Undo**.
- **Before the thread's agent has the message:** Undo puts it back in its place in the queue. It is not moved again.
- **After:** the button says **Stop and send here**. The thread stops, its copy is kept, and the message goes to this chat. Work already done can exist twice, so the label says what happens.
- **Off switch** in the chat header: Ask me · Move by themselves · Off. It is remembered per project, with a default in Settings.

### 3.6 Keeping agents apart

- **The chat keeps the project folder. Every thread gets its own git worktree and branch**, through the backlog's `BacklogWorktrees`. A thread never gets the folder, even when the chat is idle.
- The copy starts at the last commit. If the folder has uncommitted changes, the card says "without your N uncommitted files".
- **Not a git project:** nothing moves by itself, and a thread is refused with the reason: its own chat works in the folder, and there is no copy to give it.
- **The backlog counts chats and threads (built):** an item starts in the project folder only when no agent works there, whoever started it; otherwise it gets a copy, or waits when the project is not in git (`docs/design/backlog/DESIGN.md` §5.1). A thread's copy is never taken for the project's own folder.
- A copy is not a wall. An agent allowed to edit anywhere can still write to the original by its full path. The sandbox work in `agent-isolation.md` closes that.
- Copies are removed only when nothing is uncommitted or unpushed, by the backlog's existing rule.

### 3.7 Results

- When the thread's turn ends, a card in the chat shows its last message, changed files and branch, with **Review changes** and **Tell this chat**.
- "Tell this chat" adds two lines to the *next* message the user sends. It never starts a turn, so it costs almost nothing.
- Nothing merges by itself. A thread that needs the user shows up in the Inbox like any chat.

### 3.8 Limits and memory

- **Two threads at once per host**, beside the chat, as a setting. They count together with backlog items, and the backlog's capacity check applies.
- With no room, the message stays in the chat's queue and says why. There is no second waiting line.
- **As built.** The count is the backlog's (`BacklogService`, `IThreadSlots`), and so is the setting: `max-running` in `backlog.kdl`; without it, the machine's room and the AI accounts decide. A message takes its slot before its folder is made, and the thread's process keeps it until it stops. A stopped thread takes one again before it starts. Whoever waits asks again when a slot is freed and every 15 seconds, first come first served, and before the backlog's next item, because the user is waiting for it. Undo sends a waiting message in the chat it was typed in.
- A finished thread holds its slot until it is stopped, 2 minutes later. One that has to stay up gives its slot back, as a finished backlog item does, and so does one that has only waited a while for the user or for work on another machine. A thread the user starts again by hand counts, but is never refused.
- **A restart changes no slot.** What is known of a thread's rest (what it is, since when, whether its slot is free) is kept in `backlog.db` (`thread_slots`), by the process its CLI runs as, one row a thread. The next session server counts from there as soon as it has the terminal, and a grace under way goes on. A thread whose terminal it takes over late, after a crash, keeps its row until then. The row goes when the thread works, is stopped or ends, or when its state can't be established: then it holds its slot. It is not believed either when the server that hands the terminal over did not keep it (an older build, or one that lost its place to another): the thread may have worked since. Model: [thread-slot](../states/thread-slot.md).
- **A finished thread stops after 2 minutes**, using the backlog's `BacklogSlotRule`: finished by the agent's own word, nothing running, nothing asked. Its transcript and resume record stay, and a new message starts it again with `--resume`. This needs a "stop but keep the record" path, because `process.kill` discards the record.

## 4. Safety

The session server owns the move, in `ChatQueueService`; the window shows it. The rule is one sentence: **a message still marked as moving was sent by nobody.**

1. The message is marked `moving` in the chat's queue, on disk, and stays in its place.
2. Its folder is made. A window starts the thread's agent there.
3. Holding both queues, the server saves the message in the thread's queue, takes it out of the chat's queue on disk, and only then sends it.

So every way a move can stop puts the message back where it was: a crash, a folder that could not be made, an agent that did not start, a window that went away, Undo. After a restart the chat's copy counts and a copy left in the thread's queue is removed. A message caught mid-send stays "Delivery uncertain" and is never replayed, as today.

**Invariants**
1. **Sent once:** no message reaches two agents, except by the user's own "Stop and send here".
2. **Never lost:** a typed message is always in a queue, with an agent, or marked uncertain.
3. **In order:** within one chat or thread, messages are sent in the order typed. Undo is the exception: a message sent meanwhile stays sent.
4. **Never waits for the judge:** sending checks only whether the turn is over.
5. **Unsure stays:** no answer, a late one or an unclear one moves nothing.
6. **One agent per folder**, for threads and backlog items.

**Statewalk.** [`chat-thread-race`](../states/chat-thread-race.md) holds 1 and 2 against the real queue and its real files, with a pause point between the two saves of step 3, where an Undo or a restart can land. Its unprotected variant sends as soon as the thread's queue has the message, and fails as it should: after a restart the chat sends it again. `ChatThreadMoveTests` cover 3. [`chat-judge-race`](../states/chat-judge-race.md) holds 4 and 5: a turn that ends, an edit or a move may come before the judge's answer is dealt with, and the answer then touches nothing. Its unprotected variant marks an edited message, and fails as it should. [`backlog-folder-race`](../states/backlog-folder-race.md) holds 6.

### 4.1 Started by hand, as built

- **Asking.** Alt+Enter, or "New thread" on a waiting message, sends the queue op `thread`. The other ops are `threadUndo`, `threadBack` ("Stop and send here") and `threadHide`. `/acp` chats refuse them.
- **Folder.** `.worktrees/<repo>-thread-<id>` beside the project, on the branch `thread/<id>`, made as the backlog makes its own. The agent starts at the same place in it as the chat has in the project. Every request gets a new folder. A folder nobody used is removed if nothing in it would be lost.
- **Not a git project.** Refused with a plain message for now; the wait in §3.6 comes with step 4.
- **Starting.** The window that asked sends an ordinary `process.spawn` with `threadOf` and `threadItem`. The daemon picks the folder and builds the command line from the chat's own flags, at the model and permission level the chat has now, plus the note of §3.4. Two windows cannot both start it: the second gets `thread-gone`. If no window starts it within 2 minutes, the message goes back and the queue says why.
- **Lists.** The chat keeps its threads in a small file (transcript kind `threads`). They ride on the queue the window already gets. The list is what the user sees; it never decides a send.

### 4.2 The result, as built

- **Reading it.** When a thread's turn ends, the daemon takes the last message from the CLI's own `result` line (secrets redacted, cut at 2,000 characters) and asks git what differs from the commit the copy started at, new files included. While the thread works again, the old result is not shown.
- **Review changes** sends `process:thread-diff`. The daemon reads the folder it recorded for that thread, never one the window names, and cuts the diff at 1 MB.
- **Tell this chat** is the queue op `threadTell`. It sets a mark. The lines are written when the next message is sent, from the newest result, so they are never out of date. The user's message is shown without them. A slash command goes as typed, and the result waits for the message after it. A thread hidden meanwhile is still told, then forgotten.
- Results are kept with the list of threads, so they survive a restart.

### 4.3 Stopping and resuming, as built

- **When.** Two minutes after a thread is finished by `BacklogSlotRule`: the agent said so, nothing runs, nothing is asked, nothing waits in its queue. Anything unclear leaves it running. Only threads are stopped, never the chat they came from.
- **How.** Under the queue's own gate, so no message is on its way to the CLI at that moment. The CLI ends; the transcript, the resume record, the folder and the queue stay.
- **The next message** goes into the thread's queue. The daemon then starts the CLI again with `--resume`, under the same process id, sets the model, effort and permission mode the user had chosen, and sends the message once the CLI has answered. The CLI says nothing until it is spoken to, so the daemon asks (`initialize`); a conversation that cannot be resumed ends without an answer.
- **If it does not start** within a minute, the message stays in the queue, the chat says so, and Continue tries again. If nobody can say whether it started, only Continue starts it again. When that Resume has to wait for room and its message is removed meanwhile, the next message needs a new Resume ([thread-wake](../states/thread-wake.md)).
- **States** (`process.rest`): `stopping`, `resting`, `waking`, then gone. A window that still shows the chat goes on in place. A reloaded one opens it on the kept transcript and attaches when it starts.
- **Typed while it stops:** the direct write is refused with the code `resting`, and the window puts the text in the queue.
- **One CLI per conversation.** While a thread is being stopped or started, another start that resumes the same conversation is refused. While it is stopped, such a start takes the conversation over and the thread chat ends.
- **A stopped thread is not kept across a daemon restart or live upgrade.** That it is stopped is only in memory (the slot of a running one is kept, §3.8). After a restart the thread is an ordinary recovered chat with its Resume. A chat taken over by a live upgrade is not stopped, because the new daemon does not know which settings were changed in it.

### 4.4 The judge, as built

- **What it does now.** It puts a mark on a waiting message: "Looks separate: *title*", with **New thread** and **Keep here**. Nothing moves and nothing waits: with neither pressed, the message is sent here when its turn comes.
- **When it is asked.** After each queue op and each turn end, about the first waiting message nothing is known of, while a turn runs. Never where no thread could start: outside git, in a repository without a commit, or in an `/acp` chat.
- **What it knows of the chat.** The daemon keeps the last four user messages and the end of the agent's last text in memory while the CLI runs. Queued messages ahead of the new one count too, unless they are marked. In a chat with no known messages (after a restart) nothing is judged until the next one is sent.
- **An answer is for one question.** The question is asked outside the queue's lock. Sending, editing or moving the message takes the question away, and its answer is then dropped. A message the user decided about, and one that came back from a move, is not judged again.
- **Limits.** One question at a time per chat, two per host, 10 s each. After three failures in a row it rests for 10 minutes, and the chat's header says until when.
- **Settings**, in the session server's environment: `BEAGLE_THREAD_JUDGE=off`, and `BEAGLE_THREAD_JUDGE_MODEL` (default `claude-sonnet-5-6`). No `claude` on the host means no judge.
- **What leaves the host.** Up to 8,000 characters of the message plus the talk of §3.3, with the daemon's stored secrets redacted, to the provider the user's `claude` is signed in to.
- **Counts** are in `thread-judge.json` in the data directory of the chat's host. Numbers only: `judged`, `marked`, `accepted` (moved after a mark), `kept`, `ignored` (sent here with the mark on), `undone`, `missed` (moved by hand though the judge said no). Nothing sends them anywhere.

### 4.5 Moving by itself, as built

- **The choice** (`ask`, `auto`, `off`) is the project's, in `thread-judge-modes.json` in the data directory of the chat's host, keyed by the project registry's key. A project without one follows the window's setting (`settings.claude.threads`, sent on `sm.connect`), else `ask`. The daemon decides with the choice as it is when the answer arrives.
- **The move** is the one of §4.1, started by the daemon. The queue's `auto` field carries the title, and the window that holds the chat opens the thread's chat. A second window is refused, as for a thread started by hand.
- **When it cannot be made,** the message is sent here as if it had never moved: no room, no folder, or no window that opened the thread within 2 minutes all end in a mark on the message. The queue does not pause, because nobody asked for the move.
- **Undo** counts as `undone`, and the message is not judged again. `moved` counts the moves.
- **Statewalk.** [`chat-auto-move-race`](../states/chat-auto-move-race.md): the answer against the turn's end, an edit, a move by hand and the switch; then Undo and a failed folder, each with the turn running and ended.

### 4.6 Resuming an earlier conversation, as built

- **Asking.** `/resume` in a `/claude` chat, Resume on an empty one, or `/claude --resume` at the prompt lists the project's conversations, newest first: those of its main folder and of all its worktrees, also removed ones. Words after `/resume` search; an id goes straight to that conversation. `/claude --continue` takes the newest one of the folder itself, as Claude's own does. A thread is shown under the chat it came from.
- **Where it runs.** The session server on the conversation's host reads and starts everything, so WSL and SSH work the same (`claudeconv.list`, `process.claudeResume`). It reads only Claude's own projects folder, also a moved one, and only the start and end of each file (`claudeconv.preview`: the last messages of one). An older conversation can therefore be found by its title, first message, folder and branch, not by what was said in it.
- **Resuming** opens a chat of its own with the earlier messages, in the conversation's own folder. The chat that asked stays as it is; one in which nothing was ever said is closed.
- **It counts as resumed only when its CLI answers.** One that ends, stays silent or names another conversation is ended, the list stays open and says so. A fresh conversation is never shown in its place.
- **Already open.** The window goes to the chat or terminal that has it, also on another or a detached desktop. A thread at rest is gone to as well; its next message starts it (4.3).
- **The folder is gone.** Nothing starts until the user chose: make the worktree again if its branch still exists and is free, go on in the project's folder, or a copy. The choice is remembered for that conversation.
- **A copy** (`--resume <id> --fork-session`) goes on in a new worktree and branch, made as a thread's (4.1), and takes one of the shared places. The original stays as it is. A later restart of the copy resumes the copy.
- **A copy in the same folder** (`folder: "fork"`) is the same without a worktree and a place: the user shares the folder knowingly.
- **A name** the user gives (`claudeconv.rename`) stands before Claude's title in the list and is searched with it. Claude's file is never written.
- **What is remembered.** Claude's files do not say which chat a thread came from, that a folder was chosen, or the user's name for it. The daemon keeps that beside its transcripts, one small file per conversation. If it is missing, the thread is listed without its parent.
- **States:** [`claude-resume-list`](../states/claude-resume-list.md), driven against the daemon.
- **Not covered.** A window's own Restart on a conversation that another chat has open is not checked, as before.

## 5. Three directions

| | A · Ask first | B · Moves by itself | C · Side by side |
|---|---|---|---|
| A waiting separate request | Marked; one press moves it | Moves; one press undoes | Same choice as A or B |
| Before sending | Hint, Alt+Enter | Alt+Enter (hint can be added) | A "To" box, already filled in |
| A wrong judge costs | A useless hint | A press on Undo, a started copy | A message sent to the wrong place if "To" is missed |
| Screen space | Little | Little | A second column |

**Recommendation: B with A's hint.** B removes the wait without asking; the hint is where the tokens are saved. C puts the judge's guess in the path of every Enter, which is the riskiest place for a judge that is wrong about 1 time in 8.

## 6. Small PRs, each useful alone

1. **New thread by hand (built):** Alt+Enter and a button on a waiting message; own worktree; the safe move, Undo, and the statewalk model with its driver.
2. **Result card** and "Tell this chat" **(built)**.
3. **Finished threads stop** and resume on the next message **(built)**; the shared limit **(built)**.
4. **One agent per folder**, shared with the backlog, with its model **(built)**.
5. **The judge in "Ask me" mode (built):** marks waiting messages. Counts moves, undos and misses on this machine only.
6. **"Move by themselves"**, the off switch, and the pause after failures **(built)**.
7. **The typing hint (built):** a switch of its own in Settings, off by default.
8. **Resume an earlier conversation**, or a copy of it in a new worktree **(built)**.

Before 6 becomes the default, read the counts from 5: at least 50 judged moves, with 9 in 10 accepted.

## 7. What other tools do

Undated pages were read on 2026-12-23. We found no mainstream coding tool that moves a typed message by topic. Not finding one is not proof.

- **Warp** comes closest: it notices a topic change and suggests a new conversation ([docs](https://docs.warp.dev/agents/local-agents/interacting-with-agents.md), undated).
- **Claude Code** 2.1.357 (2026-12-23, [releases](https://github.com/anthropics/claude-code/releases/latest)): `/btw`, `/branch` and `/fork` by hand ([sub-agents](https://code.claude.com/docs/en/sub-agents), [sessions](https://code.claude.com/docs/en/sessions), undated). Background sessions make a worktree before editing, and finished ones stop after about an hour ([agent view](https://code.claude.com/docs/en/agent-view), undated).
- **Codex CLI** 0.180.0 (2026-12-23, [releases](https://github.com/openai/codex/releases/latest)): `/side` and `/fork` by hand ([commands](https://learn.chatgpt.com/docs/developer-commands.md?surface=cli), undated); worktrees in the app ([docs](https://learn.chatgpt.com/docs/environments/git-worktrees), undated).
- **T3 Code** 0.1.17 (2026-12-19): fork from any finished run and merge context back ([0.1.0 notes](https://github.com/pingdotgg/t3code/releases/tag/v0.1.0), 2026-10-15).
- **Cursor** ([changelog](https://cursor.com/changelog), 2026-12-07): side chats that can be mentioned in the parent ([docs](https://cursor.com/docs/agent/overview.md), undated).
- **Zed** 1.33.0 (2026-12-16): parallel agents, advises a worktree ([docs](https://zed.dev/docs/ai/parallel-agents.md), undated).
- **Conductor** 0.107.1 ([changelog](https://www.conductor.build/changelog.md), 2026-12-21): a fork carries the changes and a chat summary ([0.25.6](https://www.conductor.build/changelog/0.25.6-multiple-git-repos-fork-workspaces), 2025-12-10).
- **VS Code** 1.151 ([updates](https://code.visualstudio.com/updates), 2026-12-15) warns that separate conversations do not separate file changes ([docs](https://code.visualstudio.com/docs/agents/run/sessions/manage-sessions.md), undated).
- **Devin Desktop** 3.18.2 ([changelog](https://docs.devin.ai/desktop/changelog), 2026-12-21): Enter steers, Ctrl+Enter queues, "send as fork".
- **Small projects do route by topic:** [branchy-chat](https://pypi.org/project/branchy-chat/) 0.6.0 (2026-12-05), rules first and a model only when unsure; its own figures are 81-84% right with two mixed topics and 45-53% for going back to an old one. [Magos #105](https://github.com/magos-ai/magos/issues/105) (2026-12-06) is an open design with a link left behind, Move and Undo.
- **Research** finds the same difficulty: the best system rebuilt 45% of mixed conversations exactly ([LREC 2026](https://aclanthology.org/2026.lrec-1.229/), May 2026).
- **What users complain about:** the parent not knowing what a side thread did ([claude-code #108777](https://github.com/anthropics/claude-code/issues/108777), 2026-11-10) and lost prompts ([codex #25928](https://github.com/openai/codex/issues/25928), 2026-06-02). Sections 3.7 and 4 answer these.

## 8. Not settled

- One user's sessions, mostly English, and no human check of the labels. PR 5's counts replace these numbers.
- Whether threads help when the context is filled by background notices instead of messages.
- Judging drafts sends unsent text to the model provider, and roughly doubles the judge calls (a guess). That is why the hint is a separate choice.
- `/acp` chats could use the same queue later. Not in this plan.
