# Agent chat summit: the drivers

Runs nine everyday tasks with a real agent twice, in BeagleTerm's panel and in a terminal, and keeps a recording,
screenshots and a log of every key press for each. The agent is Claude Code in `/claude`, or with `--agent agy`
Google's Antigravity CLI in `/acp`. `--agent codex --side panel` drives codex-acp through the same panel, as a check; it has no terminal side. The tasks, the scoring sheet and the results
are in `docs/design/claude-panel-summit/`.

```bash
scripts/claude-summit/fleet.sh                                  # everything, on a runner
FLEET_NAME=claude-summit-p1 scripts/claude-summit/fleet.sh --side panel --tasks 1,2,3   # a part; parts can run side by side
FLEET_NAME=acp-p1 scripts/claude-summit/fleet.sh --agent agy --side panel --tasks 1,2,3
SUMMIT_TURNS=3 scripts/claude-summit/fleet.sh --tasks 8         # a short version of the long chat, to test the driver
scripts/claude-summit/run.sh --prepare && scripts/claude-summit/run.sh   # directly on a Linux machine; for agy give both --agent agy
```

- `lib/claude.mjs` and `lib/agy.mjs` describe an agent: its commands, its panel, its prompts, its sessions and its refusals. The drivers
  and the tasks take that description and name no agent themselves.
- Evidence lands in `~/.cache/agent-work/claude-summit/<name>/`, never in git.
- It uses the runner's own sign-in of the agent in place. It never reads or copies it. The sessions cost a little of
  that account's allowance: the model is Haiku for Claude Code and Gemini 4 Neon (high) for agy.
- Claude Code's version is pinned (`SUMMIT_CLAUDE_VERSION`) and kept apart from the machine's own install, which is
  read-only inside the sandbox. Keep the version and the scoring sheet the same to compare two rounds.
- agy's own installer only has the newest version. The first run keeps the machine's agy if it is the pinned one
  (`SUMMIT_AGY_VERSION`), and stops at once if it is not: start the part again, another runner may have it. agy sees an empty `~/.gemini` with only the sign-in in it, read-only.
- Both sides start without user settings, plugins and MCP servers. Claude Code asks before edits on both sides; agy's
  terminal asks before commands only.
- Task 9 (expired sign-in, used-up limit) talks to a stand-in server on loopback with a made-up token. Yesterday's
  session in task 6 is real; Claude's is dated back 26 hours, agy's is minutes old.
- What an agent can't be made to do on either side is written in the log as `NOT POSSIBLE` and is not scored.
- Needs `bwrap`, `tmux`, `node` and a sign-in of the agent; `ttyd` is fetched once and checked by its hash.

## Judging

```bash
R=~/.cache/agent-work/claude-summit
scripts/claude-summit/judge-evidence.py claude $R/judge $R/<run> ...    # a later run replaces the tasks of an earlier one
```

It writes one text file for all judges and one sheet of pictures per task. `judge-intro.md` stands at its top, with
`judge-notes-<agent>.md` in it: bring the notes up to date for the round (what was mocked, what went differently), and read the result before it goes out.
Then run the summit panel with `docs/design/claude-panel-summit/scoring-sheet.md`, unchanged.
