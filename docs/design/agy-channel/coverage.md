# Antigravity: what BeagleTerm does with each message

Each message of [the list](spec.md), as an `/acp agy` chat treats it: **handled**, **ignored** on purpose, or **missing**. Read in the code on 2026-12-30.
The daemon's side is `AcpService` in `src/BeagleTerm.Core/Acp`, the panel's is `acp-*.ts` in `src/BeagleTerm.Frontend/src/lib/stores`. What a user would notice of the missing ones is
in Worktrack, by the ids in the last column.

## BeagleTerm to agy

| Message | | What happens, or the reason | Task |
|---|---|---|---|
| `initialize` | handled | announces files, terminals, questions as forms and pages, compaction. No `clientInfo` | |
| `session/new` | handled | with `cwd` and the MCP servers | |
| `session/load` | handled | after a restart; if agy refuses, a new conversation starts | |
| `session/prompt` in `Idle` | handled | the text, and the pictures among the attached files as image blocks. Reading an attached file needs no approval | |
| `session/prompt` in `Turn` (steering) | ignored | a message written during a turn waits for its end, as with every agent. So a turn always has one prompt, and an `end_turn` always means rest | |
| `session/cancel` | handled | the Stop button | |
| the outcome `cancelled` for open approvals at Stop | missing | they are answered with an error, before the cancel. agy treats both alike (recorded) | `01mb559jg8b0th89b5panbn48d` |
| `session/set_config_option` | handled | the chat's lists for mode, model and thinking | |
| `session/set_mode` | ignored | agy offers the mode as a config option as well, and the chat uses that | |
| `session/set_model` | ignored | ACP has removed it; the model is a config option | |
| `authenticate` | ignored | the sign-in card says to run `agy` in a terminal, and Retry then goes on with the conversation | |
| `logout` | ignored | the chat has no sign-out; agy in a terminal has one | |
| `session/list` | handled | the list of earlier conversations (`/resume`, an empty chat, `/acp --resume agy`). The chosen one is opened with `session/load` | |
| `session/resume` | ignored | `session/load` does it and brings the conversation back as well | |
| `session/fork` | ignored | not in the stable protocol, and the chat offers no branch | |
| `session/close` | ignored | a chat has its own agy; closing the chat ends the program | |
| `$/cancel_request` | ignored | agy does nothing with it | |

## agy to BeagleTerm

| Message | | What happens, or the reason | Task |
|---|---|---|---|
| `session/request_permission` | handled | answered by the chat's permission level, or a card with agy's options. agy's questions come as `elicitation/create`, which no level answers. Several wait in order, one on screen | |
| its `content` (the change) | handled | on the card, in a box that scrolls | |
| who asks (a subagent) | handled | the card says that a subagent asks, and its name where only one was started. Which of several it is, agy does not say | |
| the open request's card after Stop | missing | it stays up, with buttons that reach nobody, until the turn ends (`Left` in the model) | `01mb559jg8b0th89b5panbn48d` |
| a request after Stop, before the turn's end | missing | it is on screen until the turn ends and then goes without an answer. agy has given it up; another agent may wait for ever | `01mb559jg8b0th89b5panbn48d` |
| `elicitation/create`, form | handled | a question card | |
| `elicitation/create`, page | handled | a card with the address. agy has not sent one | |
| `fs/*`, `terminal/*` | handled | served by the daemon. agy has not sent one | |
| any other request | handled | refused, with `-32603` where ACP has `-32601`. agy sends none | |
| `agent_message_chunk` | handled | the answer | |
| `agent_thought_chunk` | handled | the reasoning, where it is switched on | |
| `user_message_chunk` | handled | the messages of a loaded conversation | |
| `tool_call`, `tool_call_update` | handled | a row of the work, with its status | |
| their output, exit code and change | handled | under the row, which opens; long ones are shortened | |
| the end of a subagent | missing | agy does not say it, and the row says so | |
| a plan (a file written with `RequestFeedback`) | handled | a card with Approve, Change and Reject, once the turn is over; the answer goes as a message, and an approval sets the mode to Default first | |
| a tool call that stays `pending` | handled | once the turn ends, its row says that it was interrupted | |
| `available_commands_update` | handled | offered after `/` in the message box | |
| `usage_update`, `usage` of a turn | handled | the line of figures | |
| `session_info_update` | handled | the chat's title | |
| `config_option_update` | handled | the lists show what agy applied | |
| `current_mode_update` | ignored | agy sends `config_option_update` with it, which says the same | |
| `_meta.antigravity.autoReview` | ignored | an agent's own judgement never counts towards an approval ([acp-review](../../features/acp-review.md)) | |
| the duplicate capabilities in snake_case | ignored | the same facts | |

## Endings

| What happens | | What the user sees | Task |
|---|---|---|---|
| `end_turn` | handled | the chat is ready | |
| `cancelled` | handled | the turn is marked as stopped | |
| an error for the prompt | handled | the message | |
| `-32000` | handled | the sign-in card | |
| a session without a model | handled | the sign-in card: this is how a sign-in that Google refuses looks | |
| `-32002`, `-32601`, `-32602` | handled | the message, or a new conversation after a failed load | |
| an error other than `-32000` for `session/new` | handled | the agent's own reason; the sign-in card only when it gives none | |
| agy ends in a turn | handled | the turn ends, the chat says that the agent is gone, and its open requests go | |

## Known fault, now gone

With two approvals open, the second took the place of the first, which could then not be answered
([acp-round-1](../claude-panel-summit/acp-round-1.md), problem 1). Pull request 1671 keeps them in order. The model agy-requests has the old behaviour as its variant
`agy-requests-replaced`, and the rule `none-lost` that it breaks. The browser runs hold the panel to that rule.
