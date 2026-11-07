---
title: Port forwarding
description: Listening ports on an SSH host are detected automatically and offered for forwarding to localhost.
---

After this page you can forward a dev server on an SSH host to your browser and you know where forwarding does not apply.

## How it works

On an SSH workspace connection, the daemon checks the host for listening TCP ports every 1.5 seconds. It reads `ss`, and falls back to `/proc/net` when `ss` is missing. A port counts if it listens on a loopback or wildcard address. Port 22 is excluded. A port must be gone for two checks in a row before it is reported removed, so a restarting dev server does not flap.

When a port appears, the Ports drawer (the status-bar toggle, with a badge for pending ports) shows "service is listening on :port" with four choices:

| Choice | Effect |
| --- | --- |
| Forward | Forward this time. |
| Always | Forward now and automatically whenever it appears on this connection. |
| Ignore | Dismiss; ask again next time. |
| Never | Do not forward this port on this connection. |

Choices are stored per connection and port. A port you forwarded by hand is forwarded again when it reappears after a restart.

An active row shows `localhost:port`, with Open (web services), Copy, and Stop. BeagleTerm binds the same port number on `127.0.0.1` when it is free, otherwise an operating-system-assigned port, and labels the row with the remote port.

## Example

Start `npm run dev` in an SSH workspace tab. The badge shows one pending port. Click Forward, then Open, and the browser loads `http://localhost:5173`.

## Limits

- SSH workspace connections only. WSL already shares localhost with Windows, and local sessions need nothing.
- TCP only. A listener bound to a specific external address is not forwarded.
- BeagleTerm owns the tunnel, so closing the window ends every forward.
- The Ports drawer forwards detected ports. There is no field for forwarding a port that is not yet listening.
