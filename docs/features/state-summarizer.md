# State summarizer (optional)

When a terminal does not say what it is doing, or said it long ago, the session server can ask a
cheap model to read the terminal's visible screen and guess. The guess is a short title and one of
four states: `needs-input`, `working`, `idle` or `done`. The window shows it on the dock card as
"≈ title · inferred", in a quieter style, with the model named on hover.

It is an add-on. The main app needs nothing new for it, and with nothing to run it on, it is off.

## What runs it

The user's own `claude` CLI, found the way the daemon finds every agent CLI (the user's shell PATH,
`AgentExecutableResolver`):

```sh
claude -p --model claude-haiku-5-5 --output-format text --tools "" --strict-mcp-config \
  --no-session-persistence --system-prompt "<label this screen>"      # the screen goes on stdin
```

- It signs in the way the user's CLI already does.
- When the host's session server holds an `ANTHROPIC_API_KEY` (Settings > Secrets, allowed on that
  host), the key is handed to the CLI in its environment and the CLI runs `--bare`: no hooks, no
  plugins, the key as its only credential. The key is never in an argument, a log or a prompt.
- It runs with no tools and no MCP servers, in an empty temporary directory (no project's CLAUDE.md
  is read), with the terminal identity variables (`BEAGLE_PROCESS_*`, `TMUX*`) removed.
- No `claude` on the host means no summarizer. The daemon log says which at start:
  `state summary: on, claude CLI (claude-haiku-5-5, its own sign-in)` or
  `state summary: off (no claude CLI on this host)`.

## When it runs

All of these must hold (`ScreenStateSummarizer`):

- **The terminal's own word is missing or stale.** It runs an agent CLI, or a program the classifier
  cannot read (`unknown`), and it has never reported its state, or its newest report is more than 10
  minutes older than its latest output. "Its own word" is any OSC 7501 record, RPC report
  (`process.reportActivity`) or lifecycle hook. So a Claude Code terminal with this plugin's hooks is
  never guessed at while its hooks speak.
- **The screen changed, then went quiet.** There has been no output for 5 seconds, and the redacted
  screen differs from the last one read for this terminal.
- **Rate limits.** At most one guess per terminal every 2 minutes, at most 30 calls an hour for the
  whole daemon, and one call at a time. A call that takes more than 45 seconds is killed.

## What leaves the host

Only the bottom 60 rows of the screen, at most 6000 characters, after redaction (`ScreenRedactor`):

- every secret this daemon holds and every live process token (the same redaction terminal output
  already gets);
- then anything that looks like a credential, which no stored secret names: provider keys
  (Anthropic, OpenAI, GitHub, GitLab, Slack, AWS, Google, npm, Stripe), bearer/basic/token
  credentials, JWTs, private-key blocks, `password=` / `api_key:`-style assignments, a URL's
  `user:password@`, and any run of 40 or more characters that mixes letters and digits.

The redaction is deliberately over-eager. A model needs the shape of a screen, never a key.

## The guess on the wire

`process.activity` and `process.listActivity` carry it as `inferred`:

```json
"inferred": { "state": "needs-input", "title": "Asks to approve the deploy", "at": 1797441000000,
              "model": "claude-haiku-5-5", "inferred": true }
```

- **The program's own word always wins.** `inferred` is sent only while nothing the program said is
  newer than the screen the guess was made from (`at` is that screen's last output). An OSC 7501
  report, RPC report or hook after it hides it at once.
- **A guess never changes `state`.** The activity verdict, attention, the Inbox and auto-continue
  follow the daemon's own rules only. The guess is display text, re-checked by the page
  (`readInferred`), and never acted on.
- **An answer ends a guessed question.** A `needs-input` guess is gone once a key that can answer it was
  typed, also when that happened while the model was still reading the screen.
- **The why-line repeats a guessed question.** While the daemon reads the terminal as idle or quiet, or knows no
  status, a `needs-input` guess is said there too: "Idle · may be waiting on you, by its screen: …". Not for
  a terminal the user ignores.
- The title is control-free, has invisible formatting removed, is redacted again and is at most 80
  characters.

## Turning it off

Set `BEAGLE_STATE_SUMMARIZER=off` in the session server's environment. It then does not look for a
model at all. `BEAGLE_STATE_SUMMARIZER_MODEL` names another model for the CLI (default
`claude-haiku-5-5`).

Each host's session server decides for itself: a remote host summarizes with its own `claude` CLI,
or not at all.
