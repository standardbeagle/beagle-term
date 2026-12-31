# The channel to opencode: every message and when it may come

What BeagleTerm and `opencode acp` may send each other. The messages of the Agent Client Protocol itself, with their pages and rules, are
listed once in [acp-channel/spec.md](../acp-channel/spec.md). This page says what opencode does with each, what is its own, and where
it departs from the protocol. What BeagleTerm does with each message is in [coverage.md](coverage.md).

**Version.** opencode **1.19.6**, released 2026-11-17, protocol version 1, `@agentclientprotocol/sdk` 0.21.0.

**Sources**, read on 2026-12-30:

| Name here | What |
|---|---|
| source | [anomalyco/opencode](https://github.com/anomalyco/opencode) at tag `v1.19.6`: `packages/opencode/src/acp/` and `packages/opencode/src/cli/cmd/acp.ts` |
| docs | `packages/web/src/content/docs/acp.mdx` at the same tag, published at `https://opencode.ai/docs/acp` |
| recording | [tests/fixtures/opencode-channel](../../../tests/fixtures/opencode-channel), the real program at that version, by name |

Where the source and a recording disagree, the recording counts. The recordings are made by `node scripts/record-opencode-channel.mjs`: the real program in an
empty home, with a stand-in for the model's HTTP interface. They need no sign-in and hold no user data. `a-stop-without-answer` is the one that
cannot be made at will (see [Departures](#departures-from-the-protocol)).

**States.** The names of acp-channel/spec.md: `Started`, `Ready`, `Lost` for the connection; `SettingUp`, `Idle`, `Turn`, `Cancelling`, `Closed` for a
session. opencode refuses nothing for coming too early: it does not check that `initialize` was first.

The state diagrams are [opencode-session](../../states/opencode-session.md), [opencode-turn](../../states/opencode-turn.md),
[opencode-requests](../../states/opencode-requests.md), [opencode-channel-end](../../states/opencode-channel-end.md) and, for the panel itself,
[opencode-approvals](../../states/opencode-approvals.md).

## Transport and the program

| What | opencode | Source |
|---|---|---|
| Start | `opencode acp`, with `--cwd`, `--port`, `--hostname`, `--mdns`, `--cors`, `--pure`, `--print-logs`, `--log-level` | `cmd/acp.ts` |
| Frame | one JSON message per line on standard input and output | docs, recording `a-turn` |
| Error stream | log lines; with `OPENCODE_ACP_PROFILE=1` also lines that begin `[acp-profile]` | source |
| Ids of its requests | whole numbers from 0, counted for the connection | recording `two-approvals` |
| End | it ends with exit code 0 when its input closes. Killed, it leaves open requests without an answer | recordings `a-turn`, `killed-while-asked` |

## Client to agent: requests

| Method | Comes in | opencode's answer | Source |
|---|---|---|---|
| `initialize` | `Started` | `loadSession`; `mcpCapabilities` `http`, `sse`; `promptCapabilities` `embeddedContext`, `image`; `sessionCapabilities` `close`, `fork`, `list`, `resume`; one of `authMethods`, `opencode-login`; `agentInfo` | `start-and-settings` |
| `authenticate` | any | `opencode-login`: `{}`, and nothing happens. Any other id: `-32602` | `start-and-settings` |
| `session/new` | `Ready` | `sessionId` and `configOptions`: `model`, `effort` when the model has such levels, `mode`. No `modes` | `start-and-settings` |
| `session/load` | `Ready` | replays the conversation, then `configOptions`. Unknown id: `-32603`, "OpenCode service failure" | `loaded-again` |
| `session/resume` | `Ready` | `configOptions`, no replay | `loaded-again` |
| `session/fork` (not in the stable protocol) | `Ready` | a new `sessionId` and `configOptions`, after a replay of up to 20 messages | `loaded-again`, source |
| `session/list` | any | up to 100 sessions, `nextCursor` | `loaded-again`, source |
| `session/close` | session | `{}`, also for an id it does not know. A running turn is stopped first | `loaded-again`, source |
| `session/set_config_option` | session, also in `Turn` | all `configOptions`. Unknown option or value: `-32602` | `start-and-settings`, `setting-while-asked` |
| `session/set_mode` | session | `{}` | `start-and-settings` |
| `session/set_model` (never in the stable protocol) | session | `{}` | `start-and-settings` |
| `session/prompt` | `Idle`; in `Turn` it is taken too, and answered after the first | `stopReason`; `usage`, but not after `/compact` or an unknown command; `userMessageId` when the request carried `messageId` (source) | `a-turn`, `commands`, `two-prompts` |
| anything else | any | `-32601` | `start-and-settings` |

A prompt whose text begins with `/` is a command: one that opencode has is run, `/compact` shortens the context, and one it does not have ends the turn at once with
nothing said (`commands`).

Not announced and not known to it: `auth/status`, `logout`, `session/delete`, `session/options`, `session/set_title`.

## Client to agent: notifications

| Method | Comes in | What opencode does | Source |
|---|---|---|---|
| `session/cancel` | `Turn` | stops the work, marks open tool calls `failed`, ends the prompt with `cancelled`. Not always, see below. Unknown session: ignored | `stopped-while-writing`, source |
| `$/cancel_request` | any | nothing | source |

## Agent to client: requests

| Method | Comes in | What it carries | Source |
|---|---|---|---|
| `session/request_permission` | `Turn`, `Cancelling` | the tool call, and three answers: `once` (`allow_once`), `always` (`allow_always`), `reject` (`reject_once`). `cancelled` and an error count as `reject` | `two-approvals`, `one-refused` |
| `fs/write_text_file` | `Turn` | the text of a file an approved edit changes, when the request named the file and its change. Sent whatever the client announced. opencode does not wait for the answer and writes the file itself as well | `an-edit`, `two-edits` |

One approval at a time is open in a session; the next waits inside the program for the answer to the one before. Two requests are open at once when a file is
handed over and the next approval is asked for meanwhile (`two-edits`).

Never sent: `fs/read_text_file`, `terminal/*`, `elicitation/create`. opencode has a tool that asks the user a question, and it is switched off for ACP clients unless
`OPENCODE_ENABLE_QUESTION_TOOL` is set; then its question reaches nobody (source).

## Agent to client: `session/update`

| `sessionUpdate` | Comes in | Notes | Source |
|---|---|---|---|
| `agent_message_chunk` | `SettingUp` (replay), `Turn`, `Cancelling` | with `messageId` | `a-turn` |
| `agent_thought_chunk` | as above | with `messageId` | `a-turn` |
| `user_message_chunk` | `SettingUp` (replay) | never for a prompt just sent | `loaded-again` |
| `tool_call` | as `agent_message_chunk` | always `pending`. `kind`: `execute`, `edit`, `search`, `read`, `fetch`, `think` (a subagent), `other` | `two-approvals`, source |
| `tool_call_update` | as above | `in_progress`, several times while output comes; then `completed` or `failed` | `two-approvals`, `plan-and-failed-call` |
| `available_commands_update` | session | once after every start, before or after its answer | `a-turn`, `loaded-again` |
| `config_option_update` | session | after a change of the model, before the answer to it. Not for effort or mode | `start-and-settings` |
| `usage_update` | `Turn`, `Cancelling` | once, last before the end of a turn, a failed one too. Not when there is no answer or the size of the model's context is unknown | `a-turn`, `wrong-key` |

Never sent: `plan` (the list of tasks is the text of an ordinary tool call, `plan-and-failed-call`), `plan_update`, `plan_removed`, `current_mode_update`,
`session_info_update`, `notice`, `compaction_update`, `compaction_summary_chunk`, `subagent_update`, `session_message`, `session_message_chunk`.

## Endings of a turn

| Ending | When | Source |
|---|---|---|
| `end_turn` | the answer is complete; the user refused a tool; the answer was cut at the length limit | `a-turn`, `one-refused`, `other-endings` |
| `cancelled` | after `session/cancel` | `stopped-while-writing` |
| `refusal` | the provider's content filter stopped it | `other-endings` |
| `max_tokens` | in the source for one kind of error. A model that reports `length` ends with `end_turn` | source, `other-endings` |
| `-32603` with the provider's text and `data.errorName` | the provider refused the request, a wrong key (HTTP 401) included | `wrong-key`, `other-endings` |
| `-32602` | the session is closed or unknown | `loaded-again` |
| `-32000` | no key for the provider at all; the answer to `session/new` can be this too | source |
| no answer | the program ended; or a stop that went wrong | `killed-while-asked`, `a-stop-without-answer` |

`max_turn_requests` is never sent. A provider that asks to wait (HTTP 429) is asked again by opencode, and nothing about the wait is sent (`other-endings`).

## `_meta` and extensions

opencode answers `_meta.terminal-auth` in the sign-in method (the command to run) to a client that sends `clientCapabilities._meta["terminal-auth"]`, and an empty
`_meta` at the end of a turn. It has no extension methods.

## Departures from the protocol

1. **A subagent that needs an approval asks nobody.** opencode drops what its child sessions ask. The tool call stays `in_progress` and the turn waits until it is
   stopped (`a-helper-that-asks`). A subagent's text and tool calls are not sent either; its result is the tool call's (`a-helper`).
2. **A stop of such a turn is not always answered.** In one run of eight the prompt was still open a minute after `session/cancel`,
   though the protocol requires the end with `cancelled`. The recording `a-stop-without-answer` is that run, up to its last message; the other
   runs were not kept, but for `a-helper-that-asks`.
3. **An approval can come after `session/cancel`.** The queue inside the program goes on (`stopped-while-two-wait`). opencode ends the tool call it is about before it ends the turn. While the request has no answer, opencode sends no
   other approval in that session: the next turn that needs one waits (`asked-after-a-stop`).
4. A client that announces no `fs.writeTextFile` gets `fs/write_text_file` all the same (source).
5. An answer cut at the length limit ends with `end_turn`.
6. An unknown command ends the turn as if it had been answered.
7. A second `session/prompt` during a turn is accepted, and the two run as one: the second's output comes before the first is answered (`two-prompts`).

## What opencode 2.7.0 changes

The newest release, of 2026-12-29, is another program: rewritten in Rust and installed another way. It is not what is modelled or recorded here, but it
is what BeagleTerm's own install hint gives a user who has no opencode yet. From its source at
tag `v2.7.0`, `packages/cli-rs/crates/acp/src/`:

- questions reach the client as `elicitation/create` (`form`), when the client announced it;
- `compaction_update` and `compaction_summary_chunk`, for a client with `session.compaction`; `session_info_update`; and `session/delete`;
- `_session/steering`, a prompt for the turn that runs; `session/set_model` is gone;
- `opencode/retry`, `opencode/compaction` and `opencode/child-session` in the `_meta` of updates;
- `opencode/session/child_update`, an extension that carries what subagents do, for a client that sends
  `_meta["opencode/child-session-updates"]: true`;
- an answer cut at the length limit ends with `max_tokens`.

To move to it: run the recorder with `--opencode <program>`, and change the four models where a recording is no longer a walk.
