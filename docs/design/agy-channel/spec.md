# Antigravity (`agy acp`): every message and when it may come

What BeagleTerm and the Antigravity CLI may send each other, in version **1.6.6** of agy. agy speaks the Agent Client Protocol (ACP). What
every ACP agent has in common is in [the protocol's own list](../acp-channel/spec.md), with its states (`Started`, `Ready`, `SettingUp`,
`Idle`, `Turn`, `Cancelling`, `Closed`, `Lost`). This page says which of it agy has, what agy adds, and where it departs from the protocol.
[coverage.md](coverage.md) says what BeagleTerm does with each message.

## Sources

| Name below | Source |
|---|---|
| vendor page | `https://antigravity.google/docs/cli/acp`, read on 2026-12-30. The page has no date or version |
| changelog x.y.z | the output of `agy changelog`, entry of that version |
| recorded | the real `agy acp` 1.6.6 on Linux, on 2026-12-30: [`tests/fixtures/agy-channel`](../../../tests/fixtures/agy-channel), made by [`scripts/record-agy-channel.mjs`](../../../scripts/record-agy-channel.mjs). The file's name is given |
| ACP | the common list, protocol version 1, schema tag `schema-v1.39.1` |

agy publishes no schema of its own. Where a source and a recording differ, the recording counts.

## The models

| Model | Its part of the channel | Checked how |
|---|---|---|
| [agy-session](../../states/agy-session.md) | handshake, sign-in, new, loaded, resumed, forked and closed session, mode | against the recordings |
| [agy-turn](../../states/agy-turn.md) | a turn, what streams in it, a tool call, steering, cancel | against the recordings |
| [agy-requests](../../states/agy-requests.md) | approvals and questions, two open at once, as the user meets them | on the real `/acp` panel, and against the recordings |
| [agy-channel-end](../../states/agy-channel-end.md) | closed input, crash, and what is then still open | against the recordings |

`agy-channel-recordings.test.ts` replays each recording as a walk through all four and fails at a message no model allows. In two recordings the
client answers the later of two requests first, which a panel that shows one at a time cannot do. Those two are full walks of
agy-channel-end, where agy takes answers in any order, and leave agy-requests at that answer.

Not in a model: work that goes on in the background after a turn, with its updates and requests, and a sign-in that is lost while agy runs.

## Start

`agy acp` runs over its input and output. Its flags: `--add-dir`, `--agent`, `--sandbox`, `--dangerously-skip-permissions`, `--process-per-session`,
`--ide-mcp-port`, `--login`, `--log-file`, `--disable-telemetry` (vendor page).

`initialize` answers with `protocolVersion` 1 and `agentInfo.name` "Antigravity ACP Server", and announces (recorded, `plain-turn`):

| Capability | Value |
|---|---|
| `loadSession` | yes |
| `promptCapabilities` | `image`, `audio`, `embeddedContext`. At most 20 MiB for one attachment and 30 MiB for a prompt (vendor page) |
| `sessionCapabilities` | `resume`, `close`, `list`, `additionalDirectories`; also `fork` (not in the stable protocol) and `load` (not in the protocol) |
| `mcpCapabilities` | `http` |
| `auth` | `logout` |
| `_meta.antigravity` | `tier`, `systemPrompt.append`, `autoReview`, `turnUsage` |
| `authMethods` | `oauth-personal`, `gemini-api-key`, `agent-platform` |

Not announced: `session/delete`, `session/options`, `session/set_title`, `auth/status`. The first and the last answer `-32601` (recorded, `load-resume-fork`,
`plain-turn`); the other two were not tried.

## Client to agent

