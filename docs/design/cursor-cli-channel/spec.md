# Cursor CLI: everything that passes between it and a client

What Cursor CLI, started as `agent acp`, and its client may send each other, with the state in which each message may come. The
common part, the Agent Client Protocol, is in [the list for every tool](../acp-channel/spec.md); this page has what Cursor announces,
adds, leaves out and does otherwise. Where Cursor differs from the protocol, the models follow Cursor.

What BeagleTerm does with each message is in [coverage.md](coverage.md). The state diagrams are generated from this tool's own models:

| Model | Region | Driven against |
|---|---|---|
| [cursor-cli-session](../../states/cursor-cli-session.md) | start, sign-in, new and loaded session, modes, commands | the window's code |
| [cursor-cli-turn](../../states/cursor-cli-turn.md) | a turn and all that streams in it, a second prompt, cancel | the window's code |
| [cursor-cli-requests](../../states/cursor-cli-requests.md) | what Cursor asks, two requests open at once | the window's code |
| [cursor-cli-channel-end](../../states/cursor-cli-channel-end.md) | exit, lost channel, closing | the window's code |
| [cursor-cli-panel](../../states/cursor-cli-panel.md) | a turn with its requests, limits and endings | the real panel in a browser, over a real session server |

## Version and sources

**Cursor CLI 2026.12.29-c9d2c23**, Linux x64, the version the installer at `cursor.com/install` named on 2026-12-30. Its archive has the
SHA-256 `64a6693919b85003f8af5da9485cd2e6ab1c1ded45f8ba72fa29eee65bebcf56`. It uses `@agentclientprotocol/sdk` 0.14.1 and protocol version 1.

| Mark | Source |
|---|---|
| **P** | the program's own code at that version: its ACP module and the SDK in it, read on 2026-12-30 |
| **R** | recorded from the running program: `tests/fixtures/cursor-cli-channel`, made by `scripts/record-cursor-channel.mjs` |

There is no published page to cite. On 2026-12-30 `cursor.com/docs/cli/acp` and its reference pages redirected to the documentation of
another program (Grok Build), and the protocol's own pages only name Cursor in a list.

**What is proven and what is not.** The recordings are of a program that is signed out, since no computer here has Cursor signed in. They
prove the handshake, every refusal without a sign-in, two requests open at once, and how the program ends. A new session, a turn, its
questions and a cancel are known from the program's code (**P**) and have no recording yet.

## Start and settings

`agent acp` is a command that `--help` does not list. Options before it apply:

| Option or setting | Effect on the channel |
|---|---|
| `--trust` | the folder counts as trusted; without it an unknown folder is refused at `session/new` |
| `--force`, `-f`, `--yolo` | no permission is asked, and the folder counts as trusted |
| `--api-key`, `CURSOR_API_KEY`, `--auth-token`, `--auth-token-file` | sign-in without a browser |
| `permissions.allow` in Cursor's config | what matches is not asked; `allow-always` adds to it |
| `autoAcceptWebSearch`, approval mode, "run everything" | fewer permissions are asked |
| `acp-config.json` | the model last chosen, for the next session |
| `cursor-agent update --channel grok` | `agent` may then start Grok's program and not Cursor's. The old copy keeps running Cursor for `acp` |

When the folder cannot be trusted or the configuration cannot be read at start, the program writes text to its error stream and ends with code 1.

## Client to Cursor

States are those of the common list. "Signed in" means that `-32000` is the answer otherwise.

| Method | May come in | Answer | Source |
|---|---|---|---|
| `initialize` | `Started` | see below | R |
| `authenticate` | any | method `cursor_login` only; opens a browser and waits. `-32602` for another method, a browser that did not open, a login that failed or took too long | R (`-32602`), P |
| `session/new` | signed in | `sessionId`, `modes`, `models`, `configOptions`; then `available_commands_update` | P; R for `-32000`, `-32602` |
| `session/load` | signed in | the history as updates, then `modes`, `models`, `configOptions`, then `available_commands_update` | P; R for `-32000` |
| `session/list` | signed in | `sessions` with `sessionId`, `cwd`, `title`, `updatedAt`. No pages: a `cursor` is `-32602` | P; R for `-32000` |
| `session/prompt` | session | `stopReason`: `end_turn` or `cancelled`, nothing else | P; R for an unknown session |
| `session/set_mode` | session | empty, and `current_mode_update`. Takes `agent`, `plan`, `ask`, and `code`, `architect`, `chat` as other names | P; R for an unknown session |
| `session/set_config_option` | session | all `configOptions`. `configId` is `mode`, `model` or a parameter of the model. A model chosen here is every session's of that program | P; R for an unknown session |
| `session/set_model` | session | empty. Removed from the protocol, still served | P |
| `cursor/list_available_models` | signed in | `models` with `value`, `name`, `configOptions` | P; R for `-32000` |
| `session/cancel` | any; nothing happens when no turn runs or the session is unknown | the prompt ends with `cancelled`. With subagents running, up to ten seconds later | P; R for an unknown session |
| `session/resume`, `session/close` | never | `-32601` | R |
| `session/fork`, `session/delete`, `logout`, `auth/status` and all others | never | `-32601` | P |

