# GitHub Copilot CLI: what BeagleTerm does with each message

Every message of [Copilot's channel](spec.md) (version 1.0.129), and whether BeagleTerm handles it, leaves it out on purpose, or lacks it.
**Gap** marks what a user would notice; the gaps are listed again [below](#gaps) with where they are tracked. "Model" names the model
in which the message is a step: S session, T turn, R requests, E end of the channel, P a turn in the real panel.

## BeagleTerm to Copilot

| Message | BeagleTerm | Model |
|---|---|---|
| `initialize` | sent. Announces files, terminals, forms, compaction and on/off settings. **Gap 5** (`interactive`), **Gap 2** (`events`) | S, E |
| `approveReadOnlyShellCommands` | on purpose not asked for: whether a command runs unasked is the permission level's decision (`docs/features/acp-review.md`) | none |
| `authenticate` | on purpose not sent: it cannot succeed; the chat names the command to sign in with, and Retry | S (signed out) |
| `logout` | on purpose not sent: signing out belongs to Copilot in a terminal, and would end other sessions' sign-in | none |
| `session/new` | sent; also when Copilot does not know the saved session | S, E |
| `session/load` | sent when a chat is resumed. A refusal is told in the chat | S |
| `session/list` | sent for the list of earlier conversations, where Copilot announces it; the chosen one is opened with `session/load` | none |
| `session/close` | not sent: one chat has one program, which ends with the chat | E |
| `session/prompt` | sent one at a time; what the user writes in a turn waits in the chat's queue, so it never replaces the running prompt | S, T, E |
| `_session/steering` | **Gap 6**: not sent; the queue holds the text until the turn ends | none |
| `session/set_config_option` | sent for the mode, the model and every other setting, also in a turn. The host itself sends Agent for Autopilot, and `off` for `allow_all`, which Autopilot turns on and leaving it leaves on; while either stays, the header says that Copilot may not ask. Only the window may turn them on. A refusal is shown and the turn goes on | S |
| `session/set_mode`, `session/set_model` | not sent: they are for an agent without `configOptions`, and Copilot has them | S (the recordings use them for the same step) |
| `session/cancel` | sent by Stop. After five seconds without an answer the chat says that the turn stopped | T, R |
| `session/resume`, `session/fork`, `session/delete` | not sent: Copilot does not have them | none |
| the answers to its requests | see the next table | R |

## Copilot to BeagleTerm: requests

| Message | BeagleTerm | Model |
|---|---|---|
| `session/request_permission` | shown one at a time, the oldest first, or answered by the permission level | R, E, P |
| …whose call Copilot ended itself | taken off the screen and answered `cancelled`: Copilot does not withdraw it | R, P |
| …open when the turn is stopped | taken off the screen and answered. The answer is an error where the protocol asks for `cancelled`; Copilot does not wait for it | R |
| `elicitation/create` | shown as a form; accept, decline, cancel | R |
| any other request | answered with an error. The code is `-32603`; the protocol's is `-32601` for a method nobody has. No such request was seen | none |

## Copilot to BeagleTerm: updates

| Message | BeagleTerm | Model |
|---|---|---|
| `agent_message_chunk`, the answer | shown as it streams | T, E |
| …a remark in a turn | shown as part of the answer | T |
| …a remark outside a turn | shown, and the chat stays ready | S, P |
| …an error of its model | shown as text. **Gap 3**: the turn counts as done | T |
| …of a subagent | kept out of the answer. **Gap 1**: shown nowhere | T, P |
| `agent_thought_chunk` | shown as reasoning; a subagent's as above | T |
| `user_message_chunk` | shown when a conversation is loaded | S |
| `tool_call`, `tool_call_update` | rows of the turn's work; those open when a turn is cancelled are marked interrupted | T |
| `plan` | shown as a checklist under the conversation | T (a remark on the same stream) |
| `config_option_update` | the settings follow it | S |
| `current_mode_update` | sets the mode only for an agent without `configOptions`; Copilot's `config_option_update` comes with it and says the same | S |
| `available_commands_update` | on purpose not shown: the text of a slash command is sent as it is, and Copilot runs it | S |
| `session_info_update` | left out: the chat's title is the user's | S |
| `usage_update` | shown as the context's fill | S |
| `github.com/copilot/sessionEvent` | does not come, because it is not asked for. **Gap 2** | none |

## Endings

| What | BeagleTerm | Model |
|---|---|---|
| `end_turn` | the turn is done | T |
| `cancelled` | the turn is stopped | T |
| an error as the answer | shown, and the chat is ready again | T |
| `usage` of the answer | added to the chat's total. **Gap 4**: Copilot's is already the total | none |
| `-32000` | the chat says that Copilot is signed out | S |
| `-32002` for a load | a new conversation, and the chat says so | S |
| the program ends at the start, between turns, in a turn, or while it asks | the chat says so, keeps the conversation, and takes the request off the screen | E |
| the window loses the session server | not Copilot's: the agent and its conversation stay (`agent-chat-attach`, `agent-chat-journal`) | none |

## Gaps

Tracked in Worktrack `01mb5028qwwtanb43s5a5dd291`.

1. **What a subagent writes is shown nowhere.** Its own row shows that it runs and how it ended.
2. **A background command keeps the chat "working"** after the answer is finished, because the prompt stays open. `assistant.idle` would tell.
3. **A turn that ended because its model failed or hit a limit looks done.** Only the text says otherwise.
4. **The tokens of a chat are counted too high from its second turn on.**
5. **No plan to approve.** Copilot offers that only to a client that says a person drives it (`interactive`).
6. **No way to add to a running turn** (`_session/steering`).