| Message | May be sent in | What agy does | Source |
|---|---|---|---|
| `initialize` | `Started`, and again later | answers as above | recorded, `before-initialize` |
| `authenticate` | any | signs in; `oauth-personal` opens a browser | vendor page. Not recorded |
| `logout` | any | signs out | announced. Not recorded |
| `session/new` | `Ready`, and before `initialize` | `sessionId`, `models`, `modes`, `configOptions`; signed out `-32000` | recorded, `plain-turn`, `signed-out` |
| `session/load` | `Ready` | replays the messages and tool calls, then answers; unknown session `-32002` | recorded, `load-resume-fork`; changelog 1.5.15 |
| `session/resume` | `Ready` | answers and replays nothing | recorded, `load-resume-fork` |
| `session/fork` | session | answers with a new `sessionId`, ready for a prompt | recorded, `load-resume-fork`; changelog 1.5.23 |
| `session/list` | any, signed in | the saved conversations, by `cwd` if asked | recorded, `plain-turn`; changelog 1.5.32 |
| `session/close` | session | `{}`. A running turn is cancelled first; later prompts answer `-32002` | recorded, `close-during-turn`, `load-resume-fork` |
| `session/set_mode` | session, also in `Turn` | answers, then `current_mode_update` and `config_option_update` | recorded, `plan-mode` |
| `session/set_config_option` | session, also in `Turn` | `configOptions`; ids `model`, `thought_level`, `mode` | recorded, `settings`, `settings-during-turn` |
| `session/set_model` | session | changes the model. ACP has removed this method | recorded, `settings` |
| `session/prompt` | `Idle` | starts a turn; answers when it ends, with `usage` | recorded, `plain-turn` |
| `session/prompt` | `Turn` | **steers** the turn, see below | recorded, `steered-turn`; vendor page |
| `session/cancel` | session | ends the turn; does nothing in `Idle` | recorded, `cancel-while-writing`, `cancel-when-idle` |
| `$/cancel_request` | while a request is open | nothing: the turn goes on. ACP leaves support open | recorded, `request-cancelled` |

Modes are `default`, `accept-edits`, `plan` and, with the sandbox on, `auto` (vendor page; the first three recorded).

## Agent to client

### Requests

| Message | May come in | Answers agy takes | Source |
|---|---|---|---|
| `session/request_permission` | `Turn`, also while others are open; after a turn when background work asks | option `allow` (`allow_once`), `deny` (`reject_once`), or `cancelled` | recorded, `edit-allowed`, `two-approvals`, `two-subagents`; changelog 1.5.10 |
| `elicitation/create`, form | as above, if the client announced forms | `accept` with `q1` or `q1_other`, `decline`, `cancel` | recorded, `question-answered`, `question-declined` |

agy never offers "always". It takes the answers in any order (recorded, `two-approvals` in the other order, `two-approvals-in-order` in the order
asked). A subagent asks through the same session. The id of its call is `<its own id>:<the call's id>`, so it shows that a subagent asks; nothing
connects that id with the `invoke_subagent` call that started it, so which of several asks is not said (recorded, `two-subagents`; changelog 1.5.16). No request
for a file or a terminal (`fs/*`, `terminal/*`) was ever sent, though the client announced both, and none with `mode: "url"`.

### Notifications

Only `session/update`, of these kinds:

| `sessionUpdate` | May come in | Source |
|---|---|---|
| `agent_message_chunk`, `agent_thought_chunk` | `SettingUp` (replay), `Turn`, `Cancelling`; after a turn from background work | recorded; changelog 1.5.10 |
| `user_message_chunk` | `SettingUp` (replay) | recorded, `load-resume-fork` |
| `tool_call`, `tool_call_update` | as `agent_message_chunk` | recorded |
| `available_commands_update` | session, first after setup | recorded |
| `usage_update` | session | recorded |
| `session_info_update` | session | recorded |
| `current_mode_update`, `config_option_update` | session, after a change of mode | recorded, `plan-mode`, `settings`, `settings-during-turn` |

Never seen: `plan`, also in plan mode (recorded, `plan-mode`: the plan is a file agy writes); `compaction_update`, `notice` and `subagent_update`, though only the first was
announced by the recorder. That is no proof that agy never sends them.

