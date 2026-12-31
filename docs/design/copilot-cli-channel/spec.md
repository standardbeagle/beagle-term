# GitHub Copilot CLI: its whole channel

What BeagleTerm and GitHub Copilot CLI may say to each other when Copilot is the agent of an `/acp copilot` chat, and when.
Copilot speaks the Agent Client Protocol (ACP). The common part, every message of the protocol with its states, is
[the protocol's own list](../acp-channel/spec.md); this page has what is Copilot's: its version, what it announces, which
messages it knows, what it adds, and where it departs from the protocol. Where the program and a text differ, the program is right, and the
difference is listed under [Departures](#departures).

- **Version:** GitHub Copilot CLI **1.0.129**, protocol version 1, started as `copilot --acp --stdio`.
- **Models:** [session](../../states/copilot-cli-session.md), [turn](../../states/copilot-cli-turn.md),
  [requests](../../states/copilot-cli-requests.md), [end of the channel](../../states/copilot-cli-channel-end.md), and
  [a turn in the real panel](../../states/copilot-cli-panel.md), which runs the app in a browser.
- **What BeagleTerm does with each message:** [coverage](coverage.md).

## Sources

| Name below | What | Read on |
|---|---|---|
| help | `copilot help acp` of 1.0.129, the program's own reference of its channel | 2026-12-30 |
| docs | [ACP server](https://docs.github.com/en/copilot/reference/copilot-cli-reference/acp-server) on docs.github.com. It states no version or date, and calls ACP support a public preview, subject to change | 2026-12-30 |
| ACP | [the protocol's list](../acp-channel/spec.md), schema v1.39.1 of 2026-12-22 | 2026-12-30 |
| `name` | a recording of the real program, `tests/fixtures/copilot-cli-channel/name.jsonl` | 2026-12-30 |

The recordings are made by `scripts/record-copilot-channel.mjs`: the real program in an empty home, offline, with a scripted model behind
it in place of GitHub's. So they show the program's channel in full, and not what GitHub's own service answers: its rate limits and
quotas are recorded as the same HTTP answers (400 and 429) from the scripted model. No sign-in was used.

## States

| State | Means |
|---|---|
| Started | the program runs; `initialize` is not answered |
| Ready | `initialize` is answered, and no session is open |
| Signed out | the same, and Copilot has no sign-in and no model provider: it opens no session |
| Setting up | `session/new` or `session/load` is out |
| Idle | a session is open and no prompt is out |
| Turn | a prompt is out |
| Cancelling | `session/cancel` is out, and the prompt is not answered |
| Gone | the program has ended |

## What it announces

The answer to `initialize` (`plain-turns`):

| Field | Value |
|---|---|
| `protocolVersion` | 1 |
| `agentInfo` | `Copilot`, 1.0.129 |
| `agentCapabilities.loadSession` | true |
| `agentCapabilities.promptCapabilities` | `image` and `embeddedContext` true, `audio` false |
| `agentCapabilities.mcpCapabilities` | `http` and `sse` true |
| `agentCapabilities.sessionCapabilities` | `list`, `close` |
| `agentCapabilities.auth` | `logout` |
| `authMethods` | `copilot-login`, with the command to run in a terminal in `_meta.terminal-auth` |
| `_meta.steering.supported` | true |
| `_meta["github.com/copilot"].approveReadOnlyShellCommands` | what the client asked for; false without |

A client may ask for four things in `clientCapabilities._meta["github.com/copilot"]` (help): `approveReadOnlyShellCommands`,
`interactive` (a person drives this client; every client but GitHub's own counts as automation without it), and `events` (a list, see
[Its own notifications](#copilot-to-client-notifications)). Forms in `elicitation.form` are the fourth, and the protocol's own: without them Copilot asks no questions.

## Client to Copilot: requests

| Method | May come in | Answer | Refusal | Source |
|---|---|---|---|---|
| `initialize` | Started | see above | | `plain-turns` |
| `authenticate` | Ready, Signed out | | `-32000` while signed out: signing in is `copilot login` in a terminal | `signed-out` |
| `logout` | Ready, Idle | `{}` | | `unknown-methods` |
| `session/new` | Ready | `sessionId`, `modes`, `models`, `configOptions` | `-32000` Authentication required | `plain-turns`, `signed-out` |
| `session/load` | Ready | `modes`, `models`, `configOptions`, after the whole conversation was sent | `-32002` for a session it does not know; `-32000` signed out | `load`, `load-unknown`, `signed-out` |
| `session/list` | Ready, Idle | `sessions` | | `load` |
| `session/close` | Idle | `{}`; a later prompt to it gets `-32602` | | `load` |
| `session/prompt` | Idle; in a Turn it replaces the running one | `stopReason`, `usage` | `-32602` for a session it does not know | `plain-turns`, `overtaking-prompt`, `load` |
| `session/set_mode` | Idle, Turn | `{}`, after `current_mode_update` and `config_option_update` | `-32602` for a mode it does not have | `settings`, `settings-in-a-turn` |
| `session/set_model` | Idle, Turn | `{}` | | `settings` |
| `session/set_config_option` | Idle, Turn | all `configOptions` | `-32602`; a turn goes on | `settings`, `settings-in-a-turn` |
| `_session/steering` | Idle, Turn | in a turn `injected`, and the prompt still gets one answer; else `promptRequired`, `noRunningTurn` | | `steering`, help |
| `session/resume`, `session/fork`, `session/delete` | | | `-32601` | `unknown-methods` |

`configOptions` are `mode`, `model`, `allow_all` (`off`, `auto`, `on`) and, for models that have it, `contextTier` (help). The modes are Agent,
Plan and Autopilot, with the ids `https://agentclientprotocol.com/protocol/session-modes#agent`, `#plan` and `#autopilot`.

A prompt that is one text block with a slash command is that command (docs; `slash-command`): one that informs, such as `/context`, answers without the
model, and one that acts, such as `/review`, starts a turn like any other. Which there are comes in `available_commands_update`.

## Client to Copilot: notifications

| Method | May come in | What follows | Source |
|---|---|---|---|
| `session/cancel` | Turn | a chunk "Info: Operation cancelled by user", then the prompt is answered `cancelled`. No open tool call gets an end, and no open request is waited for | `cancel-text`, `cancel-two-permissions`, `cancel-question` |
| `session/cancel` | Idle | nothing | `cancel-text` |

## Copilot to client: requests

| Method | May come in | Answers | Source |
|---|---|---|---|
| `session/request_permission` | Turn | `selected` with `allow_once`, `allow_always` or `reject_once`; `cancelled` | `two-commands`, `always-allow` |
| `elicitation/create`, `mode: "form"` | Turn | `accept` with `content`, `decline`, `cancel` | `question`, `question-declined`, `cancel-question` |

- Several may be open at once, and may be answered in any order (`two-commands`, `question-and-permission`).
- `allow_always` is missing for a read-only command, which carries `_meta["github.com/copilot"].readOnly`, and for a background one (`read-only-command`, `background-command`).
- **A refused permission ends the turn.** Copilot ends the other calls that wait as `failed`, writes a note, and answers the prompt `end_turn`. The other request stays
  open: nothing takes it back, and an answer to it does nothing (`two-commands`).
- **`allow_always` can settle another request.** The other call completes, and its request stays open in the same way (`always-allow`).
- A question is different: Copilot waits for its answer even when a permission beside it was refused (`question-beside-refusal`).
- A client of BeagleTerm's kind is never asked to approve a plan: the tool for it does not exist for it, and the call fails (`plan-mode`).
- `fs/*` and `terminal/*` were never seen, though the client offered both: Copilot reads, writes and runs by itself.

## Copilot to client: notifications

`session/update`, by kind:

| Kind | May come in | Notes | Source |
|---|---|---|---|
| `available_commands_update` | Setting up, Idle, Turn | before or after the answer to `session/new`; again after a load | `plain-turns`, `load` |
| `config_option_update` | Setting up, Idle, Turn | all options; also with nothing changed | `settings` |
| `current_mode_update` | Idle, Turn | field `currentModeId` | `settings` |
| `session_info_update` | Turn | the title | `plain-turns` |
| `usage_update` | Turn | the context used and its size | `plain-turns` |
| `user_message_chunk` | Setting up | only in the replay of a load | `load` |
| `agent_message_chunk` | Setting up, Idle, Turn, Cancelling | see below | |
| `agent_thought_chunk` | Turn | | `plain-turns` |
| `tool_call` | Setting up (replay), Turn | `pending`. A subagent is the call `task` | `read-file`, `subagent` |
| `tool_call_update` | Setting up (replay), Turn | `completed` or `failed`; one without a status for a command that Copilot approved by itself | `edit-and-create`, `read-only-command` |
| `plan` | Turn | the whole checklist, from its to-do tool | `todos` |

An `agent_message_chunk` with a `messageId` is the answer. One without is Copilot's own remark, which begins "Info:", "Warning:" or "Error:":

| Remark | Comes | Source |
|---|---|---|
| a warning about its skills | once a session, before **or after** the answer to `session/new`, with no turn running | `plain-turns` |
| the file it made; that the user refused or cancelled | in a turn | `edit-and-create`, `cancel-text` |
| that its model failed or refused it (limit, bad request) | in a turn, which then ends as `end_turn` without `usage` | `model-limit`, `model-refuses` |

A subagent's text and thoughts come in the same session, marked with `_meta["github.com/copilot"].agentId` (`subagent`).

`github.com/copilot/sessionEvent` comes only to a client that asked for it with `events` (help; `activity-events`): `assistant.turn_start`, `assistant.idle` (the work in
the foreground is done, a background command may still hold the prompt open) and `session.idle` (nothing is running any more).

## How a turn ends

| Answer to `session/prompt` | When | Source |
|---|---|---|
| `end_turn` | the turn is complete (without `usage` when no model was asked, `slash-command`); also after a refused permission, and after an error of the model | `plain-turns`, `two-commands`, `model-limit` |
| `cancelled` | after `session/cancel`; the first of two prompts, when a second replaces it | `cancel-text`, `overtaking-prompt` |
| error `-32602` | the session is unknown or closed | `load` |
| none | the program ended | `killed-in-turn`, `terminated-in-turn` |

`max_tokens`, `max_turn_requests` and `refusal` are the protocol's and were not seen. `usage` counts the whole session so far, not the turn
(`plain-turns`). A command started in the background without `detach: true` keeps the prompt open until it ends (help; `background-command`).

## How the channel ends

| What happens | Copilot | Source |
|---|---|---|
| its input closes | ends open calls as `failed` and the prompt as `end_turn` when requests were open, exits with 0 | `input-closed-with-permission`, `signed-out` |
| SIGTERM | exits with 0; a prompt that was out is not answered | `terminated-in-turn` |
| it is killed | nothing is said | `killed-at-start`, `killed-between-turns`, `killed-in-turn` |

With `--port` in place of `--stdio` it serves several clients over TCP on 127.0.0.1 and does not end with a client (docs). BeagleTerm does not use it.

## Departures

| The protocol or a text says | Copilot 1.0.129 |
|---|---|
| updates of the answer come in a turn (ACP) | the warning about skills comes with no turn running, and nothing ends it |
| a request stays until the client answers | true, but it asks on: the request of a call that is over is never taken back |
| the client answers every open permission before a cancelled prompt ends (ACP) | the prompt is answered `cancelled` without waiting |
| a tool call ends as `completed` or `failed` (ACP) | the open calls of a cancelled turn get no end |
| a prompt may be sent when idle (ACP) | one sent in a turn replaces the running one (help says so) |
| `usage` of a prompt's answer is experimental, for the turn (ACP) | it is the sum of the session |
| an error of the model fails the turn | it is text, and the turn ends as `end_turn` |

## When a new version comes

Run `node scripts/record-copilot-channel.mjs <path of copilot>` (about half a minute). The test `copilot-channel-recordings.test.ts` then names the
first message that the models do not allow, or that no reader knows. Change the model to what the program does, then this page.
