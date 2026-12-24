# Thread judge (optional)

While Claude works in a `/claude` chat, the messages you type wait in its queue. The session server can ask a model
whether a waiting message is separate work. If it is, the message is marked "Looks separate: *title*":

- **New thread** runs it now, in a chat and a folder of its own.
- **Keep here** takes the mark away.
- With neither, it is sent in this chat when its turn comes, as always.

Nothing moves by itself, and no message waits for the judge. The design, with the measurements behind it, is
[chat-threads.md](../design/chat-threads.md).

## What runs it

The user's own `claude` CLI on the chat's host, started like the [state summarizer](state-summarizer.md): no tools, no MCP
servers, no saved session, an empty temporary folder, and the message as data on stdin. The model is
`claude-sonnet-5-6`. With no `claude` on the host there is no judge.

## When it is asked

Only while a turn runs, about one waiting message at a time, in order. It is never asked about a message that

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
kept, sent here with the mark on, undone, and moved by hand although the judge had said "stays". Nothing sends them
anywhere. They decide whether moving without asking is good enough to offer.

## Turning it off

Set `BEAGLE_THREAD_JUDGE=off` in the session server's environment. `BEAGLE_THREAD_JUDGE_MODEL` names another model for the
CLI. After three failed calls in a row the judge rests for ten minutes; the server's log says so.
