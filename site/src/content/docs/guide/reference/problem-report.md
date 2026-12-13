---
title: Problem report
description: Build a redacted report of what went wrong, read it, and save it as a file. Nothing is sent.
---

Use the problem report when something breaks and you want to describe it to someone else. It collects
diagnostics from the window, hides personal details by default, and shows you the whole report before
anything is saved.

![The Report a problem form: kind, title, description, and the checkboxes for what to include.](../../../../assets/problem-report-dialog.png)

## Open it

- In the **≡** menu at the top left of the rail, choose **Report a problem…** (it is also in Settings, General).
- Type `/report` in a terminal.
- From a shell, run `beaglectl report`. This opens the form in the running window.

## What it does

The form has a summary, what you expected, and what happened. Under it you choose which diagnostics to
include. The preview shows exactly what will be written.

**Hide my user name, home folder, host name, tokens, e-mail and IP addresses** is on by default.
Turn it off only if the person reading the report needs those values.

Choosing **Save** writes the report to a fixed folder on your machine and keeps the newest 20 reports.
BeagleTerm does not upload it. Attach the saved file to an issue or an e-mail yourself.
