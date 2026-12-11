---
title: Live output
description: Commands that return objects render as interactive tables and git panels instead of text.
---

After this page you know which outputs become interactive and what you can do with them.

## Objects, not text

The shell is PowerShell with a bash layer, so many commands return objects. The daemon converts them and the window renders a widget instead of printing columns: file listings, processes, services, network listeners, code search results, and database query results each get a grid, and builds, test runs, and progress get their own cards.

Interactions that exist today:

- Expand a directory row in place and navigate by keyboard.
- Run a row action on the item. Actions run on the session that produced the row and refuse to run if that session is gone; they are never rerouted to another host.
- Watch a process list live, with CPU, working set, threads, and handles updating.
- Drop files onto a listing to upload them. See [File transfer](../../features/file-transfer/).

The table does not sort or filter yet. The demo below is a stand-in for the feel of an interactive table, built for this page with sample rows.

import LiveTable from '../../../components/LiveTable.astro';

<LiveTable />

## Git panels

`git status` in a repository opens a git panel beside the terminal. Each panel is bound to the repository it was spawned from, not to the session's current directory. Running `git status`, then `cd ../web`, then `git status` yields two panels.

- Disconnect freezes a panel. It keeps its last data, marked stale, and Reconnect resumes it.
- Close removes it.
- A status panel offers Fetch, Pull, staging, and commit.

## Read-only database browser

`/db file.sqlite` opens a SQLite file read-only on the session's host, with one SELECT per query, a memory guard, and a query timeout.
