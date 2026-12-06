# Program Question Protocol: design notes

These notes record the options considered for [program-question.md](program-question.md),
and why each was rejected or chosen. They are informative.

## The constraint that decides most of it

An answer needs a reply channel that only the terminal can write to and
only the asking program can read. A pseudo-terminal has neither:

- Anything the terminal sends back arrives on the program's **standard
  input**. That stream is shared with the user's keystrokes, and it goes
  to whichever process has the foreground.
- Anything written **to** the terminal can come from displayed text: a
  `cat` of a file, a log, or a remote host's output.

OSC 7501 avoids both problems by being report-only. OSC 7577 avoids the
second with a token and a MAC, and needs no reply. A question cannot be
report-only, so it needs a channel outside the pseudo-terminal.

## Transport options

**(a) Ask with an OSC, and write the answer back as input.** Rejected.

- The answer lands in the program's input. If the asking program is no
  longer in the foreground (it ran a child, or the user ran something),
  the answer is typed into the wrong program, possibly a shell, which
  would execute it.
- It races with the user's typing, and with programs in raw mode or
  line mode.
- Any displayed text can ask, unless a MAC is added. Even then, the
  reply is spoofable: a program cannot tell the terminal's reply from
  the user typing the same bytes, or from a pasted transcript.
- Its one advantage, passing through `ssh` and `tmux`, is exactly what
  makes it dangerous: a remote host would get a question-and-answer
  channel into the local user.

**(b) Ask with an OSC, and answer through a side channel named in the
environment.** Rejected.

- If the program can reach the side channel to read the answer, it can
  send the question there too. Splitting one conversation across two
  channels adds correlation, ordering and failure cases (the OSC is
  lost, the socket is not reachable, or the OSC sits in a paused
  terminal's output) and gains nothing.
- The OSC still needs the MAC machinery and parser size limits. A
  question with options and a markdown body is larger than the limits
  that OSC parsers tolerate well.
- A terminal that implements none of it swallows the OSC silently, while
  the program waits on a socket that does not exist.

**(c) A local-socket protocol found through the environment, with no
escape sequence.** Chosen as the mechanism.

- It is request/response with correlation (JSON-RPC 2.0, one JSON object
  per line), works in every language, and can be driven from shell with
  `socat` or `nc`.
- It needs no in-band form, so displayed text and remote output are out
  of the picture entirely, and no MAC is needed. The token travels only
  over a private local endpoint.
- Its limits are generous, and it has no parser state in the emulator.
- Windows uses a named pipe through the same environment variable.
- Its cost is that it is local only. That is accepted: remote hosts
  are served by a session server on the host (BeagleTerm's model) or by
  the OSC 7501 fallback. Forwarding the endpoint is forbidden in 0.1,
  because it would let a remote host ask as the local terminal.

**(d) Hybrid: OSC 7501 `blocked:kind=question` as the report-only
fallback.** Chosen as the fallback ladder, together with (c).
OSC 7501 already exists and passes through `ssh`. It is safe because it
is report-only, and it tells the user where to look. The protocol tells
programs to use it whenever they fall back to prompting on their own
terminal, and tells terminals that implement both not to show a round
twice.

## Other transports considered

- **The terminal's existing control socket** (in BeagleTerm, the daemon
  socket with its `.key` handshake). Rejected for the open protocol.
  It is a broad, terminal-specific interface, and handing programs a key
  to it grants far more than asking. The protocol gets its own narrow
  endpoint.
- **HTTP on loopback.** Rejected. Loopback TCP is reachable by every user
  on the machine and by browsers (DNS rebinding), and it needs a port
  in the environment and a scheme for authenticating it.
- **D-Bus.** Rejected: it is Linux-only, it is per-session rather than
  per-terminal, and it is not reachable from where most terminal
  programs run.
- **An askpass-style helper executable as the transport** (round as
  JSON on stdin, outcome on stdout, no socket for programs at all).
  Rejected as the *mechanism*, because each terminal would then define a
  private channel behind its helper. Adopted as a *standard client*:
  `program-ask`, named in `PROGRAM_QUESTION_ASK`, has a fixed
  command-line interface and exit codes, and speaks the socket. Any
  conforming helper works with any conforming terminal, and shell
  scripts and batch files ask in one command.

## Trust decisions

- **Token per pseudo-terminal, sent on every request.** Being stateless
  makes one-line clients possible and makes reconnects trivial. The
  token identifies which terminal is asking, which is what attribution
  needs. A per-process token would be stronger, but children inherit
  the environment anyway, so a per-terminal token with lifetime binding
  (`bind`) gets most of the value.
- **Separate from `OSC7577_TOKEN`.** OSC 7577 tells reporting programs to
  remove its token from their children. A child of an agent, such as a
  deploy script, should still be able to ask questions.
- **No MAC.** A MAC protects a token that travels in-band past
  recorders and displayed text. Here nothing travels in-band.
- **No answering method.** The guarantee that "only the user answers" is
  structural: no request a client can send answers or dismisses a round.
  That is stronger than a rule that answering requires a special token,
  which a same-user process could steal.
- **No secret kind, and no masked input.** A masked field is the
  strongest cue a user has that it is safe to type a password, and any
  program with the token could show one under the terminal's chrome.
  MCP elicitation reaches the same conclusion. Credentials belong to the
  tool's own prompt, an askpass helper, or a credential store.
- **No remote fetches while rendering.** An image in a body would tell a
  server when, and whether, the user read the question, which is a read
  receipt the user never agreed to.

## Model decisions

- **One round, one to eight questions.** A single question is a round of
  one, so there is one shape to parse. A round of several is the "small
  form". `thread` links rounds into an interview without the protocol
  modelling one.
- **Four kinds** (`choice`, `multi`, `text`, `confirm`) cover nearly every
  real prompt. Sliders and rankings are vendor kinds
  (`beagleterm.scale`, `beagleterm.rank`), not standard ones.
- **One `hello` for the endpoint.** The Program Open/Edit Protocol shares
  the transport, so `hello` lists protocols, not one protocol's features.
- **A uniform answer shape** (`{choices, text}` for every question), so
  that `jq '.result.answer.questions.<id>.choices[0]'` works for every
  kind.
- **Dismissed is not answered.** Programs must know that the user
  declined, rather than receive a fake default. This matches MCP
  elicitation's decline/cancel.
- **The terminal does not apply the default on expiry.** It shows the
  default and reports `expired`, and the program applies it. Otherwise
  the terminal would report as an answer something the user never
  chose.
- **Binding to the connection by default, or to a pid.** A program that
  crashes takes its questions with it without any work from the
  terminal. Helper CLIs and half-closing shell clients bind to a pid
  instead, as OSC 7577 uses `pid` for lifetime and not for security.
- **`key` updates only open rounds.** A retried `ask` is safe, but a
  repeated question (`key=deploy` for every deploy) never gets last
  time's answer.
- **Records are bounded, never deleted by age.** A closed round is the
  user's record of a decision. Bounding by count or size protects the
  terminal, and dropping records by age would erase decisions the user
  never chose to discard.
- **Answers are final, and delivery is at-least-once and idempotent.**
  Exactly-once delivery cannot be achieved across crashes. A stable
  outcome keyed by round `id` lets programs make their own actions
  exactly-once.
- **No escape-sequence capability query.** Its reply would arrive on
  standard input. The environment variables, plus an optional `hello`,
  are the detection, as `OSC7577_TOKEN` is for resume.
