---
title: "Program Question Protocol"
status: draft
revision: "0.1"
---

# Program Question Protocol

A way for a program running in a terminal to ask the user a question and
get the answer back, with no screen scraping and with no typing into the
program's own prompt. The question can be a choice with a recommended
option, a multi-select, free text, a yes/no confirmation, or a short
round of several of these.

The protocol carries the question and the answer. It does not say how a
question is drawn. A terminal can show a card in a side column, a popup,
an entry in an inbox, or a push notification on a phone. The protocol
only requires that the user can see who is asking and that only the
user can answer.

```
# A deploy script asks where to deploy and waits for the answer. One request
# line goes out on the socket named in $PROGRAM_QUESTION_SOCKET, and one reply
# line comes back once the user has chosen.
→ {"jsonrpc":"2.0","id":1,"method":"question.ask","params":{"token":"…","app":"deploy","title":"Deploy v2.4.1 to which environment?","wait":true,"questions":[{"id":"env","kind":"choice","options":[{"id":"staging","label":"Staging"},{"id":"prod","label":"Production"},{"id":"both","label":"Staging, then production"}],"recommended":["staging"]}]}}
← {"jsonrpc":"2.0","id":1,"result":{"id":"q_N5mXc0aQ7r2LwT9e","state":"answered","createdAt":"2026-12-06T15:03:41Z","closedAt":"2026-12-06T15:04:05Z","answer":{"questions":{"env":{"choices":["staging"],"text":null}},"at":"2026-12-06T15:04:05Z"}}}
```

