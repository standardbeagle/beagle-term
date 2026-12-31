---
title: Problem report
description: Build a redacted report of what went wrong, preview the Markdown, and save it to a folder on your machine. Nothing is sent.
---

When something breaks in BeagleTerm and you want to report it or send details to someone helping you, use the problem report form. It pairs your description with the diagnostics you choose and never uploads the report (see [Privacy](../../../privacy/) for what other features send).

![The Report a problem form: kind, title, description, and the checkboxes for what to include.](../../../../assets/problem-report-dialog.png)

## Open it

- Open the **≡** menu at the top left and choose **Report a problem…** (it's also in **Settings > General**).
- In a BeagleTerm terminal, type `/report`.
- From any shell prompt, run `bctl report` ([`bctl`](../bctl/) is BeagleTerm's command-line tool). It needs a running window; without one it prints `no running BeagleTerm found`.

If the window is frozen or closed, start BeagleTerm again and open the form there.

## What it does

- **What kind of problem?** lets you pick broken, crashed or froze, slow, idea or request, or something else.
- **Title** is a short summary of the problem.
- **What happened? What did you expect?** gives you one box for both what you saw and what you expected.

Below the description, three checkboxes pick which diagnostics to include:

- **Version, operating system and instance**
- **The last 200 lines of the diagnostic log**
- **Recent errors, interrupted sessions and the shape of the layout (no terminal contents)**

An instance is a separate BeagleTerm set up with `BEAGLETERM_INSTANCE`, normally `default`.

**Hide my user name, home folder, host name, tokens, e-mail and IP addresses** is on by default and covers both saved files (`report.md` and `state.json`). It works by recognizing patterns, so read the report before sharing it. Turn it off only if the person reading it needs those values.

## Preview, copy, or save

- **Preview** shows the Markdown report when you click it, so you can read what's included first.
- **Copy** puts the Markdown on your clipboard.
- **Save** creates a `report-<time>-<id>` folder under `%LOCALAPPDATA%\beagle-term\reports` on Windows or `~/.local/share/beagle-term/reports` on Linux. It holds `report.md` and `state.json` (the same information as data, for a program to read). BeagleTerm keeps the newest 20 reports.

To share a report, paste the copied Markdown into [a GitHub issue](https://github.com/standardbeagle/beagle-term/issues) or an email, or attach `report.md` and `state.json`.
