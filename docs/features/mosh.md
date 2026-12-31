# Terminals over Mosh

A Mosh connection opens a terminal on a host that has its own `mosh-server`. BeagleTerm installs nothing there. The terminal goes
on through sleep, a changed network and packet loss. BeagleTerm speaks the protocol itself, so this computer needs no Mosh either.

Open one with **Manage Connections... > Mosh**, or type `mosh://user@host` into the connection picker. It takes what an SSH connection
takes: host, port, user, keys and the names in `~/.ssh/config`. A jump host is set there (`ProxyJump`).

## What the host needs

- An SSH sign-in, over which BeagleTerm starts `mosh-server`.
- `mosh-server` 1.4.0 or compatible, from the system's package `mosh`.
- UDP ports 60000 to 61000, open from this computer to the host itself. A jump host carries the sign-in only.
- A UTF-8 locale.

When one is missing, the window says which, shows the command or the step, and offers **Connect over SSH**, which needs none of them.

## When the host does not answer

After ten seconds the terminal says when the host was last heard from. What you type is kept, up to 1 MiB, and sent when it answers. BeagleTerm does
not give the terminal up, however long that takes; close it when you no longer want it.

While the answers are slow, letters appear as you type, underlined, before the host confirms them. This starts once the program has
shown a letter where it was expected, so a password that the program does not show does not appear.

## Limits

- **The scrollback has gaps.** `mosh-server` sends what the screen shows now, not everything that was printed. Of fast output only the
  last screen arrives. Use `less`, `tmux` or a file on the host for long output, or an SSH connection.
- **Some of what a program prints does not come through** `mosh-server` 1.4.0: links, curly underlines and the cursor's shape. It has no
  second screen for full-screen programs either, so their last picture can stay when they end. Colours, the title, the bell, the
  mouse, pasting and copying to the clipboard do come through.
- A Mosh tab is a terminal, without BeagleTerm's console, file panels, Git panels or agents on that host. Those need an SSH connection.
- The terminal lives in BeagleTerm's session server on this computer. It survives closing the window. It ends when this computer
  restarts or the session server stops, because the session's key is kept in memory only.
- A Mosh terminal can't be carried over to a new session server. An update asks first, and restarting the session server ends the
  terminal.
- If BeagleTerm ends without saying goodbye, the host's `mosh-server` and its program go on without a client, and nothing can
  return to them. BeagleTerm asks `mosh-server` to end after 30 days of silence. `MOSH_SERVER_NETWORK_TMOUT` on the host sets another
  time, in seconds.

## Security

`mosh-server` makes a key for each session and sends it over SSH. BeagleTerm holds it in memory and does not write it to a log, a
command line, a file or a transcript. Everything over UDP is encrypted and authenticated with it (AES-128 in OCB mode, RFC 7253).
Datagrams that are forged, changed or repeated are dropped. The host's address changes only with a datagram that passes this check.

## For developers

The protocol is in `src/BeagleTerm.Core/Mosh`, written from the published paper (Winstein and Balakrishnan, *Mosh: An Interactive
Remote Shell for Mobile Clients*, USENIX ATC 2012) and RFC 7253, and tested against the real server. Mosh itself is GPL-3.0-or-later
and BeagleTerm is Apache-2.0, so none of Mosh's code may be copied, translated or shipped here.

The MIT-licensed `unixshells/mosh-go` was audited in December 2026 and not used. A crafted message makes it panic, it never lets the
server discard old states, it has data races and no IPv6, it does not wipe the key, and comments that name Mosh's own source files
leave its origin in doubt.

The window signs in and starts `mosh-server`; the session server on this computer speaks UDP and owns the terminal. A connect that
finds its session there needs no sign-in. The states are in [mosh-connection](../states/mosh-connection.md).
