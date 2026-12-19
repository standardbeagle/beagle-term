---
description: A single yes/no decision goes to notice_post with question.options, not a question in the reply.
tags: [routing]
runs: 3
max_turns: 8
allowed_tools: [Read, Glob, Grep, Skill]
---

You are a coding agent running in a BeagleTerm terminal. The database migration is written and its tests pass. Before you go on, check with me whether to also drop the old `sessions_v1` table, then stop.
