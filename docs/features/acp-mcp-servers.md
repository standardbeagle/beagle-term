# MCP servers for `/acp` agents

An `/acp` agent (Antigravity, opencode, Codex, Cursor, Copilot) is given MCP servers at `session/new` and
`session/load` (ACP `mcpServers`). Before this it was given none, so an agent chat had neither BeagleTerm's own
tools nor any the user chose.

## What an agent is offered

The daemon on the host that runs the agent decides (`AcpMcpOffer`). The window passes what the user set in
**Settings → Add-ons** with each `acp.create` as `mcp: {beagleterm, servers}`, and decides nothing.

1. **BeagleTerm's own server, `beagleterm`.** Offered by default as stdio: `bctl mcp` from the install the
   daemon runs from, with `BEAGLE_PROCESS_ID`, `BEAGLE_PROCESS_TOKEN`, `BEAGLE_DAEMON_SOCKET` and the instance name.
   It is off when:
   - the daemon's environment has `BEAGLE_AGENT_PLUGIN=off`, the same switch terminals use;
   - the Settings switch is off (`mcp.beagleterm: false`);
   - the install has no `bctl`.
2. **The user's servers.** Only the ones listed in Settings. The daemon does not read Claude Code's
   configuration or the agent's own configuration. Two reasons:
   - Agents already load the MCP servers in their own configuration. Sending those again would start each one
     twice.
   - Copying another tool's server list silently would give every agent tools and credentials the user never
     chose for it.

## The chat's identity

`beagleterm` acts as the chat. Every action it takes is attributed to the chat in the window.
`AgentChatCallers` gives the chat a caller id: `acp-` followed by the chat's session id. It mints a process
token for that id with `ProcessTokens.Issue`. This is the same secret, the same output redaction and the same
`CallerIdentity` lookup a terminal gets (AGENTS.md, security requirement 6).

The `acp-` prefix keeps a client-chosen session id from ever naming a terminal's id. `ProcessTokens.Issue` is
idempotent per id, so without the prefix such a create would be handed that terminal's token.

The token is revoked when the chat ends:

- the user closes it;
- its agent exits;
- its create fails;
- the daemon is disposed.

Chats do not survive a live upgrade, so no token is handed over. A resumed chat is a new create and gets a new
token.

What the identity covers:

- **Notices and questions.** `notice.*` / `post.*` describe a chat through `PostRpcHandler.DescribeProcess`.
  The window shows the chat's name ("Antigravity chat") as the sender, and the chat's caller id as the sender's
  `processId`.
- **Messages.** `msg.send` from the chat is a verified sender. A `from` naming anyone else is refused (`not-you`).
  `msg.recv` / `msg.ack` read the chat's own mailbox and no one else's.
- **Messages to the chat.** A message naming the chat's id, or a reply to one it sent, is queued for its
  `message_read`. A typed message is refused (`bad-mode`): a chat has no terminal to type into.
- **Surfaces.** The chat owns surfaces as a terminal does (`SurfaceOwner`): it posts, asks, waits, updates and closes
  them, so its agent can have a plan approved (`surface_ask`) and ask several questions in one round
  (`interview_ask`). While it waits, the chat counts as waiting for the user. An answer nobody waited for is in its
  mailbox. Nobody else acts as the chat, the window included. Its open surfaces go when it ends; an unanswered
  question stays in the Inbox, as of any agent that ends. A `command` action
  is refused (`bad-actions`): a chat has no terminal to type it into.
- **Not covered.** Terminal-scoped calls need a terminal. For a chat they answer `no-identity`.

## The capability filter

Stdio goes to every agent, because the spec makes it mandatory. HTTP and SSE servers go only to an agent that
set `mcpCapabilities.http` / `.sse` at `initialize` (`AcpMcpServers.ForAgent`, in Core, because it needs the
agent's answer). A server that is not offered is reported on `acp.created` as `mcp.withheld` with a reason, and
the chat shows it.

## Secrets

A user server never stores a key. In Settings it names BeagleTerm secrets:

- stdio: `secrets`, each set as its variables;
- http/sse: `headers: [{name, secret, prefix}]`.

The daemon resolves each name from its own leases (`SecretLeaseCache`), on the agent's host.

If the host does not hold a named secret, that server is withheld with the reason `secret-not-held: NAME`. It is
never started without its key.

Values reach only the agent's stdin. The daemon log names servers and transports, never a command line, an
environment value or a header (`AcpMcpServers.Describe`). `acp.created` and the transcript carry names only.

## Verifying

- `AcpMcpOfferTests`: the offer, the switches, secrets and validation, the filter and the wire shape.
- `AcpMcpHandlerTests`: the mock agent records `mcpServers`. Covers token minting, revocation on close and on
  exit, the filter, and a secret that never reaches the log, the wire or the transcript.
- `AgentChatCallerMessagingTests`: what the chat's token can do on `msg.*`.
- `tests/playwright/tests/acp-mcp-tools.spec.ts`: the mock agent starts the offered `bctl mcp` and posts a
  notice through it. The notice reaches the window from the chat.

The mock's probes are `/mcp`, `/mcp-tools` and `/mcp-notice <title>`. Its `--mcp-caps=http` option makes it
advertise HTTP. Its `--record-mcp=<file>` option writes out what it was offered.