`_meta.antigravity.autoReview` on a tool call or an approval is agy's own judgement of it, in `auto` and `accept-edits` (changelog 1.5.25).

### A tool call

| Step | Status |
|---|---|
| announced | `in_progress`; a subagent's call `pending` |
| agy is about to ask | `pending` |
| allowed, or a question answered or declined | `in_progress`, then `completed` or `failed` |
| denied | `in_progress`, then `failed`, with a word to the model in its output |
| a command that ends with an error | `completed`; `rawOutput` has `output` and `exit_code` (recorded, `command-failed`) |
| a subagent is started (`invoke_subagent`: `Role`, `Prompt`, `TypeName`) | `completed` at once. That the subagent ended, or how, is never sent (recorded, `two-subagents`) |
| a plan is handed over, in plan mode | a file written with `ArtifactMetadata.RequestFeedback`, without an approval; then the turn ends. The next message is the answer, and the mode stays Plan until the client sets it (recorded, `plan-approved`) |

## Endings and errors

| What happens | What agy says | Source |
|---|---|---|
| the turn is done | `end_turn` with `usage`. Background tasks and subagents are waited for | recorded; changelog 1.5.15 |
| `session/cancel` | open tool calls `failed`, then `cancelled` with `usage`. Open requests are given up; a late answer is ignored | recorded, `cancel-while-asking`, `cancel-answered-late` |
| `session/cancel` after an approval was answered with an error | the same | recorded, `cancel-while-asking-with-error` |
| `session/close` in a turn | `cancelled` with `usage`; the tool call keeps `pending` | recorded, `close-during-turn` |
| a turn fails | an error with the reason as its message | changelog 1.5.9. Not recorded |
| a limit of the account | the vendor names no message of its own for it | not recorded: it would take a used-up account |
| signed out | `-32000` "Authentication required" | recorded, `signed-out` |
| a sign-in that Google refuses | `session/new` succeeds without a model in `models` and `configOptions`; each prompt then fails with "plan model not specified" | seen in the panel with a made-up token, [acp-round-1](../claude-panel-summit/acp-round-1.md), task 9. Not recorded |
| unknown session | `-32002` "Session not found" | recorded, `load-resume-fork` |
| unknown method | `-32601` | recorded, `plain-turn` |
| unknown mode, model or option | `-32602` | recorded, `settings` |

`max_tokens`, `max_turn_requests` and `refusal` are ACP's. Neither the vendor page nor a recording shows agy using them.

### The end of the channel

agy ends when its input closes, with exit code 0, also in a turn. It does not answer the prompt (recorded, `input-closed-during-turn`). After a kill nothing more
comes, and the prompt and the open request stay without an answer (recorded, `killed-while-asking`). The conversation stays on agy's disk, and a new agy can
load it.

## Where agy departs from the protocol

1. **A second prompt steers the turn.** ACP allows `session/prompt` only in `Idle`. agy answers the first prompt at once with `end_turn` and no `usage`, goes on with the
   work, and ends it as the answer to the second prompt. So an `end_turn` without `usage` does not mean that agy is at rest.
2. **A tool call goes back** from `in_progress` to `pending` before agy asks.
3. **`session/close` leaves a tool call open** at `pending`. The vendor page says that a cancelled turn ends its tool calls; after `session/cancel` that is so.
4. **A question the client can't take is not asked.** To a client without forms, the question's tool call stays `pending` for good, and agy goes on without the answer
   (recorded, `question-without-forms`).
5. **`session/new` works before `initialize`.** ACP wants `-32600`.
6. **`initialize` answers version 1** whatever version was asked for.
7. **Removed or unknown to ACP:** `models` in the setup answer, `session/set_model`, `sessionCapabilities.load`, and each capability a second time in snake_case.

## Not recorded

A sign-in (it opens a browser), a sign-in that lapses, `logout`, a turn that fails, a limit of the account, background work after a turn, and a conversation loaded by a new
agy. The recordings are from one computer whose own agy settings allow some commands without asking; each recording sets the mode to `default` first.
