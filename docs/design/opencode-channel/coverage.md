# The channel to opencode: what BeagleTerm does with each message

One row for each message of [spec.md](spec.md), for opencode 1.19.6 and BeagleTerm as of this page's last change. BeagleTerm's install hint
gives opencode 2, so a user who follows it has another program (spec.md says what differs; task B).

- **handled**: BeagleTerm acts on it, or the user sees it.
- **ignored**: on purpose, for the reason given.
- **missing**: a user would notice. The task that has it is named.
- **does not come**: in the protocol; opencode 1.19.6 does not send or take it.

"Host" is the session server (`AcpService`, `AcpConnection`), "window" the chat (`acp-session-link`, `acp-prompts`, `acp-stream`). Tasks:
**A** `01mb5028qwwtanb43s5a5dd291` (approvals, plans and work you can judge), **B** `01mb502984y680b2w3xts1dh83` (sessions, sign-in, pictures, commands),
**L** `01mb559jg8b0th89b5panbn48d` (what goes wrong after Stop).

`opencode-channel-recordings.test.ts` fails when the name of a recorded method or update is not on this page.

## BeagleTerm to opencode

| Message | State | Status | How, or why not | Model |
|---|---|---|---|---|
| `initialize` | `Started` | handled | host; reads `loadSession`, `mcpCapabilities` and `authMethods`. 120 s without a message end the start | opencode-session |
| `authenticate` | `Ready` | ignored | opencode's answer does nothing; the chat names the command to run | |
| `session/new` | `Ready` | handled | host | opencode-session |
| `session/load` | `Ready` | handled | host, for a chat that is resumed. Refused: `session/new`, and the chat says that the conversation is a new one | opencode-session |
| `session/resume` | `Ready` | ignored | `session/load` does the same and brings the conversation back on screen | |
| `session/fork` | `Ready` | ignored | not in the stable protocol; the chat has no such action | |
| `session/list` | any | handled | the list of earlier conversations, page by page; the chosen one is opened with `session/load` | |
| `session/close` | session | ignored | one program serves one chat, and it is ended with the chat | |
| `session/set_config_option` | session | handled | the pickers in the chat's header, which show what opencode answered; the host sends one for a model, effort or permission level chosen before the start | opencode-session, opencode-requests |
| `session/set_mode` | session | ignored | opencode has its mode among `configOptions` | |
| `session/set_model` | session | ignored | the same for the model | |
| `session/prompt` | `Idle` | handled | host, one at a time: the next waits in the host's queue. Attached pictures go along as image blocks | opencode-turn |
| `session/cancel` | `Turn` | handled | Stop. After 5 s of silence the chat lets the turn go and says so | opencode-turn |
| a prompt after a stop that opencode never answers | `Cancelling` | missing: L | the host refuses it, and every later one, until the chat is started again | |
| `$/cancel_request` | any | ignored | opencode does nothing with it | |

## opencode to BeagleTerm: requests

