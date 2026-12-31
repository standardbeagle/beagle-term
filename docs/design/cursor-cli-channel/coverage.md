# Cursor CLI: what BeagleTerm does with each message

Beside [the list of the messages](spec.md), for Cursor CLI 2026.12.29-c9d2c23. **Handled**: the user gets what the message is for. **Ignored**:
on purpose, with the reason. **Missing**: BeagleTerm does not handle it. What a user would notice has a task in the backlog.

## Client to Cursor

| Message | | In BeagleTerm |
|---|---|---|
| `initialize` | handled | announces `fs`, `terminal`, `elicitation` and `session`, of which Cursor uses none |
| — `subagents` announced | missing | so Cursor reports no subagent; its work shows only as one tool call. Task: approvals, plans and work you can judge |
| — `_meta.parameterizedModelPicker` announced | ignored | the variants of a model come as entries of the one model list, which the picker shows |
| `authenticate` | ignored | it would open a browser from the session server's computer. The sign-in card says to run `agent login` |
| `session/new` | handled | |
| `session/load` | handled | after a refusal a new conversation starts, and the chat says so |
| `session/list` | missing | a conversation that BeagleTerm did not start cannot be picked. Task: sessions, sign-in and the keyboard |
| `session/prompt`, text | handled | |
| `session/prompt`, images | missing | Task: sessions, sign-in and the keyboard |
| `session/prompt`, links and resources | ignored | a path in the text does the same: Cursor reads the file itself |
| a second prompt during a turn | handled | it waits in the queue. It never reaches Cursor early, where it would cancel the first |
| `session/set_config_option` | handled | mode, model and the model's parameters are in the chat's header |
| `session/set_mode`, `session/set_model` | ignored | only used for an agent that reports no `configOptions` |
| `session/cancel` | handled | the Stop button. Open permissions are answered first |
| `cursor/list_available_models` | ignored | the same list comes with the session |
| `session/resume`, `session/close` and the others Cursor refuses | ignored | Cursor does not have them |

## Errors

| Message | | In BeagleTerm |
|---|---|---|
| `-32000` | handled | the sign-in card |
| `-32600` "Workspace Trust Required" | missing | **shown as a sign-in**: any refusal of `session/new` by an agent that has a sign-in is taken for one. The user signs in, tries again and gets the same card. Task: sessions, sign-in and the keyboard |
| `-32603` "Your team has switched" | handled | in a turn: the chat shows the text and that Cursor is gone. At the start it has the fault of the line above |
| other errors at `session/prompt` | handled | the text is in the chat |
| a limit or failure as text | missing | it is in the chat, as if it was the answer, and nothing marks the turn as failed. Task: approvals, plans and work you can judge |

## Cursor to client: notifications

| Message | | In BeagleTerm |
|---|---|---|
| `user_message_chunk` | handled | the text; a replayed image is left out |
| `agent_message_chunk`, `agent_thought_chunk` | handled | |
| `tool_call`, `tool_call_update` | handled | a call that failed looks finished, since Cursor reports it so |
| `plan` | handled | the plan above the message box |
| `available_commands_update` | handled | |
| `current_mode_update` | handled | |
| `session_info_update` | handled | also after the turn |
| `subagent_spawned`, `subagent_state_update` | missing | not sent, as `subagents` is not announced |

## Cursor to client: requests

| Message | | In BeagleTerm |
|---|---|---|
| `session/request_permission` | handled | one card at a time; the next comes up when the first is answered |
| `cursor/ask_question` | handled | one form with all the questions, those that take several answers included. The answer goes back as `answered`, Decline or a form with nothing chosen as `skipped`, Cancel and Stop as `cancelled`. No permission level answers it. A question without choices is left out; with none left the reply is `skipped`. Model cursor-cli-requests |
| `cursor/create_plan` | handled | the plan's text is put in the chat, with its phases and to-dos, and a card under it asks: `accepted` or `rejected`; Cancel and Stop give `cancelled`. No permission level answers it, and it is never answered with an error. A plan without text is `cancelled`. Missing: a reason for a rejection can't be given. Model cursor-cli-requests |
| `cursor/update_todos` | missing | the to-do list is not shown. Same task |
| `cursor/task`, `cursor/generate_image` | missing | how long a subagent took, and where a picture is, are not shown. Same task |
| any other method | handled | refused. The code is `-32603` where the protocol asks for `-32601`; Cursor makes no difference between them |

## Ending

| Event | | In BeagleTerm |
|---|---|---|
| Cursor's output ends | handled | the chat says that Cursor is gone, and takes its question down |
| the chat is closed | handled | the program and all it started are ended. Closing its input would not do: it runs on |
| the chat is off screen, or the window is gone | handled | Cursor runs on; what it said is there when the chat is back |
| text on Cursor's error stream | ignored | it goes to the log |

## Known limits of the setup

`/acp cursor` starts the program called `agent`. A user who moved Cursor's updates to its Grok channel can have another program under that
name. `--force`, `-f` and `--yolo` on the command line become the chat's permission level and do not reach Cursor, so they do not make a
folder trusted.
