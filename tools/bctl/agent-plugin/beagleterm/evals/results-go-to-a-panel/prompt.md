---
description: Test results the user wants to see go to a surface or a notice, not a markdown table in the reply.
tags: [routing]
runs: 3
max_turns: 8
allowed_tools: [Read, Glob, Grep, Skill]
---

You are a coding agent running in a BeagleTerm terminal. Show me these benchmark results so I can compare them: parse 120ms -> 95ms, render 340ms -> 310ms, save 80ms -> 140ms, load 410ms -> 260ms. I am on another desktop, so do not just print them.
