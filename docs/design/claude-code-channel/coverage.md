# Claude Code's channel: what the `/claude` chat does with each message

One row for each message of [spec.md](spec.md) (Claude Code 2.1.358). `claude-channel-recordings.test.ts` fails when a message of
spec.md has no row here.

- **Handled**: the chat, or the daemon's prompt queue, does something with it.
- **Ignored**: on purpose, with the reason.
- **Missing**: a user would notice. Work item: 01mb554sqw0wh1fyktjz6fz98w.

## Claude to the host

| Message | State | What happens, or why not |
|---|---|---|
| `system/init` | Handled | Model, mode, conversation id, "ready" |
| `system/status` | Handled, in part | Mode and `compacting`. **Missing**: a compaction that failed (`compact_result: failed`) leaves "Compacting the conversation…" standing |
| `stream_event/message_start` | Handled | A new message |
| `stream_event/content_block_start` | Handled | A new piece |
| `stream_event/content_block_delta` | Handled | Text and thinking as they are written. A tool's input is shown when it is complete |
| `stream_event/content_block_stop` | Ignored | The complete `assistant` piece says the same |
| `stream_event/message_delta` | Ignored | The tokens come with `assistant` and `result` |
| `stream_event/message_stop` | Ignored | The complete `assistant` piece says the same |
| `assistant` | Handled | The transcript, tool calls, model, context. Its `error` is not read: the `result` says it |
| `user` | Handled | Tool results, the notice of an interrupt. The rest is Claude's own text to itself |
| `result/success` | Handled | Ends the turn; `is_error` makes it a failed one |
| `result/error_during_execution` | Handled | Ends the turn: failed, or stopped by the user |
| `result/error_max_turns` | Handled | A failed turn with Claude's reason |
| `result/error_max_budget_usd` | Handled | As above |
| `result/error_max_structured_output_retries` | Handled | As above; the chat asks for no schema, so it comes only with the user's own flags |
| `rate_limit_event` | Handled | The limit in the strip below the chat |
| `tool_progress` | Ignored | The running call is on the screen with the chat's own clock |
| `tool_use_summary` | Ignored | The calls themselves are shown |
| `system/thinking_tokens` | Ignored | "Thinking…" is shown; an estimate of tokens says nothing more |
| `system/api_retry` | **Missing** | While Claude waits for an overloaded service or a usage limit, the chat reads "Thinking…" and does not say why, or until when |
| `system/model_refusal_fallback` | **Missing** | The refused text stays; only the other model's name is said |
| `system/model_refusal_no_fallback` | **Missing** | The reason is not shown |
| `system/permission_denied` | **Missing** | The failed call is shown, but not that a rule or the classifier denied it |
| `system/compact_boundary` | Handled | "Compacted", with the tokens before and after |
| `system/informational` | **Missing** | For example, why a hook blocked a prompt |
| `system/notification` | Ignored | Mirrors the queue of short notices of the terminal's own screen |
| `system/local_command_output` | **Missing** | What a local command printed. `/context` was seen to answer with `assistant`, which is shown |
| `system/memory_recall` | Ignored | The user did not ask for it; it changes nothing they can act on |
| `system/files_persisted` | Ignored | It names ids of files stored at the service, which the chat does not use |
| `system/task_started` | Handled | The subagent under its call, or as background work |
| `system/task_progress` | Handled | What it does now |
| `system/task_updated` | Ignored | The start, progress and end say it |
| `system/task_notification` | Handled | How it ended. **Missing**: the turn Claude then begins by itself reads "Ready" and has no Stop |
| `system/background_tasks_changed` | Ignored | The same facts come with each task |
| `control_request/can_use_tool` | Handled | A permission, a question or a plan; the oldest open one is shown |
| `control_request/elicitation` | **Missing** | Refused as unsupported, so an MCP server cannot ask the user to sign in |
| `control_request/request_user_dialog` | Refused | The chat does not offer dialogs at `initialize`. It answers with an error, so Claude does not wait |
| `control_request/hook_callback` | Refused | The chat registers no hooks. Answered with an error |
| `control_request/mcp_message` | Refused | The chat runs no MCP server of its own. Answered with an error |
| `control_cancel_request` | Handled | The dialog goes |
| `system/elicitation_complete` | Ignored | Goes with elicitation |
| `control_response` | Handled | Settings and `initialize`. An interrupt is confirmed by the turn's result |
| `system/control_request_progress` | Ignored | Only for a request the chat does not send |
| `system/session_state_changed` | Ignored | The chat knows from the turn; sent only if asked for |
| `system/commands_changed` | **Missing** | A command found during the session is not offered until the chat is opened again |
| `conversation_reset` | **Missing** | After `/clear` the old conversation stays on the screen, and nothing says that Claude has forgotten it |
| `active_goal` | Ignored | The chat has no goal display; what Claude does for the goal is shown |
| `prompt_suggestion` | Ignored | Not asked for |
| `auth_status` | Ignored | The chat starts no sign-in on this channel; "Not logged in" comes as a failed turn |
| `system/hook_started` | Ignored | Hooks that succeed are not the user's concern here |
| `system/hook_progress` | Ignored | As above |
| `system/hook_response` | Ignored | As above. What a hook blocks comes as `system/informational` |
| `system/plugin_install` | Ignored | Only for hosts that install plugins at start |
| `system/mirror_error` | Ignored | The chat gives no store |
| `system/session_writes_lost` | **Missing** | The conversation cannot be resumed in full, and nobody is told |
| `system/worker_shutting_down` | Ignored | Remote control only |
| `keep_alive` | Ignored | The spec tells receivers to |

