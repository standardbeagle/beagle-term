# Codex: what BeagleTerm does with each message

Each message of [the list](spec.md), and what an `/acp codex` chat makes of it: **handled**, **ignored** on purpose with the reason, or
**missing**. Read on 2026-12-30 from `src/BeagleTerm.Core/Acp` (the daemon) and the window's `acp-*` stores, for codex-acp 2.3.0. "Model" names the
model in which the message is a move.

## What is missing and a user would notice

| What | What the user sees today |
|---|---|
| `$/cancel_request` | A question with a time limit stays on screen after Codex went on without an answer, and the answer given then reaches nobody. The model codex-requests has it as it is (`Outdated`, `Unheard`) |
| The error of the model as text, then `end_turn` | Raw JSON stands in the chat as if it were the answer, and the turn looks finished (model codex-turn, `AnError`). `threadStatus` said `systemError` |
| `data` of an error | At a usage limit the chat says "ACP error: Internal error" under Codex's own sentence. That the limit was the reason, and at `1001` whether Codex can be started again, is lost |
| `_meta.codex.error` with `willRetry` | While Codex tries a failed request again, the chat only says that it works |
| `_auth/status_update` | Who is signed in, and that this changed, is shown nowhere. The chat learns of a lost sign-in from the next prompt |
| Output of commands (`_meta.terminal_output_delta`, `terminal_exit`) and the diff of an edit | The row of a call has neither |
| Subagents | Rows named `spawnAgent` and `wait`; a request of a subagent does not say whose it is |
| `session/list` | An earlier conversation of Codex cannot be picked from a list |
| Pictures in `session/prompt` | Codex takes them (`promptCapabilities.image`), and gets the path of a file instead |
| `session.notices` is not announced | Codex's warnings stand in the text of the answer, and its notices of things that will go away are lost |

These are noted on the two open tasks for the `/acp` chat: approvals, plans and work (`$/cancel_request`, errors, retries, calls, subagents and notices), and sessions
and sign-in (the rest).

## Client to agent

| Message | | |
|---|---|---|
| `initialize` | handled | announces `fs`, `terminal`, `session.configOptions.boolean`, `session.compaction`, `elicitation.form`, `elicitation.url` |
| `session/new`, `session/load` | handled | a refused load falls back to a new session, and the chat says so. Model codex-session |
| `session/prompt` | handled | one at a time; a second one waits in the daemon's own queue, not in codex-acp. Only text is sent; see above for pictures. Model codex-turn |
| `session/cancel` | handled | with the departure below. Model codex-turn |
| `session/set_config_option` | handled | all five settings. At every permission level but Allow all the host sends one itself before the first prompt: `mode` to `read-only`, because in `agent` (Codex's own start) and `workspace-write` Codex acts without asking. If Codex doesn't take it, the chat's header says that it may not ask. Only the window may pick a mode that doesn't ask. Model codex-session |
| `session/set_mode`, `session/set_model` | ignored | older ways to do the same, used only for an agent without `configOptions` |
| `authenticate`, `logout`, `authentication/*` | ignored | the user signs in with `codex login` in a terminal; BeagleTerm handles no key of a tool |
| `session/resume` | ignored | `session/load` does it and brings the conversation back as well |
| `session/list` | missing | see above |
| `session/delete`, `session/close`, `session/fork`, `_session/rename`, `_session/archive`, `_session/unarchive`, `_session/list/*` | ignored | BeagleTerm keeps its own record of chats; closing a chat ends its agent |
| `_session/steering` | ignored | the daemon's queue sends the next prompt after the turn, or stops the turn for it, in the same way for every agent |
| `_session/goal`, `_session/async_task/stop`, `_codex/hooks/*`, `providers/*` | ignored | Codex's own features; goals are reached with `/goal`, the rest in Codex's terminal program and its settings |
| slash commands | handled | offered from `available_commands_update` and sent as text |

## Agent to client: requests

| Message | | |
|---|---|---|
| `session/request_permission`: a command, files, rights, a tool of an MCP server, an MCP server's message | handled | the card shows the options Codex sent. At other levels than Ask BeagleTerm may answer by itself, with `allow_once` only, but never an MCP server's message. Model codex-requests |
| the same: a finished plan | handled | the card offers the two answers, and no permission level gives one; the plan stands above it as text. Model codex-requests |
| several at once | handled | the oldest is on screen, the others wait. Model codex-requests |
| `elicitation/create`, `form` | handled | fields are read from the schema, secret ones are masked. `autoResolutionMs` is not read; see above. Model codex-requests |
| `elicitation/create`, `url` | handled | the card shows the site and opens the page |
| `fs/*`, `terminal/*` | handled | never sent by Codex |

## Agent to client: notifications

| Message | | |
|---|---|---|
| `agent_message_chunk`, `agent_thought_chunk` | handled | Model codex-turn |
| `user_message_chunk` | handled | Model codex-session |
| `tool_call`, `tool_call_update` | handled | title, kind and state; see above for the rest. A call that Codex says no more about is closed by the daemon at the end of the turn. Model codex-turn |
| `plan` | handled | the checklist |
| `usage_update`, and `usage` of the prompt's answer | handled | the figures under the chat |
| `available_commands_update`, `config_option_update` | handled | Model codex-session |
| `compaction_update` | handled | one line in the chat. Model codex-turn |
| `session_info_update`: `title` | handled | the chat's heading |
| `session_info_update`: `threadStatus`, `archived`, `closed`, a goal | ignored | the open prompt and its requests say the same of a turn; the others are about Codex's own store. `systemError` is the exception; see above |
| `_meta.quota` of the prompt's answer | ignored | the same figures as `usage`, by model |
| `elicitation/complete` | ignored | the user closes the card; what waits for the page is Codex, and it goes on by itself |
| `$/cancel_request`, `_auth/status_update` | missing | see above |
| `_session/list/changes` | ignored | not subscribed to |

## Endings and errors

| Message | | |
|---|---|---|
| `end_turn` | handled | Model codex-turn |
| `cancelled`, asked for or not | handled | the answer says it was interrupted. Model codex-turn |
| `-32000` | handled | the card that says Codex is signed out. Model codex-session |
| `-32603`, `-32600`, `1001` | handled | its sentence is shown, `data` is not; see above. Models codex-turn, codex-channel-end |
| `-32602` for a setting | handled | the chat says that it failed |
| codex-acp ends | handled | the chat says the agent exited and takes no prompt. Model codex-channel-end |
| Codex ends between turns | nothing to handle | it is not told, and the next prompt starts it again. Model codex-channel-end |

## Where BeagleTerm itself departs from the protocol

1. At a stop it answers an open permission request with an error. The protocol asks for the outcome `cancelled`. Codex takes both the same way
   (`rec: cancel-open-request`).
2. It refuses a request it does not know with `-32603`, where JSON-RPC has `-32601`. Codex sends none.
