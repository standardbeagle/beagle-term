# Thread judge (optional)

While Claude works in a `/claude` chat, the messages you type wait in its queue. The session server can ask a model
whether a waiting message is separate work. If it is, the message is marked "Looks separate: *title*":

- **New thread** runs it now, in a chat and a folder of its own.
- **Keep here** takes the mark away.
- With neither, it is sent in this chat when its turn comes, as always.

No message waits for the judge. The design, with the measurements behind it, is
[chat-threads.md](../design/chat-threads.md).

## Ask me, move by themselves, or off

**Separate work** in the chat's header says what happens to such a message. The choice is the project's, kept on its host;
Settings > Shell > Claude Code has the default for projects without one.

- **Ask me** (the default) marks the message, as above.
- **Move by themselves** starts the thread at once. The message shows "Looks separate: *title*. Starting its own thread…"
  with **Undo**, which puts it back in its place; it does not move again. When the thread cannot start (too many agents run
  on the host, or its folder cannot be made), the message stays here with the mark instead, and nothing pauses.
- **Off** checks nothing and sends nothing to a model. It takes the marks away too.

## A hint while you type

Off by default: Settings > Shell > Claude Code > **Hint while you type in /claude**. With it on, a pause of one second sends
what you have typed so far to the judge. If it looks like separate work, a line above the box says so, and Alt+Enter runs
it in its own thread. Enter sends it here, as always.

- It also works while Claude is idle. That is where a thread saves tokens: the message never joins the long conversation.
- Changing the text takes the hint away and stops the check that was running.
- The rules under "When it is asked" hold here too. Where the project's choice is **Off**, nothing is checked.
- A message you then send with Enter while Claude works is checked again as it waits, by the project's choice.
- It sends **text you have not sent yet** to the model, and each check uses some of your quota. That is why it has a switch of its own.
- Hints are not in the counts below.

## What runs it

The user's own `claude` CLI on the chat's host, started like the [state summarizer](state-summarizer.md): no tools, no MCP
servers, no saved session, an empty temporary folder, and the message as data on stdin. The model is
`claude-sonnet-5-6`. With no `claude` on the host there is no judge.

## When it is asked

About waiting messages: only while a turn runs, one at a time per chat, in order. It is never asked about a message that

- has four words or fewer, is a slash command, or carries an attachment;
- starts like an answer or a correction ("yes", "no", "actually", "also", "that"…; English only);
- was typed while the agent waits for an answer or a permission, or after its last message ended in a question;
- was edited, sent with Interrupt, or came back from a thread.

It is also not asked where a thread could not start (a folder outside git, or a repository without a commit).

## What leaves the host

The message, your last four messages (200 characters each) and the end of the agent's last text (400 characters), with
the secrets this session server holds taken out. It goes to the provider your `claude` is signed in to. No files, no
tool output and no transcript are sent.

## Counts

`thread-judge.json` in the session server's data folder holds numbers only: messages judged, marked, moved after a mark,
moved by itself, kept, sent here with the mark on, undone, and moved by hand although the judge had said "stays". Nothing sends them
anywhere. They decide whether moving without asking is good enough to be the default.

## Turning it off

Choose **Off** in a chat's header for its project, or in Settings for every project without a choice of its own. For a whole
host, set `BEAGLE_THREAD_JUDGE=off` in the session server's environment. `BEAGLE_THREAD_JUDGE_MODEL` names another model for the
CLI. After three failed calls in a row the judge rests for ten minutes; the chat's header says until when.
