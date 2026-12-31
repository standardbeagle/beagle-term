# Claude Code's channel: everything that can be said on it

What Claude Code and the program that runs it (the host; here BeagleTerm's `/claude` chat) can say to each other, and when.
What BeagleTerm does with each is in [coverage.md](coverage.md). The state models made from this list are
`tests/Statewalk/models/window/claude-code-{session,turn,requests,channel-end}.kdl`; their diagrams are in `docs/states/`.

- **Version**: Claude Code 2.1.358, started as the chat starts it: `claude --print --input-format stream-json --output-format
  stream-json --verbose --include-partial-messages --permission-prompt-tool stdio`.
- **It does not speak ACP.** One JSON object a line, on stdin and stdout.

## Sources

| Short | Source | Date |
|---|---|---|
| T | The tool's own types: `sdk.d.ts` of `@anthropic-ai/claude-agent-sdk` 0.3.358, which names Claude Code 2.1.358 as its version | published 2026-12-24 |
| H | [Run Claude Code programmatically](https://code.claude.com/docs/en/headless) | changed 2026-12-29, read 2026-12-31 (UTC) |
| E | [Errors](https://code.claude.com/docs/en/errors), [hooks](https://code.claude.com/docs/en/hooks), [permission modes](https://code.claude.com/docs/en/permission-modes), [CLI reference](https://code.claude.com/docs/en/cli-reference) | read 2026-12-31 (UTC) |
| S | Agent SDK pages: [TypeScript](https://code.claude.com/docs/en/agent-sdk/typescript), [user input](https://code.claude.com/docs/en/agent-sdk/user-input), [streaming output](https://code.claude.com/docs/en/agent-sdk/streaming-output) | read 2026-12-31 (UTC) |
| R | Recordings of the real program at this version: `tests/fixtures/claude-code-channel`, made by `scripts/record-claude-channel.mjs` | 2026-12-30 |
| P | Seen in a run of the real program at this version, not kept as a recording | 2026-12-30 |

A row with R was seen. A row without R or P is known from the types and pages only.

**When** uses these words. *Start*: from the program's start to the answer to `initialize`. *Turn*: from a prompt to its `result`.
*Rest*: between turns. *Exit*: the program ends.

## Claude to the host

### Messages of a turn

| Message | What it says | When | Source |
|---|---|---|---|
| `system/init` | Session, model, mode, tools, MCP servers, commands | First in every turn, not once per program; only start-up events, or a compaction asked for by the user, come before it | T H R |
| `system/status` | `requesting`, `compacting` or none; the permission mode; how a compaction ended (`compact_result`, `compact_error`) | Turn; rest, after the mode was set | T R |
| `stream_event/message_start` | A reply begins | Turn | T S R |
| `stream_event/content_block_start` | A piece begins: text, thinking or a tool call | Turn, after `message_start` | T S R |
| `stream_event/content_block_delta` | More of the piece | Turn, inside a piece | T S R |
| `stream_event/content_block_stop` | The piece is complete | Turn, after its last delta | T S R |
| `stream_event/message_delta` | Why the reply stopped, tokens used | Turn, after the pieces | T S R |
| `stream_event/message_stop` | The reply is complete | Turn, after `message_delta` | T S R |
| `assistant` | One complete piece: text, thinking or a tool call. `aborted` when Stop cut it. `error` when the API call failed; the model is then `<synthetic>` | Turn. A piece's `assistant` comes before its `content_block_stop` | T R |
| `user` | A tool's result; the notice that the user interrupted; a subagent's prompt; the summary after a compaction; with `isReplay`, a message of the host's repeated | Turn | T R |
| `result/success` | The turn is over. With `is_error`, it failed although the subtype says success (a refused API call, not signed in) | Ends a turn | T R |
| `result/error_during_execution` | The turn failed or was interrupted; at start, a refusal to run | Ends a turn; start | T R |
| `result/error_max_turns` | The limit of `--max-turns` | Ends a turn | T R |
| `result/error_max_budget_usd` | The limit of `--max-budget-usd` | Ends a turn | T |
| `result/error_max_structured_output_retries` | No answer in the wanted schema | Ends a turn | T |
| `rate_limit_event` | A subscription limit's state: allowed, warning, rejected | Turn, when it changes | T R |
| `tool_progress` | A tool still runs, and for how long | Turn, during a call | T |
| `tool_use_summary` | One line about the calls before it | Turn | T |
| `system/thinking_tokens` | An estimate of the tokens thought so far | Turn, while it thinks | T R |
| `system/api_retry` | An API call failed and is tried again after a delay: the attempt, the error, and the time a usage limit ends | Turn, before a reply | T H |
| `system/model_refusal_fallback` | The model refused; another one answers, and what the first said is retracted | Turn | T |
| `system/model_refusal_no_fallback` | The model refused and no other one answers | Turn, before its result | T |
| `system/permission_denied` | A tool was denied without asking (a rule, a mode, the classifier) | Turn, instead of `control_request/can_use_tool` | T |
| `system/compact_boundary` | The conversation was compacted here: by whom, tokens before and after | Turn, after `status: compacting` | T R |
| `system/informational` | A line of text with a level; a hook's reason to block a prompt | Turn | T |
| `system/notification` | A short notice with a priority | Any time | T |
| `system/local_command_output` | What a local command printed | Turn | T |
| `system/memory_recall` | Memories taken into the turn | Turn | T |
| `system/files_persisted` | Files saved to the service | Turn | T |

### Subagents and background work

| Message | What it says | When | Source |
|---|---|---|---|
| `system/task_started` | A subagent or command runs; `is_backgrounded` says whether the turn waits for it | Turn | T R |
| `system/task_progress` | What it does now | Turn; rest, for background work | T R |
| `system/task_updated` | A field of it changed | Turn; rest | T R |
| `system/task_notification` | It ended: completed, failed or stopped | Turn; rest, and then Claude begins a turn by itself | T R |
| `system/background_tasks_changed` | All background work that is alive now | Turn; rest | T R |

An `assistant`, `user` or `stream_event` with `parent_tool_use_id` is a subagent's, not the conversation's.

### Requests

Each waits for one `control_response` with its `request_id`.

| Message | What it asks | When | Source |
|---|---|---|---|
| `control_request/can_use_tool` | May this tool run? Also a question to the user (`AskUserQuestion`) and a plan to approve (`ExitPlanMode`). With `agent_id`, a subagent asks | Turn; several may be open | T S R |
| `control_request/elicitation` | An MCP server needs input or a sign-in from the user | Any time | T |
| `control_request/request_user_dialog` | A tool's own dialog | Turn | T |
| `control_request/hook_callback` | Run a hook the host registered at `initialize` | Any time | T |
| `control_request/mcp_message` | A message for an MCP server inside the host | Any time | T |
| `control_cancel_request` | The answer to this request is no longer wanted | While it is open | T R |
| `system/elicitation_complete` | A sign-in in the browser is done | After an elicitation with a URL | T |

### Answers, session and program

| Message | What it says | When | Source |
|---|---|---|---|
| `control_response` | The answer to one request of the host's: `success` or `error` | After the request; not always in the order asked | T R |
| `system/control_request_progress` | A long request is being worked on | While it is open | T |
| `system/session_state_changed` | `idle`, `running` or `requires_action` | Any change, where the host asked for it | T |
| `system/commands_changed` | The full list of commands, after it changed | Any time | T |
| `conversation_reset` | The conversation was thrown away and a new one began: `/clear`, or a plan accepted with a fresh start | Turn, before its `system/init` | T P |
| `active_goal` | The goal set with `/goal`, or none | After a turn | T |
| `prompt_suggestion` | What the user may ask next | Rest, after a result, if asked for | T |
| `auth_status` | A sign-in is running, and its output | Start; turn | T |
| `system/hook_started` | A hook runs | Start; other hooks only with `--include-hook-events` | T E P |
| `system/hook_progress` | What the hook printed so far | While it runs | T |
| `system/hook_response` | How it ended | After `hook_started` | T P |
| `system/plugin_install` | A plugin is being installed | Start | T H |
| `system/mirror_error` | A copy of the transcript could not be written to the host's store | Any time, where the host gave a store | T |
| `system/session_writes_lost` | The disk was full: lines of the conversation were not saved | Exit, once | T |
| `system/worker_shutting_down` | A remote worker goes away, and why | Exit, remote control only | T |
| `keep_alive` | Nothing; the program is alive | Any time | T |

## The host to Claude

| Message | What it does | When | Source |
|---|---|---|---|
| `user` | A prompt, text or blocks. At rest it begins a turn; in a turn it is taken into the turn | Any time after start | T R |
| `control_response` | The answer to a request of Claude's: allow (with the input, and rules to keep), deny (with a reason), or `error` | While the request is open | T S R |
| `control_cancel_request` | The host no longer waits for an answer | While its request is open | T |
| `keep_alive` | Nothing | Any time | T |
| `update_environment_variables` | Sets variables of the program | Any time | T |

### Requests of the host's

Each gets one `control_response`. An unknown one gets `error` (R: `control_request/no_such_request`).

| Request | What it does | Source |
|---|---|---|
| `control_request/initialize` | Registers the host; answers with commands, models, account, mode and requests still open. Its answer is the sign that the program is ready | T R |
| `control_request/interrupt` | Stops the turn. At rest it is answered and does nothing else | T R |
| `control_request/set_permission_mode` | `default`, `acceptEdits`, `plan`, `auto`, `dontAsk`, `bypassPermissions` | T E R |
| `control_request/set_model` | The model from the next reply on | T R |
| `control_request/apply_flag_settings` | Settings for this run, the effort level among them | T R |
| `control_request/get_settings` | The settings in force | T R |
| `control_request/set_max_thinking_tokens` | The limit for thinking | T |
| `control_request/stop_task`, `control_request/background_tasks`, `control_request/get_task_output` | Stop one background task; move running work to the background; read a task's output | T |
| `control_request/cancel_async_message` | Take back a prompt that has not been read | T |
| `control_request/rewind_files` | Put files back as they were at a prompt | T |
| `control_request/get_context_usage`, `control_request/get_session_cost`, `control_request/get_usage` | Context, cost and limits | T |
| `control_request/list_models`, `control_request/get_binary_version`, `control_request/get_hooks_listing`, `control_request/list_permission_rules` | What there is | T |
| `control_request/rename_session`, `control_request/set_color`, `control_request/update_settings` | Name, colour, saved settings | T |
| `control_request/mcp_status`, `control_request/mcp_set_servers`, `control_request/mcp_reconnect`, `control_request/mcp_toggle`, `control_request/mcp_call`, `control_request/mcp_read_resource`, `control_request/mcp_message` | MCP servers | T |
| `control_request/reload_plugins`, `control_request/reload_skills`, `control_request/reload_output_styles`, `control_request/register_repo_root` | Read again from disk; add a folder | T |
| `control_request/file_suggestions`, `control_request/read_file`, `control_request/seed_read_state` | Files | T |
| `control_request/set_has_subscribers` | Whether anybody watches the output | T |

The package's code also names requests that its types do not declare, such as `end_session`, `side_question`,
`claude_authenticate` and `remote_control`. They are unpublished and can change without notice, so they are not part of this list.

## Words inside the messages

- **Why an API call failed** (`error` of `assistant` and `system/api_retry`): `authentication_failed`, `oauth_org_not_allowed`,
  `account_on_hold`, `verification_required`, `billing_error`, `rate_limit`, `overloaded`, `invalid_request`, `model_not_found`,
  `server_error`, `unknown`, `max_output_tokens`, `cloud_credential_error`.
- **Why a turn ended** (`terminal_reason` of `result`): `completed`, `aborted_streaming`, `aborted_tools`, `max_turns`,
  `budget_exhausted`, `api_error`, `model_error`, `image_error`, `prompt_too_long`, `blocking_limit`, `five_hour_line_reached`,
  `rapid_refill_breaker`, `malformed_tool_use_exhausted`, `structured_output_retry_exhausted`, `stop_hook_prevented`,
  `hook_stopped`, `tool_deferred`, `tool_deferred_unavailable`, `background_requested`, `conversation_ended`, `turn_setup_failed`.
- **Why the program refused to start** (`startup_failure_reason` of `result`): 29 values. One was recorded,
  `resume_target_not_found`. The others are about sign-in and organisation rules, settings files, the folder, the proxy, the shell,
  the version, terms to accept, and a conversation held by background work.

## How the program ends

| Ending | What is seen | Source |
|---|---|---|
| Its input is closed | It finishes the turn, waits for background work, and exits: 0 after a good last result, 1 after an error | H R |
| Its input is closed while a request is open | The tool fails, the turn ends with an ordinary result, exit 0. The request is not withdrawn | R |
| SIGTERM | Exit 143. The turn has no result | H R |
| SIGINT | Ends the turn, where SIGTERM leaves it unfinished | H |
| SIGKILL, or a crash | No result, no exit code of its own | R |
| It refuses to resume | One `result/error_during_execution` with zeros and `startup_failure_reason`, exit 1. `initialize` is never answered | T R |
| The connection to the program is lost | Nothing is seen. The program runs on, and its output is read again after a new attach | BeagleTerm's own |

## Where the tool differs from its spec

The models follow the tool.

1. A failed sign-in is a `result/success` with `is_error`. So `is_error` says whether a turn failed, not the subtype.
2. An interrupted turn is `result/error_during_execution`. Only `terminal_reason` and the notice before it tell it from a fault.
3. An interrupt withdraws each open request before it is answered. The types say only that a request can be withdrawn.
4. When text is being written, the interrupt is answered first, then the cut piece comes with `aborted`. When a tool runs, the tool's
   failed result comes in between.
5. Reads and questions called side by side ask at once. Commands (`Bash`) ask one after the other: the second only after the first
   has its result.
6. A prompt sent in a turn gives no turn of its own: there is one `result` for both.
7. After background work ends, Claude begins a turn that nobody asked for, with its own `system/init` and `result`.
8. `/compact` reports `compacting` before `system/init`, and its result counts no turns.
9. Answers to settings can come in another order than they were asked in.
