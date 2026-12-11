---
title: Your first session
description: Run a command, open a remote host, close the window, and get everything back.
---

After this page you have seen the three behaviours the rest of the documentation builds on: output as objects, remote sessions, and persistence.

## Run a command

Type this in the first tab:

```bash
ls -la | Select-Object -First 5
```

The line parses as bash, runs through PsBash, and keeps its objects through `Select-Object`, so the result is a table rather than plain text. See [Cross-platform bash](../features/bash/).

## Open a remote host

```text
/wsl Ubuntu-24.04
/workspace dev@build-box
```

The first connect to a host uploads the session server, which takes longer than later connects. Both commands open a session served by a daemon on that machine. See [Remoting](../features/remoting/).

## Close the window

Start something slow in the remote tab, for example `sleep 600`. Close the BeagleTerm window, then open it again. The tab returns with the command still running. To detach a single tab instead, press Ctrl+W; it moves to the Detached list in the sidebar and can be reattached. See [Persistence](../features/persistence/).
