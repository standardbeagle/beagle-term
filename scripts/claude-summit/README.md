# Claude panel summit: the drivers

Runs nine everyday tasks with real Claude Code twice, in BeagleTerm's `/claude` panel and in a terminal, and
keeps a recording, screenshots and a log of every key press for each. The tasks, the scoring sheet and the results
are in `docs/design/claude-panel-summit/`.

```bash
scripts/claude-summit/fleet.sh                                  # everything, on a runner
FLEET_NAME=claude-summit-p1 scripts/claude-summit/fleet.sh --side panel --tasks 1,2,3   # a part; parts can run side by side
SUMMIT_TURNS=3 scripts/claude-summit/fleet.sh --tasks 8         # a short version of the long chat, to test the driver
scripts/claude-summit/run.sh --prepare && scripts/claude-summit/run.sh   # directly on a Linux machine
```

- `lib/claude.mjs` describes the agent: its commands, its panel, its prompts, its sessions and its refusals. The drivers
  and the tasks take that description and name no agent themselves.
- Evidence lands in `~/.cache/agent-work/claude-summit/<name>/`, never in git.
- It uses the runner's own Claude Code sign-in in place. It never reads or copies it. The sessions cost a little of
  that account's allowance: the model is Haiku unless `--model` says otherwise.
- Claude Code's version is pinned (`SUMMIT_CLAUDE_VERSION`) and kept apart from the machine's own install, which is
  read-only inside the sandbox. Keep the version and the scoring sheet the same to compare two rounds.
- Both sides start without user settings, plugins and MCP servers, and ask before edits.
- Task 9 (expired sign-in, used-up limit) talks to a stand-in server on loopback with a made-up token. Yesterday's
  session in task 6 is real, but dated back 26 hours.
- Needs `bwrap`, `tmux`, `node` and a Claude Code sign-in; `ttyd` is fetched once and checked by its hash.

## Judging

```bash
R=~/.cache/agent-work/claude-summit
scripts/claude-summit/judge-evidence.py $R/judge $R/<run> ...    # a later run replaces the tasks of an earlier one
```

It writes one text file for all judges and one sheet of pictures per task. `judge-intro.md` stands at its top: bring it
up to date for the round (versions, what was mocked, what went differently), and read the result before it goes out.
Then run the summit panel with `docs/design/claude-panel-summit/scoring-sheet.md`, unchanged.