| Message | State | Status | How, or why not | Model |
|---|---|---|---|---|
| `session/request_permission` | `Turn` | handled | a card with opencode's three answers, or the chat's permission level answers. opencode acts unasked by its own default, so the host starts it with rules that ask ([below](#what-makes-opencode-ask)). The change of an edit is on the card | opencode-requests |
| the same after `session/cancel` | `Cancelling` | handled | opencode ends its tool call before the turn, and the host then answers `cancelled`. Without an answer opencode would hold back every later approval | opencode-requests and opencode-approvals, `all-answered` |
| a subagent's | `Turn` | missing: A | opencode does not send it, so BeagleTerm can't show it. The turn waits until Stop, and the chat doesn't say why | |
| `fs/write_text_file` | `Turn` | handled | host writes the file; the approval just given covers it | opencode-requests |
| `fs/read_text_file`, `terminal/create`, `terminal/output`, `terminal/wait_for_exit`, `terminal/kill`, `terminal/release` | | does not come | the host answers them for other agents | |
| `elicitation/create` | | does not come | it does in opencode 2.7.0; the host and the chat take the form | |

## opencode to BeagleTerm: `session/update`

| Message | State | Status | How, or why not | Model |
|---|---|---|---|---|
| `agent_message_chunk` | `SettingUp`, `Turn`, `Cancelling` | handled | the answer. Dropped once the chat let the turn go | opencode-turn |
| `agent_thought_chunk` | as above | handled | the reasoning | |
| `user_message_chunk` | `SettingUp` | handled | the user's side of a conversation that is loaded | opencode-session |
| `tool_call` | as `agent_message_chunk` | handled | a row in the turn's work | opencode-turn |
| `tool_call_update` | as above | handled | its state. The row opens on its output, exit code and change. A refused call is marked as denied, not as failed | opencode-turn |
| `available_commands_update` | session | handled | offered when the user types `/`; `/compact` also has a button | |
| `config_option_update` | session | handled | the pickers | opencode-session |
| `usage_update` | `Turn`, `Cancelling` | handled | context and cost | opencode-turn |
| `plan` | | does not come | opencode's list of tasks is the text of a tool call, and looks like one: missing (A) | |
| `plan_update`, `plan_removed`, `current_mode_update`, `session_info_update`, `notice`, `subagent_update`, `session_message`, `session_message_chunk` | | does not come | | |
| `compaction_update`, `compaction_summary_chunk` | | does not come | `/compact` brings the summary as an answer. In 2.7.0 they come, and the chat has a line for them | |

## Answers and endings

| Message | State | Status | How, or why not | Model |
|---|---|---|---|---|
| `end_turn` | `Turn` | handled | the turn is over | opencode-turn |
| `cancelled` | `Cancelling` | handled | the answer is marked as interrupted | opencode-turn |
| `refusal` | `Turn` | missing: A | looks like a finished turn with no answer | |
| `max_tokens` | `Turn` | missing: A | the same. A model that reports `length` ends with `end_turn`, which nobody can tell apart | |
| `max_turn_requests` | | does not come | | |
| `usage` in the answer | end of a turn | handled | the tokens of the turn | |
| `-32603` | end of a turn | handled | the provider's text is in the chat. A wrong key is one of these: the sign-in card comes only when the text says so ("unauthorized"), else it is missing (B) | opencode-turn |
| `-32000` | end of a turn, answer to `session/new` | handled | the sign-in card with `opencode auth login` | opencode-turn, opencode-session |
| any other error in answer to `session/new` | `Ready` | handled | the chat ends with opencode's own words; without any, the sign-in card says that it may be the reason | opencode-session |
| `-32602` | answer to a setting | handled | the chat says that the change failed. A turn that runs goes on | opencode-session |
| no answer to a prompt | `Lost`, `Cancelling` | handled | the program ended: the chat says so and takes the question down. A stop nobody answers: see `session/cancel` | opencode-channel-end, opencode-turn |
| `-32601` for a request opencode does not know | any | ignored | BeagleTerm sends none | |
| a wait for the provider (HTTP 429) | `Turn` | missing: B | opencode sends nothing about it; the chat says only that no output came for a while | |

## Where BeagleTerm departs from the protocol

- Stop answers an open approval with an error, not with the outcome `cancelled`. opencode takes both as a refusal. Task L has it.
- A request the host does not know is answered `-32603`, not `-32601`. opencode sends no such request.
- `initialize` carries no `clientInfo` and no `_meta["terminal-auth"]`. Without the second, opencode leaves the command out of its sign-in method; the host has it from its own list
  of agents.

## Proof

| What | Where |
|---|---|
| The recorded exchanges are walks of the four models | `src/BeagleTerm.Frontend/src/lib/stores/opencode-channel-recordings.test.ts` |
| The models hold, and each finds the fault when its protection is taken out | `statewalk check --variants` on `tests/Statewalk/models/window/opencode-*.kdl` |
| The chat's own code does what the models say | the window driver, `src/BeagleTerm.Frontend/src/test-setup/statewalk/opencode-*.ts` |
| Approvals and Stop, with the approval that comes after Stop, in the real panel over a real session server | the browser driver, `tests/Statewalk/models/browser/acp/opencode-approvals.kdl` |

A model from a real provider was not used: the stand-in decides what the model says, and opencode does the rest.

## What makes opencode ask

Without rules of the user's, opencode runs commands, changes files, opens pages and starts helpers without a request. So the host
(`OpencodeRules`) reads opencode's whole configuration with `opencode debug config`, in the chat's folder and environment, and starts it
with one more in `OPENCODE_CONFIG_CONTENT`:

- `bash`, `edit`, `webfetch`, `websearch`, `task` and the tools of every MCP server ask, for each agent the user can talk to. Plan mode
  keeps its own refusal of edits.
- The user's own rules hold: what they deny stays denied, and what they allow by name in opencode's configuration runs unasked.
- Reading and searching inside the project stay unasked.
- An agent of the user's without a mode, or with `all`, is one to talk to and a helper. It asks, and as a helper it would ask nobody and wait
  for ever, so no agent can start it. With `"mode": "subagent"` it stays a helper.
- A helper (`task`) is asked about when it is started. What it then does is not: opencode shows a helper's requests to no client.

When the configuration can't be read, or the rules are too long for a variable, opencode starts as it is, and the chat's header says that it may not ask. The host logs that it
failed, never what the configuration holds.
