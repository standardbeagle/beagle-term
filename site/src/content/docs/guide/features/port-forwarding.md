---
title: Port forwarding
description: Forward a dev server on an SSH host to your browser without ssh -L, restore forwards across restarts, and forward ports with bctl.
---

When your project lives on an SSH server, you connect to it by typing `/workspace demo@build-server` in BeagleTerm's command bar (see [Remoting](../../features/remoting/)). Running `npm run dev` there prints `http://localhost:5173`. That `localhost` is the server's, not yours, so your browser finds nothing.

Normally you'd open a second terminal and type an `ssh -L` command from memory just to view the page.

Instead, BeagleTerm's **session server**—the background program on that host that keeps your terminals alive—notices the listening port, and your BeagleTerm window offers to forward it. Click **Forward**, then **Open**, and the page loads in your browser.

## Forwarding a dev server

![BeagleTerm forwarding a dev server detected on build-server port 5173, with the shop page opening beside the terminal](film:port-forwarding)

1. In that connected session, start your dev server, such as `npm run dev`.
2. Within a couple of seconds, **port 5173 wants forwarding** appears in the status bar (with `+N` if others are waiting). Click it to open the **Ports** drawer.
3. In the drawer, you'll see a prompt like "node is listening on :5173" (or "A service is listening on :5173" when unnamed) with the host name below; click **Forward**.
4. The row turns active and shows `localhost:5173`. Click **Open**, and the page loads in your browser.

You can also open **Ports** from the status bar's `⋯` menu under **Forwarded ports**, or pick **Ports** in the command palette. The **Ports** drawer shows the ports of the host your current desktop's command bar points at and notes when prompts wait on another desktop.

## Choosing what happens to a port

Each prompt gives you four choices:

| Choice | What it does |
| --- | --- |
| **Forward** | Forwards the port now and restores it after restarts or reconnects until you click **Stop**. After **Stop**, it isn't restored automatically, though the row keeps a **Forward** button to start it again. |
| **Always** | Forwards the port now and whenever it appears on this connection. Clicking **Stop** only ends the current tunnel; the forward comes back the next time the port appears. The row names the saved answer and has **Ask again** to forget it; a running tunnel stays up until **Stop**, and you're asked the next time the port appears. |
| **Ignore** | Dismisses the prompt without saving a rule. The row stays with a **Forward** button, and BeagleTerm asks again the next time the port appears. |
| **Never** | Stops future prompts and auto-forwarding on this connection. Clicking **Forward** on the row or running `bctl open` still forwards it without changing the **Never** rule. The row names the saved answer and has **Ask again** to forget it, so you're asked the next time the port appears. |

BeagleTerm saves **Forward**, **Always**, and **Never** per SSH connection and port on your computer.

## Using a forwarded row

An active row shows `localhost:5173` (with its service or process name) and up to three buttons:

- **Open** opens the address in your system browser (or a BeagleTerm browser panel via **Open web pages in** in Settings), using `https://` for `443` and `8443` and `http://` otherwise. It appears on every forwarded row except known non-web services like PostgreSQL (`5432`).
- **Copy** copies `localhost:<port>` to your clipboard.
- **Stop** closes the tunnel.

If `5173` is already taken on your computer, BeagleTerm binds an open local port on `127.0.0.1`, labels the row `localhost:54321 → remote :5173`, and uses that local port for **Open** and **Copy**.

A listening port that isn't forwarded yet appears in the drawer as `:5173` beside a **Forward** button so you can forward it by hand. Because the drawer only works on ports already listening, it has no field to enter a port ahead of time; use `bctl port forward` below when you need one before a server starts.

## If no prompt appears

If your server is listening and nothing appears in the status bar, check three things:

- **You answered for this port before.** Open the **Ports** drawer to look for its row: it may already be forwarded from an earlier **Forward** or **Always** choice, or waiting with a **Forward** button if you chose **Ignore** or **Never**.
- **The listener isn't eligible.** BeagleTerm skips UDP sockets, listeners bound to a single outside IP address, `127.x` addresses other than `127.0.0.1` (such as a host's own DNS on `127.0.0.53`), and SSH's port `22`.
- **It isn't an SSH workspace connection.** Automatic forwarding only runs on SSH hosts connected as a workspace (see [Remoting](../../features/remoting/)).

If starting a tunnel fails, BeagleTerm shows a **Port forward refused** notice with the reason. Check that the program is still listening on the host, then click **Forward** on its row again.

## What survives restarts and reconnects

The remote session server notices listening ports (and can relay tunnel traffic when needed), while your BeagleTerm window asks for confirmation and holds the tunnels. Closing the window ends all of your tunnels, and losing an SSH connection ends the tunnels on that connection, even though your dev server keeps running on the host (see [Persistence](../../features/persistence/)).

When a port returns, BeagleTerm restores only a **Forward** you haven't stopped or an **Always** tunnel; forwards made by `bctl` don't come back:

- **Dev server restarts:** A port has to be gone for about three seconds before its tunnel closes, so a quick restart won't drop and recreate the tunnel. After a longer stop, the row disappears and returns when the server listens again.
- **Reconnects and reopened windows:** When the connection returns or you reopen the workspace, the session server reports what's already listening and your tunnels come back.

## Forwarding from the command line

There's no slash command for port forwarding, so use `bctl` (BeagleTerm's command-line tool) from a remote SSH terminal.

Use `bctl port forward` when a program needs that exact local port number—for example, a sign-in flow that returns to `localhost:4000`—or when nothing is listening yet:

```bash
bctl port forward 4000
```

`bctl port forward <port>` binds that exact local port instead of remapping, exiting with status `1` if it can't. It prints a confirmation such as `localhost:4000 on the window's computer is this host's port 4000 until this ends` and holds the tunnel until you press `Ctrl+C` or, in a script, until the script ends. Because it keeps that terminal busy, start your server in another one.

To open a remote web page directly from the host terminal:

```bash
bctl open http://localhost:5173
```

`bctl open` (and host tools using `$BROWSER`) forwards the port automatically and shows **Opened in your browser** (or **Opened in a browser panel**). These forwards aren't saved for restarts and ignore **Never**.

## How detection works and where it applies

It works for SSH hosts. A local terminal already runs on your computer, and WSL shares localhost with Windows in its own way, so BeagleTerm doesn't forward ports there.

Every 1.5 seconds, the remote session server checks for listening TCP sockets on `127.0.0.1`, `::1`, or `0.0.0.0` and `::` (every address of the server), including ports already open when you connect.

BeagleTerm still forwards ports when `sshd` sets `AllowTcpForwarding no`: it relays the traffic through the remote session server instead, provided that host runs an up-to-date session server.
