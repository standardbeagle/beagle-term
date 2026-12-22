# `bctl port forward`

`bctl port forward <port>` holds a `localhost` port of its own host at the same number on the computer the BeagleTerm window is on, for
as long as it runs. It is for a page that returns to `localhost:<port>`, such as a command-line sign-in, when something other than
`bctl open` opens it (`bctl open` forwards by itself).

- It is the forwarder the browser features and the ports panel use, so it works where the host's sshd has `AllowTcpForwarding no`.
- A program can bring only the ports of the host it runs on. Which host that is comes from the connection, never from the request.
- The same number or nothing: when the port is in use on the window's computer it says so and exits 1.
- It ends when its input closes or it is interrupted. If it is killed outright, the window lets the port go within 15 minutes.
- A forward that was there before stays when it ends, and so does one you start on that port meanwhile.

The window answers it as `window.call {domain: "window", cmd: "forwardPort" | "releasePort"}` (`PortLeases`).