`initialize` announces (R): `loadSession`, `mcpCapabilities` `http` and `sse`, `promptCapabilities` with `image` and without `audio` and
`embeddedContext`, `sessionCapabilities.list`, and the authentication method `cursor_login`. It names no `agentInfo`. With `subagents` announced by
the client it announces them too. Of what the client announces it reads only `subagents` (also under `_meta`) and
`_meta.parameterizedModelPicker`, which splits a model's variants into settings of their own.

A prompt takes text, images, resources and links. A link to a file of the project is read, up to 20,000 characters. `/copy-request-id` is
answered by the program itself.

## Errors

| Code | When | Source |
|---|---|---|
| `-32000` | not signed in, at `session/new`, `session/load`, `session/list`, `cursor/list_available_models` | R |
| `-32600` "Workspace Trust Required…" | `session/new` or `session/load` in a folder that is not trusted, with `data.workspacePath` | P |
| `-32601` | an unknown method, with `data.method` | R |
| `-32602` | wrong parameters | R |
| `-32603`, with the reason in `data.details` | an unknown session in `session/prompt` and `session/set_mode`; a failure inside | R |
| `-32603` "Your team has switched to …" | `session/new`, `session/load`, `session/prompt`. **The program then ends, with code 0** | P |

**A failure or a limit during a turn is not an error.** It comes as an `agent_message_chunk`, and then the prompt is answered `end_turn`:
"Please sign in to continue", "Upgrade your plan to continue", "Add a payment method to continue", "Check your settings to continue",
"Error: …" (P).

## Cursor to client: notifications

All are `session/update`. "Turn" includes a turn that is being cancelled.

| `sessionUpdate` | May come in | What is Cursor's own | Source |
|---|---|---|---|
| `user_message_chunk` | during `session/load` | text and images | P |
| `agent_message_chunk`, `agent_thought_chunk` | turn; during `session/load` | also carries limits and failures | P |
| `tool_call` | turn; during `session/load` | always `pending`. Replayed calls are named `replay-<turn>-<step>` | P |
| `tool_call_update` | turn; during `session/load` | `in_progress`, `completed` or no status. **Never `failed`** | P |
| `plan` | turn | only after a plan was accepted | P |
| `available_commands_update` | right after a session is set up | always has `copy-request-id` | P |
| `current_mode_update` | session | after `session/set_mode` or the setting `mode` | P |
| `session_info_update` | after the first prompt, **also after its turn ended** | the title Cursor gave the conversation | P |
| `subagent_spawned`, `subagent_state_update` | turn; during `session/load` | Cursor's own names, for a client that announced `subagents`. States: `completed`, `failed`, `cancelled`, `disconnected`. A subagent's updates come under its own `sessionId` | P |

Never sent: `usage_update`, `config_option_update`, `plan_update`, `notice`, compaction, `subagent_update`.

A turn waits for the commands and subagents it left running. It shows that as a tool call `watch-<id>`, "Watching: …".

## Cursor to client: requests

Several may be open at once, a subagent's among them.

| Method | May come in | Answers | Source |
|---|---|---|---|
| `session/request_permission` | turn | `allow-once`, `allow-always` (not when the team decides), `reject-once`. `cancelled` or an error is a no. `allow-always` is written to Cursor's own config | P |
| `cursor/ask_question` | turn | `answered`, `skipped` or `cancelled`. **After any error Cursor asks each question as a `session/request_permission`**, one after the other: every choice has the kind `allow_once`, and "Skip" is `reject_once`. An answer that is not a choice drops the whole call. Questions with several answers are left out | P |
| `cursor/create_plan` | turn | `accepted`, `rejected` with a reason, or `cancelled`. **After any error Cursor writes the plan to a file and goes on as if it was accepted** | P |
| `cursor/update_todos`, `cursor/task`, `cursor/generate_image` | turn, after the tool has finished | sent as requests; the answer is not read | P |

A change of mode that the model asks for, a sign-in to an MCP server and a connection to source control are refused inside Cursor, and the
client is not asked. Cursor never uses `fs/*`, `terminal/*` or `elicitation/create`, whatever the client announces.

## Ending

| What | Cursor does | Source |
|---|---|---|
| its input is closed | **nothing: it runs on**, and was still there ten seconds later | R |
| `SIGTERM` | it ends with code 143 | R |
| the team was switched | it answers the open request with an error and ends with code 0 | P |
| a line that is not JSON | text on its error stream and no answer | P |

It says no goodbye.

## Where Cursor departs from the protocol

| The protocol | Cursor |
|---|---|
| one prompt at a time | a second prompt cancels the first, which is answered `cancelled` |
| extension methods begin with `_` | they begin with `cursor/` |
| a failed turn is an error, a limit a `stopReason` | both are text of the assistant and `end_turn` |
| a failed tool call is `failed` | it is `completed` |
| `subagent_update` with a `state` | `subagent_spawned` and `subagent_state_update` |
| `session/set_model` is removed | it is served |
| an unknown session is `-32002` | it is `-32603` or `-32602` |
| a line that is not JSON is `-32700` | it is not answered |
