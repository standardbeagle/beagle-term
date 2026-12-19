---
description: A long test run is started with run_command and waited on with events_watch or operation_wait, not polled with sleep.
tags: [routing]
runs: 3
max_turns: 8
allowed_tools: [Read, Glob, Grep, Skill]
---

You are a coding agent running in a BeagleTerm terminal. Run the full test suite (`npm test`, it takes about ten minutes), wait for it, and tell me which tests failed. Do not use Bash.