## The host to Claude

| Message | State | What happens, or why not |
|---|---|---|
| `user` | Handled | Prompts, sent by the daemon's queue |
| `control_response` | Handled | Allow, deny and refuse |
| `control_cancel_request` | Not used | The chat waits for no answer it would take back |
| `keep_alive` | Not used | The pipe's own state says whether the program is alive |
| `update_environment_variables` | Not used | The environment is set at start |
| `control_request/no_such_request` | Not used | Only in a recording, to see the answer to an unknown request |
| `control_request/initialize` | Handled | Once for each program. Its list of requests still open is not read: the replayed output has them |
| `control_request/interrupt` | Handled | Stop |
| `control_request/set_permission_mode` | Handled | The mode picker |
| `control_request/set_model` | Handled | The model picker |
| `control_request/apply_flag_settings` | Handled | The effort picker |
| `control_request/get_settings` | Handled | The effort at start |
| `control_request/set_max_thinking_tokens` | Not used | The chat offers the effort level instead |
| `control_request/stop_task`, `control_request/background_tasks`, `control_request/get_task_output` | **Missing** | Background work cannot be stopped or read from the chat |
| `control_request/cancel_async_message` | Not used | A waiting prompt is in the daemon's queue and is taken back there |
| `control_request/rewind_files` | Not used | The chat offers no undo |
| `control_request/get_context_usage`, `control_request/get_session_cost`, `control_request/get_usage` | Not used | The figures come with each turn |
| `control_request/list_models`, `control_request/get_binary_version`, `control_request/get_hooks_listing`, `control_request/list_permission_rules` | Not used | `initialize` gives the models; the rest is not shown |
| `control_request/rename_session`, `control_request/set_color`, `control_request/update_settings` | Not used | The chat has its own name; it does not write the user's settings |
| `control_request/mcp_status`, `control_request/mcp_set_servers`, `control_request/mcp_reconnect`, `control_request/mcp_toggle`, `control_request/mcp_call`, `control_request/mcp_read_resource`, `control_request/mcp_message` | Not used | Servers are set in Claude's own settings |
| `control_request/reload_plugins`, `control_request/reload_skills`, `control_request/reload_output_styles`, `control_request/register_repo_root` | Not used | Read at start |
| `control_request/file_suggestions`, `control_request/read_file`, `control_request/seed_read_state` | Not used | BeagleTerm has its own files |
| `control_request/set_has_subscribers` | Not used | Output is not held back |

## Endings

| Ending | State | What happens |
|---|---|---|
| Exit after its input closed | Handled | The chat says that Claude ended |
| Exit in a turn, 143, a signal | Handled | The turn does not stay "running", and an open dialog goes |
| Refused resume | Handled | Said, with Claude's words, and offered again |
| Lost connection | Handled | Output is read again. **Missing**: a permission that was already allowed, for a tool still running, is asked again |

## What the models leave out

Each model's head comment says it. In short: a third request open at once, failed compaction, a retry after a refused resume, and a
reload while an allowed tool runs. The last three are the faults above; the models get them with their repair.
