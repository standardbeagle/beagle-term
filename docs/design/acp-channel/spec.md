# The Agent Client Protocol: every message and when it may come

What a client and an agent may send each other under the Agent Client Protocol (ACP), version 1, whichever agent it is. It is the
common part of each coding tool's own list: a tool's page links here and records only what is its own, which is its version, the
capabilities it announces, its `_meta` fields and extension methods, its settings, and where it departs from this text.

This page has no model and no diagram. States and allowed moves are each tool's own, in that tool's models.

**Source.** The protocol's repository, [agentclientprotocol/agent-client-protocol](https://github.com/agentclientprotocol/agent-client-protocol),
at tag `schema-v1.39.1` of 2026-12-22, read on 2026-12-30: `schema/v1/schema.json` and `schema/v1/meta.json` for the messages, and the pages
under `docs/protocol/v1` for the rules. The pages are published at `https://agentclientprotocol.com/protocol/v1/<page>`, which shows
the newest text; to read the text used here, open the page at the tag. "Page" in the tables names it.

**Client** is BeagleTerm. **Agent** is the coding tool. The words MUST, SHOULD and MAY are the protocol's own.

## States

The state in which a message may come, by the names used in the tables. A connection has one of the first three, and each
session on it one of the others.

| State | Means |
|---|---|
| `Started` | the program runs and `initialize` has not been answered |
| `Ready` | `initialize` is answered. Requests that need no session may be sent |
| `Lost` | the program ended, or its output closed. Nothing more comes, and no open request is answered |
| `SettingUp` | `session/new`, `session/load` or `session/resume` is open |
| `Idle` | the session exists and no `session/prompt` is open |
| `Turn` | a `session/prompt` is open |
| `Cancelling` | `session/cancel` was sent, and that `session/prompt` is still open |
| `Closed` | `session/close` was answered |

"Session" in a table stands for `Idle`, `Turn` and `Cancelling`. "Any" stands for every state from `Ready` on.

## Transport

| What | Rule | Page |
|---|---|---|
| Frame | one JSON-RPC 2.0 message per line, UTF-8, with no newline inside it | `transports` |
| Agent's output | nothing but messages | `transports` |
| Agent's error stream | free text for logs. The client may keep, forward or ignore it | `transports` |
| Several requests at once | allowed in both directions; an answer is matched by its `id`, in any order | `cancellation` (its example has two open) |
| End | the protocol has no goodbye. The client closes the agent's input or ends the program | none |

## Client to agent: requests

| Method | Needs | May be sent in | Answer | Page |
|---|---|---|---|---|
| `initialize` | nothing | `Started`, once and first | `protocolVersion`, `agentCapabilities`, `authMethods`, `agentInfo` | `initialization` |
| `authenticate` | a method of `authMethods` that is not of type `terminal` | any | empty | `authentication` |
| `auth/status` | `auth.status` | any; never refused with `-32000` | `state`, `accounts` | `authentication` |
| `logout` | `auth.logout` | any. What becomes of running sessions is up to the agent | empty | `authentication` |
| `session/new` | nothing | `Ready` | `sessionId`, `modes`, `configOptions` | `session-setup` |
| `session/load` | `loadSession` | `Ready`. The whole conversation is replayed as `session/update` before the answer | `modes`, `configOptions` | `session-setup` |
| `session/resume` | `sessionCapabilities.resume` | `Ready`. No history is replayed | `modes`, `configOptions` | `session-setup` |
| `session/list` | `sessionCapabilities.list` | any | `sessions`, `nextCursor` | `session-list` |
| `session/delete` | `sessionCapabilities.delete` | any; a session that never was succeeds too | empty | `session-delete` |
| `session/options` | `sessionCapabilities.options` | any; creates nothing and sends no update | `modes`, `configOptions` | `session-config-options` |
| `session/set_title` | `sessionCapabilities.title` | any, also during a turn | `title`, as stored | `session-titles` |
| `session/close` | `sessionCapabilities.close` | session. Running work is cancelled first | empty | `session-setup` |
| `session/set_mode` | `modes` in the setup answer | session | empty | `session-modes` |
| `session/set_config_option` | `configOptions` in the setup answer | session | `configOptions`, all of them | `session-config-options` |
| `session/prompt` | nothing for text and `resource_link`; `promptCapabilities` for `image`, `audio` and embedded `resource` | `Idle` | `stopReason`, when the turn ends | `prompt-turn` |

Setup requests also carry `cwd` and `mcpServers` (stdio always; HTTP and SSE by `mcpCapabilities`) and, by capability,
`additionalDirectories`, `systemPrompt` and `configOptions`.

`initialize` announces the client: `fs.readTextFile`, `fs.writeTextFile`, `terminal`, `session.compaction`,
`session.configOptions.boolean`, `session.notices`, `subagents`, `plan`, `auth.terminal`, `elicitation.form`, `elicitation.url`.

## Client to agent: notifications

| Method | May be sent in | What follows | Page |
|---|---|---|---|
| `session/cancel` | `Turn`; also when idle, and for a subagent's session whose `capabilities.cancel` allows it | the client answers every open `session/request_permission` of that session with `cancelled`; the agent may send more updates, and then MUST end the prompt with `stopReason: "cancelled"` | `prompt-turn`, `subagents` |
| `$/cancel_request` | while the named request is open | an answer as usual, or the error `-32800`. Support is optional | `cancellation` |

## Agent to client: requests

Each stays open until the client answers. Several may be open at once, of the same kind or of different kinds.

