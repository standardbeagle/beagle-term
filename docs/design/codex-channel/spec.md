# Codex: every message of its channel and when it may come

What passes between BeagleTerm and Codex in an `/acp codex` chat, in both directions, with where it is written and the state in which it
may come. BeagleTerm talks to **codex-acp**, an adapter, over the Agent Client Protocol (ACP); codex-acp talks to **Codex** (`codex app-server`)
over a protocol of Codex's own. So this page has three parts: the protocol as codex-acp speaks it, what is Codex's own, and what the
adapter hides or changes.

What BeagleTerm does with each message is in [coverage.md](coverage.md). The models made from this list are
[codex-session](../../states/codex-session.md), [codex-turn](../../states/codex-turn.md),
[codex-requests](../../states/codex-requests.md) and [codex-channel-end](../../states/codex-channel-end.md).

## Versions and sources

| What | Version | Short name below |
|---|---|---|
| `@agentclientprotocol/codex-acp`, the adapter BeagleTerm starts for `/acp codex` | 2.3.0 of 2026-10-26, commit `344a5206` of [agentclientprotocol/codex-acp](https://github.com/agentclientprotocol/codex-acp). Version 2.9.0 is out; this page is about the one installed | a file name, such as `CodexAcpServer.ts`, in its `src` |
| `@openai/codex`, which it brings along | 0.164.0; its types are generated into `src/app-server` | `app-server` |
| `@agentclientprotocol/sdk` | 2.0.2 | |
| ACP | the adapter speaks 1 and 2 and takes the one of the first `initialize`; BeagleTerm asks for 1 | [ACP v1](../acp-channel/spec.md), the common list |
| The real program, recorded | 2.3.0, on 2026-12-30 | `rec:` and a file in [tests/fixtures/codex-channel](../../../tests/fixtures/codex-channel) |

All sources were read on 2026-12-30. The recordings are of the real codex-acp and the real Codex; only the model behind them is a stand-in on the same
machine that answers with a script (`scripts/record-codex-channel.mjs`). A recording with a ChatGPT sign-in is still to be made.

## States

The names are those of [ACP v1](../acp-channel/spec.md#states): `Started`, `Ready`, `Lost` for the connection; `SettingUp`, `Idle`, `Turn`,
`Cancelling`, `Closed` for a session. "Session" stands for `Idle`, `Turn` and `Cancelling`, "any" for every state from `Ready` on. Codex
adds one: `Down`, in which codex-acp runs but Codex itself does not. The next request starts it again.

## Start and sign-in

`initialize` is answered with (`CodexAcpServer.ts`, `rec: signed-out`):

| Field | Value |
|---|---|
| `protocolVersion` | 1 |
| `agentInfo` | `@agentclientprotocol/codex-acp`, title `Codex`, `2.3.0` |
| `agentCapabilities.loadSession` | true |
| `.promptCapabilities` | `image`, `embeddedContext`; no `audio` |
| `.mcpCapabilities` | `http`; not `sse`, not `acp` |
| `.sessionCapabilities` | `resume`, `list`, `close`, `delete`, `fork`, `additionalDirectories`, `subagents`, `systemPrompt` |
| `.auth.logout`, `.providers` | present |
| `._meta.authStatus` | present: `_auth/status_update` will come |
| `_meta.steering.supported` | true: `_session/steering` may be used |
| `authMethods` | see below |

| Sign-in method | When offered | How it goes |
|---|---|---|
| `api-key` | always | the key travels in `_meta` of `authenticate` |
| `chat-gpt` | unless `NO_BROWSER` is set | a browser opens on the machine of the agent |
| `chat-gpt-device-code` | the client announced `elicitation.url` | `elicitation/create` with `mode: "url"` and the `requestId` of the `authenticate`, then `elicitation/complete` |
| `gateway` | the client announced `auth._meta.gateway` | address and headers in `_meta` |

Codex signed out is no error at the start: `initialize` succeeds, and `session/new` and `session/load` are refused with `-32000`
"Authentication required" (`rec: signed-out`). A sign-in lost later shows as the same error on `session/prompt` (`rec: sign-in-lost`).

## Client to agent

Requests, unless it says notification. What the common list says of a method is not repeated.

| Method | May be sent in | What Codex does of its own | Source |
|---|---|---|---|
| `initialize` | `Started` | as above | `CodexAcpServer.ts` |
| `authenticate` | any | as above; fails with `-32000` "Sign-in did not complete" | `CodexAuthMethod.ts`, `login.ts` |
| `logout` | any | signs Codex out for every chat on the machine | `CodexAcpServer.ts` |
| `session/new` | `Ready` | also answers `models`, an older way to name the models | `rec: turn-with-command` |
| `session/load` | `Ready` | replays, before the answer: `available_commands_update`, the title, then the conversation, its calls already `completed`. An unknown session is `-32603` with `data.details` "no rollout found for thread id …" | `rec: resumed` |
| `session/resume`, `session/list`, `session/delete`, `session/close` | as in the common list | `session/close` answers an open prompt with `cancelled` | `AcpAgentRouter.ts` |
| `session/fork` | session | an addition of the SDK to version 1: a copy of the conversation as a new session | `SessionFork.ts` |
| `session/set_mode` | session | answered with `{}`, and no update follows | `AcpAgentRouter.ts` |
| `session/set_config_option` | session | the settings are listed below. One it does not know is `-32602` "Invalid params" | `rec: settings` |
| `session/prompt` | `Idle`. In `Turn` a second one waits in the adapter until the first is over, where the common list has it refused | see "A turn" | `CodexAcpServer.ts` |
| `session/cancel`, notification | `Turn`; ignored in `Idle` | open requests are taken back with `$/cancel_request`, the turn is interrupted, the prompt is answered `cancelled` | `rec: cancel-text`, `cancel-open-request` |
| `providers/list`, `providers/set`, `providers/disable` | any | the address and key of the model's provider | `AcpAgentRouter.ts` |

### Extension methods

| Method | May be sent in | Does |
|---|---|---|
| `_session/steering` | `Turn`, `Idle` | gives words to the running turn; answers `injected`, `startedNewTurn` or `failed` |
| `_session/goal`, older `_codex/session/goal_control` | session | sets, pauses or clears a goal that Codex works on by itself |
| `_session/async_task/stop` | session | ends a command that runs in the background |
| `_session/rename`, `_session/archive`, `_session/unarchive` | any | changes a stored session |
| `_session/list/subscribe`, `_session/list/unsubscribe` | any | starts and stops `_session/list/changes` |
| `_codex/hooks/list`, `_codex/hooks/trust` | any | Codex's hooks, and which of them the user trusts |
| `authentication/status`, `authentication/logout` | any | older names, version 1 only |
| `session/set_model` | session | older way to choose the model |

(`AcpAgentRouter.ts`, `AcpExtensions.ts`, `AcpSessionExtensions.ts`, `GoalExtension.ts`, `CodexHookTrust.ts`, `AirExtension.ts`.)

### Settings

`configOptions` of a session (`rec: turn-with-command`):

| `id` | Values | At the start |
|---|---|---|
| `mode` | `read-only`, `workspace-write`, `agent`, `agent-full-access` | `agent`, named "Auto review": Codex judges its own commands and asks only about what it finds unsafe (`rec: own-review`) |
| `collaboration_mode` | `default`, `plan` | `default` |
| `model` | the models of the account | the account's |
| `reasoning_effort` | those of the model | the model's |
| `fast-mode` | on or off, for a client with `session.configOptions.boolean` | off |

### Slash commands

A prompt that begins with one of these is a command (`CodexCommands.ts`; announced in `available_commands_update`): `/plan`, `/mcp`, `/skills`,
`/status`, `/review`, `/review-branch`, `/review-commit`, `/compact`, `/goal`, `/rename`, `/logout`, and `$name` for each skill. `/status` answers with text and
`/plan` with a `config_option_update`; neither starts a turn of Codex, and both end the prompt with `end_turn` (`rec: settings`).

## Agent to client: requests

Each stays open until it is answered, and several may be open at once (`rec: two-requests`; a subagent's beside the main agent's). All come in `Turn`. An answer that is an error
counts as `cancel`.

| Request | About | Options or fields | Source |
|---|---|---|---|
| `session/request_permission` | a command | `allow_once`, `allow_for_session`, `accept_execpolicy_amendment` (commands that start so), `apply_network_policy_amendment:N`, `decline`, `cancel`. Codex chooses which of them it offers | `permissions`, `rec: turn-with-command` |
| | a change of files | `allow_once`, `allow_for_session`, `cancel` | `rec: file-edit` |
| | more rights in the sandbox | `allow_permissions_turn`, `allow_permissions_turn_strict_auto_review`, `allow_permissions_session`, `reject_permissions` | `permissions` |
| | a tool of an MCP server | `allow_once`, `allow_session`, `allow_always`, `cancel`; `_meta.is_mcp_tool_approval` | `mcp` |
| | a message of an MCP server that has no fields | `accept`, `decline`, `cancel`; the call is named `elicitation:…` and never announced | `CodexElicitationHandler.ts` |
| | a finished plan | `implement_plan`, `revise_plan`; kind `switch_mode`, the call is named `plan-review:…`. It comes after `threadStatus` said `idle`, inside the same `session/prompt` | `rec: question-and-plan` |
| `elicitation/create`, `form` | a question of Codex, in plan mode | one choice per question with "None of the above", and a text field `<id>_note`; `_meta.codex.autoResolutionMs` when it goes on by itself after a time | `rec: question-and-plan` |
| | a question of an MCP server | the server's own schema | `rec: mcp-question` |
| `elicitation/create`, `url` | a page an MCP server wants opened, or a sign-in | `elicitationId` | `CodexElicitationHandler.ts` |

codex-acp never sends `fs/*` or `terminal/*`: Codex reads files and runs commands itself.

A **subagent's** request comes on the main session. It names a call that was never announced and is never updated (`rec: subagent`).

## Agent to client: notifications

| Method | May come in | Says | Source |
|---|---|---|---|
| `session/update` | see below | | |
| `$/cancel_request` | while the request is open | the request is taken back: at a cancel, when a question's time is up, when Codex dies | `rec: cancel-open-request` |
| `elicitation/complete` | after an `elicitation/create` with `url` | the page did its work | `CodexElicitationHandler.ts` |
| `_auth/status_update` | from `SettingUp` on, and at every change | who is signed in: `kind` is `account`, `api_key`, `gateway`, `external` or `none` | `AuthStatusMeta.ts`, `rec: turn-with-command` |
| `_session/list/changes` | after `_session/list/subscribe` | a stored session changed | `AcpSessionExtensions.ts` |

### Kinds of `session/update`

| `sessionUpdate` | May come in | Of Codex's own | Source |
|---|---|---|---|
| `available_commands_update` | after the answer to `session/new`; in a `session/load`; later when skills change | | `rec: resumed` |
| `session_info_update` | session | with `title`: the conversation's name, written by the model after the first turn. With `_meta.codex.threadStatus`: `active` (with `waitingOnApproval` or `waitingOnUserInput`), `idle`, `systemError`. With `_meta.codex.error`: an error Codex tries again after. With `archived`, `closed` or a goal | `CodexEventHandler.ts` |
| `user_message_chunk` | `SettingUp`, in a replay | never for a live prompt | `rec: resumed` |
| `agent_message_chunk` | `Turn`, `Cancelling`; replay | also carries plans, warnings, the output of commands such as `/status`, and errors of the model | `rec: model-fails` |
| `agent_thought_chunk` | as above | also "Model rerouted from … to …" | `rec: turn-with-command` |
| `tool_call`, `tool_call_update` | as above | the output of a command is in `_meta.terminal_output_delta` and its end in `_meta.terminal_exit`. Codex's own judgement of a command is a call of kind `think`, "Guardian Review" (`rec: own-review`). Subagents are calls named `spawnAgent`, `wait` (`rec: subagent`) | `tool-calls` |
| `plan` | `Turn` | the checklist; `priority` is always `medium` | `CodexEventHandler.ts` |
| `usage_update` | session; also right after a `session/load` | `used` and `size`, no cost | `rec: resumed` |
| `config_option_update` | `Turn` | after `/plan` and after a plan was approved | `rec: settings` |
| `compaction_update` | `Turn` | `in_progress`, then `completed`, `failed` or `cancelled`. Only for a client with `session.compaction` | `rec: compaction` |

`current_mode_update` is never sent. `plan_update`, `notice`, the updates of `subagents` and those of background tasks are sent only to a client that announces them, which BeagleTerm does not.

## A turn and its endings

In order: `threadStatus` `active`; thoughts, calls, text, `usage_update` and requests; `threadStatus` `idle`; after the first turn the title; the answer
to `session/prompt`, with `usage` and `_meta.quota`. A turn can go on after `idle`: an approved plan is carried out in the same prompt.

| The prompt is answered with | When | Source |
|---|---|---|
| `end_turn` | the turn is over | `rec: turn-with-command` |
| `end_turn`, the error as text before it | the model or its provider failed for good; `threadStatus` was `systemError` | `rec: model-fails` |
| `cancelled` | after `session/cancel` | `rec: cancel-text` |
| `cancelled`, with no `session/cancel` | the user refused a command | `rec: command-refused` |
| error `-32603` "Internal error", `data.codexErrorInfo` `usageLimitExceeded` | the account's limit is reached; the reason came as text before it | `rec: usage-limit` |
| error `-32000` | the sign-in no longer holds | `rec: sign-in-lost` |
| error `-32600` | an image for a model that takes none | `CodexAcpServer.ts` |
| error `1001` | Codex died; see below | `rec: codex-crashes` |
| nothing | codex-acp died | `rec: adapter-dies` |

`refusal`, `max_tokens` and `max_turn_requests` are never sent.

## The end of the channel

| What ends | How it shows | What then | Source |
|---|---|---|---|
| Codex, in a turn | the open updates stop; the prompt is answered with `1001`, a sentence for the user and `data` `{exitCode, signal, restartable, retryAfterMs?}` | `Down`; the next request starts Codex again, in the same session | `rec: codex-crashes` |
| Codex, between turns | nothing is sent | `Down` | `app-server-recovery` |
| Codex, too often: 5 times in five minutes, or twice in 30 minutes while the same conversation opens | `1001` with `restartable: false` | the chat cannot go on | `app-server-recovery` |
| Codex, before the session had a message | `1001`: "Session … had no messages yet and was lost when the Codex app-server restarted. Start a new session." | the session is gone | `app-server-recovery` |
| codex-acp | the process ends and no open request is answered | `Lost` | `rec: adapter-dies` |
| the client closes codex-acp's input | it ends itself, Codex with it | `Lost` | every recording but `adapter-dies` |

## Where Codex departs from the protocol

The models follow the program, not the text.

1. It answers `cancelled` though nobody cancelled, when the user refuses a command.
2. After a cancel, a call that waited for the user's leave gets no last update (`rec: cancel-open-request`). It just stops.
3. An error of the model is text of the answer, followed by `end_turn`.
4. A second `session/prompt` in a turn is not refused; it waits.
5. Permission requests name calls that no `tool_call` announced: a subagent's, a plan's, an MCP server's message.
6. Its extension `_auth/status_update` says what ACP's `auth/status_update` says, under another name.

## What codex-acp hides or changes

Codex tells the adapter 87 kinds of notification and asks it 10 kinds of request (`app-server`, `ServerNotification.ts`, `ServerRequest.ts`).

| Of Codex | Becomes |
|---|---|
| `item/agentMessage/delta`, `item/plan/delta` | `agent_message_chunk` |
| `item/reasoning/summaryTextDelta`, `textDelta`, `summaryPartAdded`, `model/rerouted` | `agent_thought_chunk` |
| `item/started`, `item/completed`, `item/commandExecution/outputDelta`, `…/terminalInteraction`, `item/mcpToolCall/progress`, `item/autoApprovalReview/*`, `fuzzyFileSearch/*` | `tool_call`, `tool_call_update` |
| `turn/plan/updated` | `plan` |
| `thread/tokenUsage/updated` | `usage_update` |
| `thread/name/updated`, `thread/status/changed`, `thread/archived`, `thread/unarchived`, `thread/closed`, `thread/goal/*` | `session_info_update` |
| `thread/compacted` and the compaction item | `compaction_update` |
| `error` that Codex tries again after | `session_info_update` with `_meta.codex.error` |
| `error` for good | text, or the error of the prompt |
| `warning`, `configWarning` | text "Warning: …", "Config warning: …"; a `notice` for a client with `session.notices` |
| `item/commandExecution/requestApproval`, `item/fileChange/requestApproval`, `item/permissions/requestApproval` | `session/request_permission` |
| `mcpServer/elicitation/request` | `elicitation/create`, or `session/request_permission` when it has no fields |
| `item/tool/requestUserInput` | `elicitation/create` |

Kept to itself, so BeagleTerm cannot know of it:

| Of Codex | About |
|---|---|
| `deprecationNotice` (for a client without `session.notices`), `guardianWarning` | things Codex wants the user to know |
| `account/rateLimits/updated` | how much of the account's limit is used; only `/status` tells |
| `hook/started`, `hook/completed` | the user's hooks |
| `mcpServer/startupStatus/updated`, `mcpServer/oauthLogin/completed`, `mcpServer/event/stream/notification` | an MCP server that does not start or wants a sign-in |
| `modelProvider/authRecovery*`, `account/login/completed`, `account/updated`, `account/gatewayOAuth/changed` | the sign-in; what changes shows in `_auth/status_update` |
| `model/verification`, `model/safetyBuffering/updated`, `turn/moderationMetadata`, `autoApprovalReview/strictReviewRequired` | the model's safety checks |
| `item/fileChange/outputDelta`, `item/fileChange/patchUpdated`, `turn/diff/updated`, `fs/changed` | a change while it is written |
| `thread/started`, `deleted`, `reverted`, `readState/changed`, `prediction/updated`, `queue/changed`, `project/updated`, `settings/updated`, `attachment/updated`, `environment/*`, `project/changed` | the stored conversations |
| `thread/realtime/*`, `windows/*`, `windowsSandbox/*`, `remoteControl/*`, `app/list/updated`, `externalAgentConfig/*`, `process/*`, `command/exec/outputDelta`, `rawResponse*`, `skills/changed`, `serverRequest/resolved`, `turn/started`, `turn/completed` | parts the adapter does not use, or uses only itself |
| `item/tool/call`, `account/chatgptAuthTokens/refresh`, `attestation/generate`, `applyPatchApproval`, `execCommandApproval` | requests the adapter does not serve |
