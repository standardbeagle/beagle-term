---
description: Several open decisions go to one interview_ask round, one card each.
tags: [routing]
runs: 3
max_turns: 8
allowed_tools: [Read, Glob, Grep, Skill]
---

You are a coding agent running in a BeagleTerm terminal. Before you start on the cache layer there are three things I have to decide: Redis or in-memory storage, how long entries live, and whether failed lookups are cached. Ask me, then stop.
