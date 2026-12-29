---
paths:
  - "src/BeagleTerm.SessionServer/HubGuard/**"
  - "src/BeagleTerm.SessionServer/AgentProcessDetector.cs"
  - "tools/bctl/guard*.go"
---

# The hub guard

**An agent's build and test steps on a hub are judged by the daemon, for every agent** (`HubGuard/HubStepGuard`). Where
the host's tman config sets a `run-ceiling` (tman's statement that runs there are held small: the fleet's agent hub),
every terminal gets `hub-guard/` first on PATH: one two-line `sh` shim per tool (`go`, `dotnet`, `npm`, `pnpm`, `yarn`,
`bun`, `cargo`, `pytest`, `make`), written by the daemon, that execs `bctl guard run <tool> -- args`. bctl finds the
tool past the shims and asks `guard.check`; the daemon walks the asker's parents from `/proc` up to itself, and a
step with an agent process (`AgentProcessDetector.Match`) above it is the agent's: heavy → refused with the
run-ceiling's own `advice` naming the command (exit 126), small → run under tman's cap in `hub-steps`; the user's own
step at a prompt, one that is not a build or test, and one whose asker's environment has the override
(the run-ceiling's `override-env`, on the hub `FLEET_HUB_OK=1`) run as they are. bctl decides nothing and a daemon that does not answer (5s) runs the
tool — fail open, on purpose: a broken guard must never stop a terminal — and leaves one JSON line in the instance's
state directory, `hub-guard-fail-open.jsonl` (tool and first argument only, 1 MB then one `.1` generation), so a guard
that is not guarding is a record, not a mystery. This replaced relying on per-agent hooks: Claude Code's PreToolUse hook covered Claude only, codex runs a hook
only after a per-user trust step, opencode and agy have none, and on 2026-12-18 codex sessions ran raw `go test` /
`go vet` on the hub at 80-86% CPU. It is a guard against an agent's ordinary command line, not a sandbox (an absolute
path or `python -m pytest` passes it; tman's run-ceiling still caps every run). `BEAGLE_HUB_GUARD=off` (daemon or
session) turns it off, `on` turns it on without a run-ceiling; only the real daemon writes shims
(`HubStepGuard.ShimRoot`), so no test reads a developer's tman config.

**A step runs once, though the next tool on PATH may hand it back.** tman's own shims (`~/.local/share/tman/shims`) look
the tool up from the front of PATH, find the guard, and know a step again only by its pid. So bctl sends two paths:
`real`, the next tool past the guard (perhaps tman's shim), and `bare`, the next one that is no wrapper
(`guardIsWrapper`). What the daemon puts under `tman run` is always `bare`: the shim there is a new pid, and on 2026-12-28
one `go vet .` became 17 nested runs that way. A step already inside a `tman run` below its agent (`HubStepGuard.Above`)
is judged but not wrapped again, and runs `bare`; so does a step no daemon answered for, and one that came back to the
same process (`BEAGLE_HUB_GUARD_PASS`, pid and tool). Everything else runs `real`, so tman's shim keeps applying to the
user's steps. A new wrapper on PATH that looks tools up again belongs in `guardIsWrapper`;
`TestGuardAndTmanShimRunAStepExactlyOnce` runs guard and shim in both orders.