| Method | Needs | May come in | Answer | Page |
|---|---|---|---|---|
| `session/request_permission` | nothing | `Turn`; for a client with `subagents` also `Idle` | `selected` with an `optionId`, or `cancelled` | `tool-calls` |
| `elicitation/create`, `mode: "form"` | `elicitation.form` | session; tied to a request instead of a session, also earlier | `accept` with `content`, `decline` or `cancel` | `elicitation` |
| `elicitation/create`, `mode: "url"` | `elicitation.url` | as above | `accept`, `decline` or `cancel` | `elicitation` |
| `fs/read_text_file` | `fs.readTextFile` | session | `content` | `file-system` |
| `fs/write_text_file` | `fs.writeTextFile` | session | empty | `file-system` |
| `terminal/create` | `terminal` | session | `terminalId`, at once | `terminals` |
| `terminal/output` | `terminal` | from `terminal/create` to `terminal/release` | `output`, `truncated`, `exitStatus` once it ended | `terminals` |
| `terminal/wait_for_exit` | `terminal` | as above | `exitCode`, `signal`, when the command ends | `terminals` |
| `terminal/kill` | `terminal` | as above; the terminal must still be released | empty | `terminals` |
| `terminal/release` | `terminal` | as above; ends the terminal | empty | `terminals` |

A permission option has a kind: `allow_once`, `allow_always`, `reject_once` or `reject_always`.

## Agent to client: notifications

| Method | Needs | May come in | Page |
|---|---|---|---|
| `session/update` | see the next table | session, and `SettingUp` for a `session/load` | `prompt-turn` |
| `elicitation/complete` | `elicitation.url` | after an `elicitation/create` with `mode: "url"` | `elicitation` |
| `auth/status_update` | the agent announced `auth.status` | any | `authentication` |
| `$/cancel_request` | nothing | while the agent's own request is open | `cancellation` |

### Kinds of `session/update`

This is the complete set in the schema. "Session" here means that the text sets no turn as a condition: updates "are not limited to
active prompt turns" (`prompt-turn`).

| `sessionUpdate` | Says | Needs | May come in | Page |
|---|---|---|---|---|
| `user_message_chunk` | a piece of the user's message | nothing | `SettingUp` (replay); session | `prompt-turn` |
| `agent_message_chunk` | a piece of the answer | nothing | `SettingUp` (replay), `Turn`, `Cancelling` | `prompt-turn` |
| `agent_thought_chunk` | a piece of the reasoning | nothing | as above | `prompt-turn` |
| `tool_call` | a new tool call, with `status`, `kind`, `content`, `locations` | nothing | as above | `tool-calls` |
| `tool_call_update` | a change to one | nothing | as above, after its `tool_call` | `tool-calls` |
| `plan` | the whole checklist | nothing | as above | `agent-plan` |
| `plan_update` | the whole plan with that id | `plan` | as above | `agent-plan` |
| `plan_removed` | that plan is gone | `plan` | after its `plan_update` | `agent-plan` |
| `available_commands_update` | the slash commands there are now | nothing | session | `slash-commands` |
| `current_mode_update` | the agent changed its mode | `modes` | session | `session-modes` |
| `config_option_update` | all settings with their values | `configOptions` | session | `session-config-options` |
| `session_info_update` | title or time of the last change | nothing | session | `session-list` |
| `usage_update` | context used, its size, cost so far | nothing | session | `prompt-turn` |
| `notice` | a message for the user, not part of the history | `session.notices` | session; not replayed | `prompt-turn` |
| `compaction_update` | the context is being shortened, or was | `session.compaction` | `SettingUp` (replay), session | `prompt-turn` |
| `compaction_summary_chunk` | a piece of what was kept | `session.compaction` | with its `compaction_update` | `prompt-turn` |
| `subagent_update` | a child session: its parent, labels, folders and `state` | `subagents` | `SettingUp` (replay), session | `subagents` |
| `session_message` | a message between two sessions | `subagents` | as above | `prompt-turn` |
| `session_message_chunk` | a piece of one | `subagents` | after its `session_message` | `prompt-turn` |

A tool call's `status` is `pending`, `in_progress`, `completed` or `failed`. Its content is `content`, `diff`, `terminal` or, with
`subagents`, `session`. A subagent's `state` is `running`, `idle`, `requires_action` or `unknown`; both are for the agent to report, and a
client never infers one.

## Endings of a turn

| `stopReason` | Means |
|---|---|
| `end_turn` | the answer is complete |
| `max_tokens` | the limit of tokens was reached |
| `max_turn_requests` | the limit of model requests in one turn was reached |
| `refusal` | the agent refuses to go on; this prompt and what follows it are left out of the next one |
| `cancelled` | the client cancelled. The agent MUST say this rather than fail the prompt |

A turn also ends with an error as the answer to `session/prompt`, or with `Lost`, where no answer comes.

## Errors

| Code | Means | May answer |
|---|---|---|
| `-32700` | not valid JSON | any line |
| `-32600` | not a valid request, or a request before `initialize` | any request |
| `-32601` | the method is unknown, or was not announced | any request |
| `-32602` | wrong parameters; a request that a subagent's session does not permit | any request |
| `-32603` | the receiver failed | any request |
| `-32800` | the request was cancelled | any request |
| `-32000` | sign-in needed | any request to the agent but `auth/status` |
| `-32002` | no such session, file or terminal | requests that name one |

A code that is not in the list is a general failure (`error`).

## Extensions

Any object may carry `_meta`. A method whose name begins with `_` is an extension: a request that is not known is answered `-32601`, a notification
that is not known is ignored. An agent announces its extensions in `_meta` of its capabilities (`extensibility`).

## Not part of the stable version

In `schema/v1/schema.unstable.json` only: `providers/*`, `mcp/message`, `quota/*`, `session/fork`, `session/archive`, `session/unarchive`,
`session/status`, and the `usage` of a prompt's answer. `session/set_model` was never stable and has been removed (`docs/rfds/updates.mdx`). A tool that
uses one of these records it on its own page.