**Note:** This is a generic terminal protocol. BeagleTerm is its first
implementation (see [Appendix A](#appendix-a-beagleterm-reference-implementation)),
but the protocol has no BeagleTerm-specific behavior or wording. Any
terminal, multiplexer or session server can implement it.

This document is a **draft, revision 0.1**. It is written to sit beside
the Program Status Protocol ([OSC 7501](https://www.superlogical.com/rex/docs/build/program-status))
and the Program Resume Protocol ([OSC 7577](https://www.superlogical.com/rex/docs/build/program-resume)),
and it follows their conventions where they apply. Once it has settled
through implementation, we intend to offer it, together with its
companion, to the authors of those two protocols, so that the three can
share a home.

The [Program Open/Edit Protocol](program-edit.md) uses the same
transport: the same endpoint, token, framing and `hello`. A terminal can
implement either protocol or both.

## Overview

A terminal that supports the protocol puts two environment variables in
the first process of each pseudo-terminal:

- `PROGRAM_QUESTION_SOCKET`: the path of a local endpoint, a Unix domain
  socket or a Windows named pipe.
- `PROGRAM_QUESTION_TOKEN`: a random secret that identifies the
  pseudo-terminal.

A program that finds both variables connects to the endpoint and sends
JSON-RPC 2.0 requests, one per line. Each request carries the token.
`question.ask` creates a question. `question.wait` waits for its outcome.
`question.withdraw` takes it back. The terminal shows the question to the
user with the name of the terminal and host it came from. The user
answers it, dismisses it, or lets it expire, and the terminal returns
that outcome to the program.

No escape sequence is involved. Nothing a program prints can create a
question, and the answer never passes through the program's standard
input.

A script that would rather not speak JSON runs the standard helper,
[`program-ask`](#the-program-ask-helper), which the terminal names in a
third variable, `PROGRAM_QUESTION_ASK`. The helper takes the question as
command-line flags, prints the answer, and reports the outcome in its
exit status. Shell scripts and Windows batch files can ask with one
command.

A program that does not find the variables, or whose connection fails,
falls back to asking on its own terminal. It reports
`OSC 7501 ; state=blocked:kind=question` while it waits, so a terminal
that implements only the Program Status Protocol still shows that the
program needs the user (see [Feature detection and fallback](#feature-detection-and-fallback)).

## Motivation

Programs increasingly need a decision from someone who is not watching
them. A coding agent wants to know which of three approaches to take. A
deploy script wants approval for production. An installer wants a
component list. The user is in another tab, on another desktop, or away
from the machine.

Today such a program has three options, and each has problems:

1. **It prompts on its own terminal.** The question is only visible to
   someone looking at that terminal, and it scrolls away. Any tool that
   wants to show it elsewhere has to scrape the screen and then type the
   answer back as keystrokes. Those keystrokes race with whatever the
   user is typing, and they go to whatever program has the foreground at
   that moment.
2. **It uses a terminal-specific command-line tool or API.** A program
   then needs separate code for every terminal it might run in.
3. **It misuses a status channel.** A program writes the question into a
   progress message, a notification, or an OSC 7501 `msg`, and hopes the
   user replies somewhere. These channels are report-only by design, so
   the answer has no way back. In BeagleTerm this has happened in
   practice: an agent asked the user questions through its status
   updates because nothing better was obvious.

The Program Question Protocol gives programs one path that works in every
terminal that implements it. It also tells programs what to do in every
terminal that does not, so using the protocol is never worse than
prompting.

## Conventions

The key words MUST, MUST NOT, SHOULD, SHOULD NOT, and MAY are used as
described in RFC 2119 and RFC 8174, and only when they appear in capitals.

A **terminal** is one window, tab, split, or pane attached to one
pseudo-terminal, as in OSC 7501 and OSC 7577. Rules that say "the
terminal" are implemented by whatever owns that pseudo-terminal and its
user interface. In a client/server terminal, such as a multiplexer or a
terminal with a session server, that is the server. The question is
drawn by whichever clients are attached to it.

A **program** is any process that runs in a terminal and has its token.

The **owner** of a question is the pseudo-terminal whose token asked it.
For lifetime purposes, it is also the process or connection the question
is bound to (see [Binding](#binding)).

A **round** is one `question.ask`. It has a title, an optional body, and
one to eight **questions** that the user answers together.

A **record** is what the terminal stores for a round: its content, its
state, and its outcome.

An **outcome** is how a round ends: answered, dismissed, withdrawn,
expired, or owner gone.

This specification uses POSIX terms. On Windows the same concepts apply,
and [Endpoint](#endpoint) says where Windows differs.

## Transport

### Endpoint

`PROGRAM_QUESTION_SOCKET` names the endpoint.

- A value that starts with `\\.\pipe\` is a Windows named pipe.
- Any other value is the absolute path of a Unix domain stream socket.

Windows terminals SHOULD use a named pipe. Not every runtime on Windows
can connect to `AF_UNIX` sockets, but all of them can open a named pipe as
a file.

The terminal MUST make sure that only the user can connect to the
endpoint:

- On POSIX, a socket is created in a directory with mode `0700` that the
  user owns.
- On Windows, a named pipe gets a DACL that admits only the user, and is
  created with `FILE_FLAG_FIRST_PIPE_INSTANCE` under an unguessable name,
  so no other process can claim the name first.

The terminal SHOULD check the peer's credentials on each connection
(`SO_PEERCRED`, `getpeereid`, or `GetNamedPipeClientProcessId` together
with the client's token user) and refuse a peer that runs as a different
user.

Several pseudo-terminals MAY share one endpoint. The token, not the
endpoint, says which terminal is asking.

### Framing

- Each message is one JSON object, encoded as UTF-8, followed by a single
  `\n` (0x0A). JSON escapes any newline inside a string, so a raw newline
  always ends a message.
- Messages are JSON-RPC 2.0. Requests carry an `id`. The terminal sends
  only responses and never sends unsolicited messages.
- A terminal MUST accept a message of up to 65536 bytes, newline included
  (see [Limits](#limits)). It MAY close a connection whose message grows
  past its limit without a newline, after replying `too-large` if it can.
- A client MAY send several requests on one connection without waiting.
  The terminal answers each one. Replies MAY arrive in a different order,
  because a `wait` request can be outstanding while others complete. The
  JSON-RPC `id` matches each reply to its request.
- After it reads end-of-file, the terminal MUST still write the reply to
  every request it has already read, for as long as the connection stays
  writable. A client can therefore send a request, shut down its write
  side, and read the reply. This is what makes one-line shell clients
  possible, and it is why such clients bind their questions to a process
  rather than to the connection (see [Binding](#binding)).
- A terminal MAY close a connection that has no outstanding request
  after 60 seconds of silence.

### Authentication

Every request carries the token in `params.token`. There is no handshake
and no connection state. A one-shot client sends a single line, and a
long-lived client never has to re-authenticate after a reconnect.

A request whose token is missing, malformed, or not currently issued gets
the error `bad-token` and has no other effect. The terminal MUST NOT say
whether a token was once valid.

The token is sent in clear over a private local endpoint. It is never
written to the terminal. Unlike OSC 7577, this protocol has no MAC,
because nothing travels in-band where a recording or displayed text could
capture it (see [Design notes](program-question-design-notes.md)).

## Token

The terminal MUST set `PROGRAM_QUESTION_TOKEN` and
`PROGRAM_QUESTION_SOCKET` together, in the environment of the first
process on each pseudo-terminal.

- The token MUST be 22 to 64 characters of `[A-Za-z0-9_-]`, generated
  from a cryptographically secure random source, as for `OSC7577_TOKEN`.
  22 characters carry 128 bits.
- Each pseudo-terminal gets its own token, and a new one every time it
  starts. Two panes never share a token.
- The token is a separate secret from `OSC7577_TOKEN` and from any other
  token the terminal issues. Being able to ask the user something is a
  different capability from being able to register a resume command.
  Programs that follow OSC 7577 remove its token from their children, but
  those children should still be able to ask questions.
- The terminal MUST revoke the token when the pseudo-terminal ends. A
  request that uses a revoked token gets `bad-token`.
- The terminal MUST NOT pass on a token from its own environment. A
  nested terminal, such as a multiplexer, either implements this protocol
  and sets its own variables for each of its panes, or removes both
  variables from its panes' environment.
- The terminal SHOULD redact a live token from output that it displays,
  records, or forwards, so a program that prints its environment does not
  expose the token on screen or in a session recording.

The token proves which pseudo-terminal is asking. It does not prove which
process is asking. Every process in the terminal inherits the token, and
other processes of the same user can usually read it (see
[Threat model](#threat-model)).

## Methods

| Method | Purpose |
| --- | --- |
| `hello` | Check the token and learn which protocols and features the endpoint supports. Optional. Shared with the Program Open/Edit Protocol. |
| `question.ask` | Create a round, or update an open round in place. Can wait for its outcome. |
| `question.wait` | Get a round's state, waiting up to a timeout for it to close. |
| `question.withdraw` | Take back an open round. |
| `question.list` | List this terminal's open rounds and recent records. |

There is no method that answers or dismisses a question. Programs cannot
do either. Only the user can, through the terminal's own interface (see
[Who answers](#who-answers)).

The full shapes are in [program-question.schema.json](program-question.schema.json).

### `hello`

One `hello` serves every protocol on the endpoint:

```
→ {"jsonrpc":"2.0","id":1,"method":"hello","params":{"token":"…"}}
← {"jsonrpc":"2.0","id":1,"result":{"terminal":"BeagleTerm","protocols":{"question":{"revision":"0.1","kinds":["choice","multi","text","confirm","beagleterm.scale","beagleterm.rank"],"limits":{"message":1048576,"body":16384,"questions":8,"options":8,"open":4,"expires":604800}},"edit":{"revision":"0.1","views":["file","diff"],"diffAgainst":["path","git"],"limits":{"editBytes":1048576,"inlineBytes":262144,"open":8}}}}}
```

- `protocols`: one entry for each protocol the endpoint implements,
  keyed by name. A terminal lists only what it implements. A program
  that needs `question` and does not find it treats this protocol as
  unavailable.
- `protocols.question.kinds`: the question kinds this terminal accepts.
  The four in this revision are always present. A later revision or a
  vendor adds kinds only through this list (see [Extending](#extending)).
- `protocols.question.limits`: the terminal's actual limits. Each one is
  at least the minimum in [Limits](#limits).
- `protocols.edit`: defined by the [Program Open/Edit Protocol](program-edit.md).
- `terminal`: a display name for logs. Programs MUST NOT change behavior
  based on it.

A program does not need to call `hello`. Its main use is to find out
whether an inherited token is still valid before the program commits to
the protocol, for example when deciding whether to prompt on the terminal
instead.

### `question.ask`

Params:

| Key | Value | Notes |
| --- | --- | --- |
| `token` | string | Required. |
| `title` | text, 1–200 characters | Required. The headline of the round. With one question this is the question itself, such as "Deploy v2.4.1 to which environment?". |
| `questions` | array of 1–8 [questions](#questions) | Required. |
| `app` | `[A-Za-z0-9_.+-]{1,32}` | Recommended. A stable identifier for the program, with the same meaning as `app` in OSC 7501. It is a claim (see [Attribution](#attribution)). |
| `body` | markdown, at most 16384 bytes | Optional context: why the program is asking and what each answer leads to. See [Body](#body). |
| `key` | `[A-Za-z0-9_.:/-]{1,128}` | Optional. If this owner already has an open round with the same `key`, that round is updated in place and keeps its `id` (see [Updating](#updating-a-round)). |
| `thread` | `[A-Za-z0-9_.:/-]{1,128}` | Optional. Groups the rounds of one conversation, such as an interview. The terminal MAY show earlier rounds of a thread with the current one. It has no other effect. |
| `expires` | integer seconds, 1–604800 | Optional. After this many seconds without an outcome, the round closes as `expired`. A terminal MUST support up to 86400 and MAY lower a larger value to its own maximum, which it reports in the reply's `expiresAt`. |
| `bind` | `connection` \| `process` | Optional, default `connection`. See [Binding](#binding). |
| `pid` | `[1-9][0-9]*` | Required when `bind` is `process`, and ignored otherwise. |
| `wait` | `true`, or integer seconds ≥ 0 | Optional. If present, the reply is held until the round closes or the wait runs out, exactly as with `question.wait`. |

Reply: the round's [state](#round-state). Without `wait`, the state is
`open` and the reply comes at once.

A terminal MUST validate the whole request before it creates or changes
anything. If any key is invalid, the request fails with `bad-request`
or `too-large` and changes nothing. Unknown keys MUST be ignored. Unknown
`kind` values are not ignored. They fail with `unsupported-kind`, because
showing a question without its kind would ask something the program
did not ask.

### `question.wait`

```
→ {"jsonrpc":"2.0","id":2,"method":"question.wait","params":{"token":"…","id":"q_N5mXc0aQ7r2LwT9e","timeout":600}}
```

Returns the round's state when it closes, or after `timeout` seconds
with state `open`. `timeout` is optional. If it is absent, the wait lasts
until the round closes. `timeout: 0` returns the current state at once.

A program can call `wait` any number of times, from any connection,
before and after the round closes. A closed round always returns the
same outcome (see [Delivery](#delivery)). A program can only wait on
rounds that its own token asked. Any other `id` gets `not-found`, exactly
as an `id` that never existed.

### `question.withdraw`

```
→ {"jsonrpc":"2.0","id":3,"method":"question.withdraw","params":{"token":"…","id":"q_N5mXc0aQ7r2LwT9e","reason":"Answered in the program's own prompt"}}
```

Takes back an open round. `id` or `key` names it. `reason` is optional
text of up to 200 characters, and the terminal MAY show it. The round
closes as `withdrawn` and the user can no longer answer it. Every
outstanding `wait` on it returns `withdrawn`.

Withdrawing a round that has already closed returns its state unchanged.
It is not an error, because the program may have lost a race with the
user.

### `question.list`

Returns `{"rounds": [state, …]}`: every open round of this token, and the
rounds that closed while the token has been valid, newest first. The
terminal MAY drop older closed rounds and MUST keep at least the last 16.
A program uses this after a restart or a lost reply to find a round it
asked without remembering its `id`.

## Questions

Each element of `questions`:

| Key | Value | Notes |
| --- | --- | --- |
| `id` | `[A-Za-z0-9_.-]{1,64}` | Required and unique within the round. The answer is keyed by it. |
| `kind` | `choice` \| `multi` \| `text` \| `confirm` | Required. |
| `prompt` | text, 1–200 characters | Required when the round has more than one question. With one question, the round's `title` is the prompt. |
| `options` | array of [options](#options) | `choice` and `multi`: required, 2–8. `confirm`: optional, see below. `text`: not allowed. |
| `recommended` | array of option ids | Optional. The options the program recommends. `choice` and `confirm`: at most one. `multi`: any subset. |
| `freeText` | boolean | `choice` and `multi` only. Default `false`. When true, the user can write their own answer instead of, or as well as, choosing options. |
| `multiline` | boolean | `text` only. A hint that the answer may run to several lines. |
| `min`, `max` | integers | `multi` only. How many options must be and may be chosen. Defaults: 0 and the number of options. |
| `required` | boolean | Default `true`. The user cannot submit the round until every required question has an answer. |
| `default` | array of option ids, or text | Optional. What the program will do if the round expires. Valid only when the round has `expires`. See [Expiry](#expiry). |

The kinds:

- **`choice`**: one option. With `freeText`, the user can choose an option,
  write their own answer instead, or add text to the option they choose.
- **`multi`**: any number of options between `min` and `max`. With
  `freeText`, the user can add text as well.
- **`text`**: free text only.
- **`confirm`**: yes or no. The options are always the ids `yes` and `no`.
  A program MAY send `options` to relabel them, for example
  `[{"id":"yes","label":"Deploy to production"},{"id":"no","label":"Cancel"}]`,
  but MUST NOT add options or use other ids. `confirm` is how this
  protocol asks for what OSC 7501 calls a `permission`.

There is deliberately **no secret or password kind**, and a terminal MUST
NOT draw any question as a masked input. See [Secrets](#secrets).

### Options

| Key | Value | Notes |
| --- | --- | --- |
| `id` | `[A-Za-z0-9_.-]{1,64}` | Required and unique within the question. This is what the program receives. |
| `label` | text, 1–80 characters | Required. What the user sees and chooses. |
| `detail` | text, at most 300 characters | Optional. One line about what choosing it means. |

**Text** here and in `title`, `prompt`, and `reason` is a JSON string. It
MUST NOT contain control characters (`U+0000`–`U+001F`, `U+007F`,
`U+0080`–`U+009F`), newlines included. A terminal SHOULD disarm
text-direction overrides and other invisible formatting characters when
it displays text, as OSC 7501 requires for `msg`.

### Body

`body` is CommonMark markdown. It explains the round. It is not where
the question goes: a round must make sense from its title, prompts and
options alone, because a notification or a narrow list may show nothing
else.

- A terminal MAY render the body as markdown or show it as plain text.
- A terminal MUST NOT interpret raw HTML in the body. It shows it as text
  or drops it.
- A terminal MUST NOT fetch anything to render the body. That includes
  images, fonts, and link previews. Fetching would tell a remote server
  when, and whether, the user looked at the question. A terminal MAY
  show an image placeholder that loads only when the user clicks it.
- Links open only when the user clicks them. The terminal SHOULD show the
  destination first, and SHOULD offer only `http:` and `https:` links.

## Round state

Every reply that describes a round uses this object:

```json
{
  "id": "q_N5mXc0aQ7r2LwT9e",
  "state": "answered",
  "key": "deploy-target",
  "thread": null,
  "createdAt": "2026-12-06T15:03:41Z",
  "expiresAt": null,
  "closedAt": "2026-12-06T15:04:05Z",
  "answer": {
    "questions": {
      "env": { "choices": ["staging"], "text": null }
    },
    "at": "2026-12-06T15:04:05Z"
  }
}
```

| `state` | Meaning |
| --- | --- |
| `open` | Waiting for the user. |
| `answered` | The user submitted an answer. `answer` is present. |
| `dismissed` | The user closed the round without answering. This is a decision, and it is not an answer. |
| `withdrawn` | The program took the round back. `reason` is present if the program gave one. |
| `expired` | `expires` ran out with no answer. |
| `owner-gone` | The process or connection the round was bound to ended before an outcome. |

`id` is assigned by the terminal. It is 16–64 characters of
`[A-Za-z0-9_-]` and MUST contain at least 96 random bits, so one
terminal's programs cannot guess another terminal's ids.

An `open` round MAY carry `snoozedUntil`, a timestamp: the user put it off
until then. It still waits, and it can still be answered before that time. A
program can go on with other work meanwhile.

`answer.questions` has one entry for each question the user answered.
Every entry has the same shape whatever the kind, so a program can parse
every answer the same way:

- `choices`: the chosen option ids, in the order the options were given.
  For `confirm`, this is `["yes"]` or `["no"]`. For `text`, it is `[]`.
- `text`: what the user wrote, or `null`. At most 4000 characters. It
  may contain newlines.

An optional question the user skipped has no entry. A terminal MUST
deliver exactly what the user submitted and nothing else. In particular,
it MUST NOT fill in the recommended option or the default.

## Lifecycle

### Binding

A round lives until it has an outcome. `bind` decides which ending of
the program counts as "owner gone":

- **`connection`** (the default): the round is bound to the connection
  that asked it. When the terminal reads end-of-file on that connection
  and no `wait` on the round is outstanding there, or the connection
  breaks, the round closes as `owner-gone`. A program that crashes
  therefore takes its open questions with it. This is the right binding
  for any program that holds a connection while it waits.
- **`process`**: the round is bound to the process `pid` on the
  terminal's host. When that process exits, the round closes as
  `owner-gone`. This is for helper tools that exit between asking and
  waiting, and for shell clients that half-close their connection. A
  terminal SHOULD remember the process's start time, and treat a process
  with the same pid and a different start time as gone. A terminal that
  cannot watch processes MUST still accept `bind: process`. It then keeps
  the round until it is withdrawn, it expires, or the pseudo-terminal
  ends. A program that uses `process` binding SHOULD set `expires` and
  SHOULD withdraw its rounds when it exits.

As with the `pid` key of OSC 7577, `pid` concerns lifetime only. It is
not a security mechanism.

Whatever the binding, every round closes as `owner-gone` when its
pseudo-terminal ends. There is one exception. When the bound process is
an agent whose conversation can be resumed in another pseudo-terminal, a
terminal MAY keep the round open for that conversation, and hand it to
the pseudo-terminal that resumes it. A terminal that does so MUST NOT
keep the rounds of other programs that ran in the pseudo-terminal.

### Updating a round

An `ask` whose `key` matches an open round of the same owner replaces
that round's content and keeps its `id`, `createdAt`, and any outstanding
`wait` calls. If the update changes `expires`, the clock restarts.

- If the user has started answering, the terminal SHOULD keep their
  in-progress selections for options whose ids still exist in a question
  with the same `id` and `kind`. It MUST NOT keep a selection whose
  option is gone.
- The terminal MUST make the change visible, so the user does not submit
  an answer to a question that has changed under them. It SHOULD also
  restart the arming delay (see [Presentation](#presentation)).
- A `key` that matches only closed rounds creates a new round. A `key`
  makes a retried `ask` safe. It never brings back an old answer.

### Expiry

`expires` says how long the program will wait. It is shown to the user,
together with each question's `default`, as something like "If you do
not answer within 10 minutes, deploy will use: Staging".

When the round expires, it closes as `expired` with no `answer`. **The
terminal does not apply the default.** The program applies its own
default, because the default is the program's decision. The terminal
never reports something the user did not choose as an answer. A program
that does not set `expires` but stops waiting SHOULD withdraw the round
rather than leave it open.

### Lifecycle table

| Event | Effect on an open round | Effect on a closed round |
| --- | --- | --- |
| `question.ask` | Created, state `open`. | — |
| `question.ask` with the same `key` | Updated in place, same `id`. | A new round is created. |
| `question.withdraw` | Closes as `withdrawn`. | None. Returns its state. |
| User submits an answer | Closes as `answered`, and the answer is recorded. | Not possible. |
| User dismisses it | Closes as `dismissed`. | The terminal MAY let the user remove the record. |
| `expires` runs out | Closes as `expired`. | — |
| Bound connection closes, or bound process exits | Closes as `owner-gone`. | None. |
| The program's pseudo-terminal ends | Closes as `owner-gone`, and the token is revoked. | Kept or discarded at the terminal's discretion. |
| The user closes the terminal's tab or pane | If closing ends its processes: as the previous row. If it only detaches them, as a multiplexer does: no change, and the round stays answerable (see below). | No change. |
| The user interface restarts while the pseudo-terminal's processes keep running (client/server terminals) | MUST survive. It is shown again when a client attaches. | MUST survive, if it was kept. |
| The terminal application restarts and its processes end | Closes as `owner-gone`. | The terminal MAY keep it as history. |
| The program is resumed later, for example through OSC 7577 | The resumed process is a new owner with a new token. It cannot see or answer the earlier round, and it asks again if it still needs to. | — |
| The user is away | No change. Notifying the user is terminal policy (see [Presentation](#presentation)). | — |

**An open round is never out of the user's reach.** While a round is
open, the terminal MUST keep it somewhere the user can find and answer
it, even if the terminal it came from is hidden, detached, minimized, or
on another desktop.

**The record belongs to the user.** A closed round, and especially its
answer, is a record of what the user decided. A terminal SHOULD keep
closed rounds as records. It SHOULD bound them by count or size, and
SHOULD NOT delete them by age alone. When the bound is reached, it drops
the oldest closed rounds first, and never an open one. The user can see
and delete records. A terminal MUST store them so that only the user can
read them (see [Privacy](#privacy)).

### Delivery

The terminal records an outcome before it reports it. After that, every
`wait` and `list` returns that same outcome, as many times as it is
asked, from any connection with the owner's token, for as long as the
terminal keeps the record. Delivery is therefore at-least-once and
idempotent. A program that must act exactly once keys its action on the
round `id`.

A round has exactly one outcome. The user cannot change an answer after
submitting it. A program that needs a different answer asks a new round.

If the owner is gone when the user acts, the terminal MUST NOT accept the
action as an answer. The round has already closed as `owner-gone`, and
the terminal SHOULD show that the program is gone rather than take an
answer that nobody will receive.

## Terminal behavior

### Who answers

**Only the user answers, and only through the terminal's own interface.**

- The protocol has no method to answer or dismiss a round. No client of
  the endpoint can do either, whatever token it holds.
- A terminal MUST NOT let a program answer through any other interface
  that it exposes, such as a scripting API, a remote-control socket, or
  automation of its own UI, unless that interface acts for the user
  interactively in the terminal's own interface. Where a terminal has
  automation that could press buttons in its UI, it MUST exclude
  question rounds from it, or say clearly in its documentation that the
  automation is outside this guarantee.
- A terminal MUST NOT forward keystrokes typed into the program's
  terminal to a round, and MUST NOT write an answer into the program's
  input. The answer goes back only as a protocol reply.

### Attribution

Every round the terminal shows MUST say where it came from, in a part of
the interface that the round's content cannot change:

- **The terminal it came from**: its tab or pane name, or position. This
  is established by the token, so it is verified.
- **The host**, when the terminal's processes run on a different host
  from the user interface, such as through a session server on an SSH or
  WSL host. This is known to the terminal, not claimed by the program.
- **The program's `app`**, when present. The terminal SHOULD mark it as
  supplied by the program, because any program can claim any name. A
  terminal that can read the peer's executable through the endpoint MAY
  show that alongside it.

A terminal MUST NOT present a round as coming from the terminal itself,
from the operating system, or from any program other than the asker.
Rounds from different terminals are never merged.

The terminal SHOULD give a way to go from a round to the terminal that
asked it, such as a "Show terminal" action.

### Presentation

How a round looks is up to the terminal. These rules exist because a
question is an action surface, and a careless one becomes a phishing or
mis-click surface:

- **Outside the grid.** A terminal MUST draw rounds with interface
  elements that program output cannot produce: outside the cell grid, or
  as a distinct overlay with chrome of its own. Text printed by a program
  must never be mistakable for a question, and a question must never look
  like it is part of program output.
- **No focus stealing.** A new round MUST NOT take keyboard focus or
  capture keystrokes. The user may be typing into a terminal, and an
  Enter meant for a shell must not submit an answer.
- **A deliberate act.** Submitting requires a deliberate action on the
  round. The recommended option MAY be preselected, but MUST NOT be
  submitted for the user. A terminal SHOULD ignore input on a round for a
  short arming delay after it becomes visible or changes (500 ms is
  typical), so a click or key aimed at what was there before does not
  land on it.
- **Recommended options are labelled as recommendations** by the
  program. They are not the terminal's advice.
- **Dismiss is always available,** and the terminal makes clear that
  dismissing is not answering.
- **Expiry is visible.** A round with `expires` SHOULD show how long
  remains, and the `default` the program will use.
- **Notifications are terminal policy.** A terminal MAY notify the user
  of a new round by desktop notification, sound, badge, or push to
  another device. It SHOULD rate-limit such effects per terminal. It
  MUST NOT include answers in notifications or logs. It MAY include the
  title and attribution.

### Limits

These are minimums. A terminal MUST NOT refuse a request for size when
it is within them, and MAY accept more. It reports its actual limits in
`hello`. A program SHOULD stay within them.

| Item | Minimum the terminal accepts |
| --- | --- |
| One message, including the newline | 65536 bytes |
| `title`, `prompt`, `reason` | 200 characters |
| `body` | 16384 bytes of UTF-8 |
| Questions per round | 8 |
| Options per question | 8 |
| Option `label` / `detail` | 80 / 300 characters |
| `key`, `thread` | 128 characters |
| `expires` | 86400 seconds |
| Open rounds per token | 4 |
| Closed rounds kept for `list` | 16 |

The user's free-text answer is capped at 4000 characters by the
terminal's input. That cap is a maximum, not a minimum, so a program
can rely on it.

A terminal MAY refuse an `ask` with `rate-limited` when a token has too
many open rounds or asks too often. The error carries `retryAfter` in
seconds. A terminal SHOULD allow at least 10 asks per minute per token.

### Errors

Errors are JSON-RPC errors. `error.data.reason` is one of these values,
which a program can switch on:

| `reason` | JSON-RPC `code` | Meaning |
| --- | --- | --- |
| `bad-token` | -32001 | Missing, malformed, or revoked token. Fall back. |
| `bad-request` | -32602 | A key is missing or invalid. `error.message` says which. Do not retry unchanged. |
| `too-large` | -32602 | A limit was exceeded. |
| `unsupported-kind` | -32602 | A question uses a kind not in `hello`'s `protocols.question.kinds`. |
| `not-found` | -32004 | No round with that `id` or `key` for this token. |
| `rate-limited` | -32005 | `error.data.retryAfter` gives the delay in seconds. |
| `unavailable` | -32006 | The terminal cannot show questions right now, for example because it is shutting down. Fall back. |

Error messages MUST NOT contain the token, and MUST NOT reveal anything
about another terminal's rounds.

## Program behavior

### Feature detection and fallback

The protocol is available when `PROGRAM_QUESTION_SOCKET` and
`PROGRAM_QUESTION_TOKEN` are both set and a request does not fail with
`bad-token` or `unavailable`, or fail to connect. There is no escape
sequence query: a reply to a query would arrive on standard input, where
it races with what the user types.

A program that wants an answer SHOULD try these in order:

1. **This protocol**, when it is available, either directly or through
   the [`program-ask`](#the-program-ask-helper) helper.
2. **Its own terminal**, when standard input and output are a terminal.
   While it waits, it SHOULD report
   `OSC 7501 ; state=blocked:kind=question:app=…:msg=… ST`, and report
   its next state once it has the answer. Terminals that implement only
   OSC 7501 then show that the program needs the user, and terminals that
   implement neither ignore the report.
3. **No one to ask** (no terminal, for example in CI): do not block.
   Use a non-interactive default the user configured, such as a flag or
   environment variable, or fail with a message that names the flag.

A program SHOULD NOT report OSC 7501 `blocked:kind=question` for a round
it asked through this protocol. The terminal already knows. A terminal
that implements both protocols SHOULD treat an open round as making its
owner's terminal blocked on a question, and SHOULD treat an OSC 7501
`blocked:kind=question` report from a terminal that has an open round as
describing that round, not as a second question.

### The `program-ask` helper

`program-ask` is a client of this protocol with a fixed command-line
interface. Any conforming copy works with any conforming terminal.

- A terminal that implements this protocol SHOULD ship a `program-ask`
  and set `PROGRAM_QUESTION_ASK` to its absolute path, together with the
  other two variables. The path is not a secret.
- A program SHOULD run `$PROGRAM_QUESTION_ASK` when it is set, otherwise
  a `program-ask` found on `PATH`.
- The helper holds its connection for the whole wait and uses `bind:
  connection`. If the script that ran it is killed, the helper dies with
  it and the round ends as `owner-gone`.

```
program-ask [--app NAME] --title TEXT [--body TEXT | --body-file PATH]
            [--choice | --multi | --text | --confirm]
            [--option ID=LABEL[:DETAIL]]... [--recommend ID]... [--free-text]
            [--default ID-OR-TEXT] [--expires SECONDS] [--key KEY] [--thread ID]
            [--timeout SECONDS]
program-ask --json [--timeout SECONDS]   < params.json
```

- **Kind.** The kind defaults to `choice` when `--option` is given and to
  `text` when it is not. `--confirm` asks yes or no, and its `--option`
  may only relabel `yes` and `no`. An option is split at the first `=`,
  then at the first `:` after it, so a label cannot contain `:` and a
  detail can.
- **Flag form output.** For a question with options, the helper prints
  each chosen option id on its own line. If the user also wrote text, it
  prints an empty line and then the text. For `--text`, it prints only
  the text.
- **`--json` form.** It reads a `question.ask` params object, without
  `token`, on standard input. It prints the round's [state](#round-state)
  as JSON on standard output.
- **Expiry.** When the round expires and `--default` was given, the
  helper prints the default as if it were an answer, and exits 2, so the
  script knows that it was not the user's choice.
- **Timeout.** `--timeout` limits the wait. When it runs out, the helper
  closes its connection, which ends the round, and exits 4.
- **Errors.** Messages go to standard error. The helper MUST NOT print the
  token.

| Exit status | Meaning |
| --- | --- |
| 0 | Answered. |
| 1 | Dismissed. |
| 2 | Expired. With `--default`, the default was printed. |
| 3 | Withdrawn, owner gone, or any other closed state. |
| 4 | `--timeout` ran out. |
| 64 | Usage error, or the terminal refused the request (`bad-request`, `too-large`, `unsupported-kind`). |
| 69 | The protocol is not available: no variables, no connection, `bad-token`, `unavailable`, or `question` missing from `hello`. Fall back. |

### Asking well

- **Ask what only the user can decide.** Do not ask what the program can
  find out or safely default.
- **Make the round stand alone.** Titles, prompts, and labels must make
  sense without the body, in a narrow list, hours later, with the
  program's terminal out of sight.
- **Recommend.** If the program has a preference, put it in
  `recommended`, and say why in the option's `detail` or the body.
- **Do not ask through status channels.** An OSC 7501 `msg`, a progress
  line, a notification, or a terminal-specific "status update" carries no
  answer back. A question asked there waits forever.
- **Withdraw what is no longer needed.** That covers a round answered in
  the program's own prompt, a decision the program made itself, and a
  wait the program gave up on.
- **Respect a dismissal.** Do not ask the same thing again through the
  protocol. Fall back to the program's own prompt if it has one, or take
  the safe path.
- **One round at a time.** Use a round of several questions, or a
  `thread`, rather than many parallel rounds.

### Offering both paths

A program with its own interactive interface, such as a coding agent
that draws its question in its terminal, MAY ask through the protocol
and accept an answer in its own interface at the same time. When the
user answers in the program's own interface, the program MUST withdraw
the round at once. When the user answers through the terminal, the
program updates its own interface to match. Whichever answer arrives
first wins, and a program treats a `withdraw` that returns `answered` as
"the user answered through the terminal first".

### Handling the token

- **A program MUST NOT write the token anywhere others can read it**,
  such as the terminal, a log, or a command line. In shell, build
  requests with a builtin `printf`, so the token never appears in the
  process list.
- **A program SHOULD remove both variables from children that run with
  fewer rights than itself**, such as tools run in a sandbox, as another
  user, or inside a `chroot` or container. Otherwise a restricted child
  can ask the user questions that look as if they came from this
  terminal.
- **A program MUST NOT forward the variables or the endpoint off the
  machine**, for example over `ssh` or into a container. Forwarding is
  not allowed in this revision (see [Remote programs](#remote-programs)).

### Secrets

**A program MUST NOT use this protocol to ask for a password, passphrase,
token, key, or other secret.** A terminal MUST NOT draw any question as a
masked input, because a masked field is the strongest signal that it is
safe to type a password, and any program with the token could show one.

Programs that need a credential have better paths: the prompt of the
tool that needs it (`sudo`, `ssh`, `gpg`), an askpass helper, the
operating system's keychain, or a credential store the terminal offers.
**Future work.** A later revision may define a `credential` request
that goes to such a store and never shows the program a secret the user
typed. It is deferred from 0.1 on purpose, and until it exists, there is
no way to ask for a secret through this protocol.

## Remote programs

The endpoint is local by design. Programs on another host usually cannot
reach it.

- **`ssh` from a terminal.** `ssh` does not forward these variables by
  default, and the endpoint is not reachable from the remote host. A
  remote program sees no variables, and falls back to its own terminal
  and OSC 7501. OSC 7501 travels over `ssh` like any other output.
- **A session server on the remote host.** Some terminals run a server
  on the remote host that owns the remote pseudo-terminals, as BeagleTerm
  does for WSL and SSH workspaces. That server is the terminal for those
  pseudo-terminals. It sets its own variables, and the user interface
  shows the rounds with the host's name. No forwarding is involved.
- **Forwarding is not allowed in revision 0.1.** Forwarding the
  endpoint, for example with `ssh -R /remote/path:$PROGRAM_QUESTION_SOCKET`,
  would let every program on the remote host that can read the variables
  ask questions as the local terminal. Neither programs nor users
  forward the endpoint or the variables. A terminal MUST refuse a
  connection whose peer it can identify as a forwarder, such as `sshd`,
  `socat`, or a container runtime's proxy, with `unavailable`. Remote
  programs are served by a session server on their own host, or fall back
  to OSC 7501.
- **Containers and WSL.** These count as remote. Environment variables
  and sockets do not cross into them on their own, and they are not
  passed on.
- **Nested multiplexers.** A multiplexer inside a terminal, such as tmux
  or screen, MUST NOT pass the outer terminal's variables to its panes.
  Otherwise a pane would ask as whichever terminal started the
  multiplexer server, possibly long after that terminal has closed. It
  either implements this protocol for its own panes, and MAY relay
  rounds to the outer terminal using its own token with its pane named in
  the title, or removes both variables. A multiplexer that cannot do
  either should be configured to remove them, for example with
  `set-option -g update-environment` and `set-environment -gu` in tmux.

## Threat model

A round is a request for the user's attention and decision. Its answer is
a decision the program will act on. The protocol protects the integrity
of that exchange against the threats below, and states what it does not
cover.

- **Displayed text cannot ask a question.** There is no in-band sequence.
  A `cat` of a hostile file, a tailed log, or a remote host's output
  cannot create a round, however it is crafted.
- **Displayed text cannot imitate a question.** Rounds are drawn outside
  the grid, with attribution the round cannot change (see
  [Presentation](#presentation)).
- **A recording contains no token.** The token is never written to the
  terminal, and the terminal redacts it if a program prints it.
- **No program can answer.** There is no answering method, and the
  answer never passes through the program's input, so neither keystroke
  injection nor a forged reply on standard input can supply one.
  Keystrokes typed into a terminal cannot land on a round, because rounds
  never take focus and have an arming delay.
- **One terminal's programs cannot see another terminal's rounds.**
  `wait`, `list`, and `withdraw` are scoped to the token. Round ids are
  unguessable, and an id from another token is indistinguishable from
  one that never existed.
- **Answers go only to the owner.** An answer is returned only to
  requests that carry the owner's token, and only while the owner lives.
- **Spoofed identity is visible.** The terminal and host in the
  attribution are established by the terminal. Only `app` is a claim,
  and it is marked as one.
- **Phishing is constrained, not prevented.** A program can still write
  a misleading title. The protocol limits the damage: no masked inputs,
  no secrets, no raw HTML, no remote fetches, mandatory attribution, and
  a dismiss that is always available.
- **Programs of the same user are trusted to ask.** Every process in the
  terminal inherits the token, and other processes of the same user, or
  root, can usually read it from the process environment. The protocol
  does not defend against them asking. They still cannot answer through
  the protocol. A same-user process that drives the terminal's own
  interface, through accessibility APIs, a remote-control socket, or
  synthetic input, is outside this threat model, as it is for every
  other part of the terminal.
- **A program with fewer rights than the user is not covered** if it has
  the token: a sandboxed tool, or a process running as another user or
  in a container. It could ask questions that appear to come from this
  terminal. The defense is the program that starts it, which SHOULD
  remove the variables (see [Handling the token](#handling-the-token)),
  and the peer-credential check, which refuses another user's process.
- **Remote hosts cannot ask.** The endpoint is local, and forwarding it
  is forbidden in this revision. Forwarders that the terminal can
  identify are refused.
- **Denial of service is bounded** by message, field, round and rate
  limits. Every limit is enforced before anything is stored.

### Privacy

- Answers, free text especially, may contain anything the user typed.
  A terminal MUST store records so that only the user can read them, MUST
  NOT send them anywhere except to the owner, and MUST NOT put them in
  notifications or logs.
- A terminal that syncs rounds to other devices, for example to answer
  from a phone, MUST protect them in transit and at rest as it would the
  terminal's own contents, and SHOULD let the user turn this off.
- Rendering the body never fetches anything, so a program cannot learn
  when the user looked at the round. It only learns the outcome, and
  the time the user put the round off to, if they did.

## Extending

- **New keys** in params or questions: terminals MUST ignore unknown
  keys. A key whose meaning must not be lost belongs in a new kind, not a
  new key.
- **New kinds**: listed in `hello`'s `protocols.question.kinds`. A program checks the list,
  and falls back to one of the four standard kinds when a kind is
  missing. Vendor kinds are named `<vendor>.<name>`, for example
  `beagleterm.scale`. A kind name without a dot is reserved for this
  specification. A vendor kind defines its own answer, within the
  `{choices, text}` shape.
- **New protocols on the endpoint**: listed in `hello`'s `protocols`,
  with methods in their own namespace, as `edit.*` is.
- **New methods**: an unknown method gets the standard JSON-RPC "method
  not found" error (-32601).
- **New outcome states**: a program MUST treat an unknown `state` other
  than `open` as closed with no answer.

## Relationship to other protocols

**[OSC 7501](https://www.superlogical.com/rex/docs/build/program-status) (Program Status).**
Report-only, and the fallback signal in this protocol. Its
`blocked:kind=question` tells the user that a program is waiting for an
answer in its terminal. This protocol is how the answer gets back without
the user going to that terminal. Its `kind=permission` corresponds to a
`confirm` question here. Its `kind=auth` has no equivalent here on
purpose (see [Secrets](#secrets)).

**[OSC 7577](https://www.superlogical.com/rex/docs/build/program-resume) (Program Resume).**
This protocol borrows its token rules (format, one per terminal, new on
every start, not passed on, removed for restricted children), its
treatment of `pid` as lifetime rather than security, and its threat-model
format. It does not borrow the in-band report and MAC, because a question
needs a reply channel, and a local socket that carries the reply can
carry the question as well. A resumed program is a new owner (see
[Lifecycle table](#lifecycle-table)).

**[MCP elicitation](https://modelcontextprotocol.io/specification/draft/client/elicitation).**
An MCP server asks its client for structured input, and the client
answers accept, decline, or cancel. This is close in spirit, and the
distinction between dismissing and answering matches it. MCP elicitation
goes from a server to the AI application that hosts it. This protocol
goes from any program to the terminal it runs in, so it also works for
scripts and installers that have no MCP client. MCP elicitation likewise
forbids asking for sensitive information.

**`SSH_ASKPASS`, `GIT_ASKPASS`, `SUDO_ASKPASS`.** These helpers are found
through the environment and ask the user for a credential when there is
no terminal. They are the nearest existing precedent for environment
discovery, but they ask for secrets, which this protocol forbids, and
each serves one tool.

**`dialog`, `whiptail`, `zenity`, `gum`.** These draw a question on the
terminal grid or in a desktop window. They need the user to be looking at
that terminal or that display, and the terminal cannot tell a question
apart from other output.

**Terminal-specific command-line tools and remote-control sockets**
(such as kitty's `kitten ask` and remote control, tmux `display-menu`,
and BeagleTerm's own `bctl notice` and `surface_ask` before this
protocol). They work, but each works only in its own terminal, so a
program needs separate code for every terminal. This protocol is what a
terminal's own tool can become a client of.

## Examples

The examples use the token `dummy-token-replace-me`. In real use the
token is random.

### The wire

A three-option question, asked and waited on in one request, bound to the
connection:

```
→ {"jsonrpc":"2.0","id":1,"method":"question.ask","params":{"token":"dummy-token-replace-me","app":"deploy","title":"Deploy v2.4.1 to which environment?","body":"The canary for **v2.4.1** passed. Production serves ~4k req/s.","wait":true,"expires":900,"questions":[{"id":"env","kind":"choice","options":[{"id":"staging","label":"Staging","detail":"No customer impact"},{"id":"prod","label":"Production","detail":"Customers see it at once"},{"id":"both","label":"Staging, then production","detail":"Production after 10 minutes of green staging"}],"recommended":["both"],"default":["staging"]}]}}
```

The reply arrives when the user chooses:

```
← {"jsonrpc":"2.0","id":1,"result":{"id":"q_N5mXc0aQ7r2LwT9e","state":"answered","key":null,"thread":null,"createdAt":"2026-12-06T15:03:41Z","expiresAt":"2026-12-06T15:18:41Z","closedAt":"2026-12-06T15:04:05Z","answer":{"questions":{"env":{"choices":["both"],"text":null}},"at":"2026-12-06T15:04:05Z"}}}
```

Or when the user dismisses it:

```
← {"jsonrpc":"2.0","id":1,"result":{"id":"q_N5mXc0aQ7r2LwT9e","state":"dismissed","key":null,"thread":null,"createdAt":"2026-12-06T15:03:41Z","expiresAt":"2026-12-06T15:18:41Z","closedAt":"2026-12-06T15:05:12Z"}}
```

A round of two questions:

```
→ {"jsonrpc":"2.0","id":7,"method":"question.ask","params":{"token":"dummy-token-replace-me","app":"setup","title":"Configure the cache","wait":true,"questions":[{"id":"store","kind":"choice","prompt":"Where should the cache live?","options":[{"id":"pg","label":"Postgres"},{"id":"redis","label":"Redis"}],"recommended":["pg"],"freeText":true},{"id":"warm","kind":"confirm","prompt":"Warm it on start?","required":false}]}}
← {"jsonrpc":"2.0","id":7,"result":{"id":"q_c1JqL0v8YtTzW4rB","state":"answered",…,"answer":{"questions":{"store":{"choices":[],"text":"SQLite on the local disk"},"warm":{"choices":["no"],"text":null}},"at":"…"}}}
```

Errors:

```
← {"jsonrpc":"2.0","id":1,"error":{"code":-32001,"message":"Unknown or revoked token","data":{"reason":"bad-token"}}}
← {"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"questions[0].options: 2 to 8 options","data":{"reason":"bad-request"}}}
```

### Shell, with the helper

The easy path. Exit status 69 means the protocol is not available, and
any other nonzero status means that the user did not answer here, so the
script asks on its terminal.

```sh
#!/bin/sh
ask=${PROGRAM_QUESTION_ASK:-program-ask}
if env=$("$ask" --app deploy --title "Deploy v2.4.1 to which environment?" \
           --option staging=Staging --option "prod=Production:Customers see it at once" \
           --option "both=Staging, then production" --recommend both 2>/dev/null); then
  :                                   # answered: env is staging, prod or both
else
  printf 'Deploy v2.4.1 to [s]taging, [p]roduction or [b]oth? [b] ' > /dev/tty
  read -r a < /dev/tty
  case $a in s*) env=staging ;; p*) env=prod ;; *) env=both ;; esac
fi
echo "$env"
```

A real script would also report OSC 7501 while it prompts, as in the
next example.

### Windows batch file, with the helper

```bat
@echo off
rem deploy-target.cmd: sets ENV to staging, prod or both.
if not defined PROGRAM_QUESTION_ASK goto ask_here
"%PROGRAM_QUESTION_ASK%" --app deploy --title "Deploy v2.4.1 to which environment?" ^
  --option staging=Staging --option prod=Production --option "both=Staging, then production" ^
  --recommend both > "%TEMP%\deploy-answer.txt"
if errorlevel 1 goto ask_here
set /p ENV=<"%TEMP%\deploy-answer.txt"
del "%TEMP%\deploy-answer.txt"
goto done
:ask_here
del "%TEMP%\deploy-answer.txt" 2>nul
choice /c spb /n /m "Deploy to [s]taging, [p]roduction or [b]oth? "
if errorlevel 3 (set ENV=both) else if errorlevel 2 (set ENV=prod) else (set ENV=staging)
:done
echo %ENV%
```

### Shell, speaking the protocol directly

This script asks through the protocol when it can, and otherwise asks on
the terminal while it reports OSC 7501. It needs `socat`. With OpenBSD
`nc`, use `nc -N -U "$PROGRAM_QUESTION_SOCKET"` in its place (`-N` shuts
down the write side after sending; without it, some builds never exit). The round is
bound to the shell's own pid, because the client half-closes its
connection after sending.

```sh
#!/bin/sh
# deploy-target: prints staging, prod or both.

ask_protocol() {
  [ -n "$PROGRAM_QUESTION_SOCKET" ] && [ -n "$PROGRAM_QUESTION_TOKEN" ] || return 1
  command -v socat >/dev/null || return 1
  # printf is a builtin, so the token never appears in the process list.
  reply=$(printf '{"jsonrpc":"2.0","id":1,"method":"question.ask","params":{"token":"%s","app":"deploy","title":"Deploy v2.4.1 to which environment?","bind":"process","pid":%s,"expires":900,"wait":true,"questions":[{"id":"env","kind":"choice","options":[{"id":"staging","label":"Staging"},{"id":"prod","label":"Production"},{"id":"both","label":"Staging, then production"}],"recommended":["both"],"default":["staging"]}]}}\n' \
            "$PROGRAM_QUESTION_TOKEN" "$$" \
          | socat -t 1000 - "UNIX-CONNECT:$PROGRAM_QUESTION_SOCKET") || return 1
  # Replies may contain whitespace anywhere JSON allows it. With jq:
  #   jq -r '.result.state' and jq -r '.result.answer.questions.env.choices[0]'
  state=$(printf '%s\n' "$reply" | sed -n 's/.*"state" *: *"\([a-z-]*\)".*/\1/p')
  case $state in
    answered) printf '%s\n' "$reply" | sed -n 's/.*"choices" *: *\[ *"\([A-Za-z0-9_.-]*\)".*/\1/p' ;;
    expired) echo staging ;;                           # our default
    dismissed) return 1 ;;                             # ask on the terminal instead
    *) return 1 ;;                                     # an error: bad-token, unavailable, ...
  esac
}

status() {  # OSC 7501: tells any terminal that implements it what we are doing.
  printf '\033]7501;state=%s:app=deploy%s\033\\' "$1" "$2" > /dev/tty
}

ask_terminal() {
  [ -t 0 ] || { echo "deploy-target: no terminal to ask; pass --env" >&2; exit 2; }
  status blocked ":kind=question:msg=$(printf 'Deploy v2.4.1 to which environment?' | base64 | tr -d '\n')"
  printf 'Deploy v2.4.1 to [s]taging, [p]roduction or [b]oth? [b] ' > /dev/tty
  read -r a < /dev/tty
  status working ""
  case $a in s*) echo staging ;; p*) echo prod ;; *) echo both ;; esac
}

ask_protocol || ask_terminal
```

On Windows, where the endpoint is a named pipe, use the Python or Node
example instead.

### Python

```python
#!/usr/bin/env python3
"""Ask which environment to deploy to. Prints staging, prod or both."""
import base64, json, os, socket, sys

ROUND = {
    "app": "deploy",
    "title": "Deploy v2.4.1 to which environment?",
    "questions": [{
        "id": "env", "kind": "choice",
        "options": [{"id": "staging", "label": "Staging"},
                    {"id": "prod", "label": "Production", "detail": "Customers see it at once"},
                    {"id": "both", "label": "Staging, then production"}],
        "recommended": ["both"],
    }],
}

def open_endpoint(path):
    if path.startswith("\\\\.\\pipe\\"):            # Windows named pipe
        return open(path, "r+b", buffering=0)
    s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    s.connect(path)
    return s.makefile("rwb", buffering=0)

def ask_protocol(rnd):
    path, token = os.environ.get("PROGRAM_QUESTION_SOCKET"), os.environ.get("PROGRAM_QUESTION_TOKEN")
    if not path or not token:
        return None
    try:
        with open_endpoint(path) as rw:             # the round is bound to this connection
            req = {"jsonrpc": "2.0", "id": 1, "method": "question.ask",
                   "params": {**rnd, "token": token, "wait": True}}
            rw.write((json.dumps(req) + "\n").encode())
            reply = json.loads(rw.readline())
    except (OSError, ValueError):
        return None
    result = reply.get("result")
    if not result or result["state"] != "answered":
        return None                                 # error, dismissed, ...: ask on the terminal
    return result["answer"]["questions"]["env"]["choices"][0]

def ask_terminal():
    if not sys.stdin.isatty():
        sys.exit("deploy-target: no terminal to ask; pass --env")
    msg = base64.b64encode(ROUND["title"].encode()).decode()
    with open("/dev/tty", "w") as tty:              # OSC 7501 while we wait
        tty.write(f"\033]7501;state=blocked:kind=question:app=deploy:msg={msg}\033\\")
        tty.flush()
        a = input("Deploy to [s]taging, [p]roduction or [b]oth? [b] ").strip().lower()
        tty.write("\033]7501;state=working:app=deploy\033\\")
    return {"s": "staging", "p": "prod"}.get(a[:1], "both")

print(ask_protocol(ROUND) or ask_terminal())
```

### Node

```js
// Ask which environment to deploy to. Node's net.connect takes a Unix socket
// path, or a \\.\pipe\ name on Windows.
const net = require("node:net");
const readline = require("node:readline");

function ask(round) {
  const path = process.env.PROGRAM_QUESTION_SOCKET, token = process.env.PROGRAM_QUESTION_TOKEN;
  if (!path || !token) return Promise.resolve(null);
  return new Promise((resolve) => {
    const sock = net.connect(path, () =>
      sock.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method: "question.ask",
        params: { ...round, token, wait: true } }) + "\n"));
    readline.createInterface({ input: sock }).once("line", (line) => {
      sock.end();
      const r = JSON.parse(line).result;
      resolve(r && r.state === "answered" ? r.answer.questions.env.choices[0] : null);
    });
    sock.on("error", () => resolve(null));
  });
}
```

## Decisions (rev 0.1)

The draft's open questions were settled on review as follows:

1. **One transport for both protocols.** This protocol and the
   [Program Open/Edit Protocol](program-edit.md) share the endpoint,
   token, framing and a single `hello`. The variables keep the
   `PROGRAM_QUESTION_` prefix. We intend to offer both protocols to the
   authors of OSC 7501 and 7577 once they have settled, and names may
   change then.
2. **A standard helper.** [`program-ask`](#the-program-ask-helper), named
   in `PROGRAM_QUESTION_ASK`, gives shell scripts and batch files a
   one-command way to ask.
3. **No remote forwarding** in 0.1. Remote programs use a session server
   on their own host, or OSC 7501.
4. **No `credential` kind** in 0.1. It is recorded as future work under
   [Secrets](#secrets).
5. **Sliders and rankings are vendor kinds,** such as BeagleTerm's
   `beagleterm.scale` and `beagleterm.rank`. They are not standard kinds.
6. **Answers are final.** A program that needs a different answer asks
   again.
7. **The arming delay is a SHOULD.**
8. **Records are bounded, and they are not deleted by age** (see
   [Lifecycle table](#lifecycle-table)).
9. **The program applies the default on expiry,** so an answer is always
   the user's.

## Revision history

| Date | Revision | Changes |
| --- | --- | --- |
| 2026-12-06 | 0.1 | First draft. Review decisions recorded: a shared transport and `hello`, the `program-ask` helper, no forwarding, bounded records. |

## Appendix A: BeagleTerm reference implementation

This appendix is informative. It describes how BeagleTerm implements the
protocol using posts. Each daemon provides a separate listener for
`question.*` and `edit.*`, authenticated with a per-process token.
BeagleTerm ships `program-ask` and `bctl ask` and sets
`PROGRAM_QUESTION_SOCKET`, `PROGRAM_QUESTION_TOKEN` and
`PROGRAM_QUESTION_ASK` in daemon-managed terminals. Other terminals need
not use this implementation.

### Where it lives

BeagleTerm's session server (the daemon) owns every pseudo-terminal it
spawns, on every host: the local machine, each WSL distro, and each SSH
workspace. **Each daemon is the terminal for its own pseudo-terminals.**
Remote programs therefore need no forwarding. A program on an SSH
workspace asks the daemon on that host, and the round reaches the window
over the bridge that already carries everything else, attributed with
the host's name.

A program behind an `ssh` or `docker exec` typed in a terminal has no
daemon on its side, so it gets no variables and falls back as described in
[Remote programs](#remote-programs).

### Mapping

The last column states the design BeagleTerm implements, not open work: the listener, the second token, rounds, and expiry are shipped. One difference: rounds use their own `PostRound` record beside `PostAsk`, and `PostAsk` holds a single question.

| Protocol | Baseline | Design |
| --- | --- | --- |
| Endpoint | The daemon socket speaks the full RPC behind a `.key` handshake. | A **separate listener** per daemon that speaks only `hello`, `question.*` and `edit.*`, and authenticates by token alone. It refuses peers it can identify as forwarders. Its path comes from `BeagleTermPaths` / `SocketPathBuilder` (per instance, within the `sun_path` limits). The Windows local daemon uses a named pipe. The full RPC never becomes reachable with only a question token. |
| Token | `BEAGLE_PROCESS_TOKEN`, per process (`ProcessTokens`), redacted live from output. | A **second token per process**, `PROGRAM_QUESTION_TOKEN`, issued and revoked together with the process token, and added to the same redaction. It is separate because the process token carries far more authority: mailbox, typing into terminals, surfaces. `PtyEnvironment` sets both variables. |
| Round | `Post` with `PostAsk` (one question: options, recommended, multiple, freeText). | `PostAsk` becomes a list of questions with `kind` (`choice`, `multi`, `text`, `confirm`), `prompt`, `min`/`max`, `required` and `default`. The current single question is a round of one. `Post` gains `ExpiresAt`, `Bind` (connection or pid with start time), and an `expired` resolution. |
| `app` | `PostFrom.Agent` (the agent BeagleTerm detects in the terminal). | Keep `Agent` as BeagleTerm's own observation, and add the program's claimed `app`. The card shows both and marks which is which. |
| Answer | `AnswerDelivery.Deliver` records the answer, raises the surface event under the post's thread, and wakes waiters (`Settled`). | Unchanged. `question.wait` is one more waiter on `Settled`, as `notice.waitAction` is. The wire answer is mapped to `{questions: {id: {choices, text}}}`. |
| Dismiss / withdraw / owner gone | `AnswerDelivery.Dismiss`, `Withdrawn`, `OwnerGone` (`poster-gone`). | Unchanged. `owner-gone` is `poster-gone` on the wire. Closing a connection-bound round's connection calls `Withdrawn` with reason `owner-gone`. A pid-bound round uses the process index the daemon already has. |
| Presentation | `PostCard` in the panel, the Inbox and the rail. A marker counts posts on the owner's terminal. Nothing takes focus (`post-placement.ts`). | Already meets "outside the grid", "no focus stealing", "never out of reach" (detached desktops keep their posts in the column and the Inbox) and "Show terminal". Add: a multi-question round as one card, an expiry countdown with the default, an arming delay, and attribution that separates verified terminal and host from the claimed app. |
| Body | `RichBody`: markdown with mermaid, charts and math, plus `https:` and `data:` images. | Rounds from this protocol render without fetching: `https:` images become click-to-load placeholders. Other posts keep loading them, as they do today. |
| Who answers | `post.answer` and `notice.answer` are window-only methods. The window claim is unverified (AGENTS.md, security item 6). | The question listener has no answering method. The window-only rule stays, and its known limit (a same-user process that claims to be a window) is the "drives the terminal's own interface" exclusion in the [Threat model](#threat-model). |
| OSC 7501 | `OscSignals` parses `blocked`. The OSC 7501 work in progress turns `blocked:kind=question` records into posts. | A post made from OSC 7501 is report-only: it says "waiting for your answer in the terminal" and offers Show terminal, with no reply box, because a reply would have to be typed into the program's input. When the same terminal has an open protocol round, the OSC 7501 record is folded into it and does not become a second post. |
| OSC 7577 | `Osc7577` / `ProgramResume` sets `OSC7577_TOKEN` per terminal. | Nothing shared. A resumed agent is a new owner and asks again. |

### Clients

- **`program-ask`** ships beside `bctl` in every payload (local,
  WSL, SSH), and the daemon sets `PROGRAM_QUESTION_ASK` to it.
- **`bctl ask`** (new) is a thin client of the protocol. It speaks
  only `PROGRAM_QUESTION_SOCKET` and works in any terminal that
  implements the protocol, not only BeagleTerm. `bctl notice post
  --option … --ask` and `notice wait` use the protocol when the
  variables are set, and fall back to `notice.post` on daemons that
  predate it.
- **MCP `notice_post {question}` and `notice_wait`** go the same way.
  `surface_ask`, forms, and `interview_*` stay BeagleTerm-specific,
  because mockups and sketches are beyond this revision. Their rounds are
  already posts, so the window treats every question the same way.
- **Vendor kinds.** The endpoint lists `beagleterm.scale` (with `min`,
  `max`, `step` and `labels`; the answer's `text` is the chosen number)
  and `beagleterm.rank` (with options; the answer's `choices` are every
  option id in the user's order). These are the interview's slider and
  ranking.
- **Skills.** `beagleterm-notices` leads its "Ask the user" section with
  `bctl ask` and this protocol, and says plainly that status
  updates, activity reports and OSC 7501 messages carry no answer back.
  That is the mistake this protocol exists to remove.

### Compatibility

- **Old daemon:** it sets no variables, so programs fall back, and
  `bctl` falls back to `notice.post`.
- **Old window on a new daemon:** a round is a post, and `notice.list`
  already shows posts with a question to old windows. A multi-question
  round reaches an old window as its first question plus the body,
  with a note that the round has more questions to answer in a newer
  window.
- **`notice.*`, `surface.*`, `post.*`:** unchanged wire shapes. The
  protocol is a new door into the same post, not a second store.

### Decisions for BeagleTerm

- Only rounds from this protocol drop automatic `https:` images. Other
  posts keep them.
- `bctl ask` and `bctl notice post --option` both stay
  documented. Both are clients of the protocol.
- A host with no BeagleTerm daemon gets no endpoint. Forwarding is
  forbidden, so such a host uses the OSC 7501 fallback.
