# What answering a paused agent costs

A model provider keeps the conversation an agent sent it, its prompt cache, for a while after the last use. A message in that
time reads the conversation at a fraction of the price. A message after it sends the whole conversation again at full price.
For an agent with a large context, that one answer can cost more than an hour of its work.

BeagleTerm says so in one line beside the answer:

> Paused 3 h. Answering re-reads about 180k tokens.

It is a line, not a gate. The answer is sent with the same press as ever.

## Where it shows

- the message field of a `/claude` or `/acp` chat, Copilot's included, and the questions asked in it;
- a question or interview in the side panel and in the Inbox;
- a waiting agent on the project page;
- the phone: its Inbox, an agent's chat, and the message field of an agent's terminal.

Beside a chat's message field, **Compact first** runs the agent's own `/compact`, where the agent has that command. While the
cache still holds, that is the cheap way on. Once it has lapsed, compacting reads the conversation in full one time, and the
messages after it are cheaper. It is not offered beside a question: the agent cannot compact in the middle of a turn.

## When it shows

| The cache | The context | The line |
|---|---|---|
| holds | any | none |
| lapses soon (the last quarter of its lifetime, at most 10 minutes) | at least the threshold | "Answering is cheap until 14:20. After that it re-reads about 180k tokens." |
| lapsed | at least the threshold | "Paused 3 h. Answering re-reads about 180k tokens." |
| lapsed | not reported | "Paused 3 h, its cache has probably lapsed." |
| lapsed | below the threshold | none |
| not known | any | none |

The threshold is 100,000 tokens. Each computer keeps its own: Settings > General > Paused agents, or
`prompt-cache-warn-tokens` in its `server.kdl` ([live settings](../design/live-settings.md)).

What is not known is left out, never guessed. The share of the account's week is not shown: the usage figures give
percentages, not how many tokens a week holds.

## Where the figures come from

The session server on the agent's computer decides, by its own clock. The window, the phone, `bctl` and the MCP tools show what it says.

- **Claude Code** (chats and terminals): the last reply in its conversation file. Its time starts the rest. Its input, cache
  reads and cache writes together are the context. Its cache writes say whether the cache lives 5 minutes or 1 hour. A subagent's
  reply does not count, and after a compaction nothing is said until the next reply.
- **ACP agents**: the time of the last text, thought or tool call of a turn, and the context the agent reports (`usage_update`).
  The protocol has no cache lifetime, so the cache counts as lapsed after 24 hours, the longest that a provider documents.
- **Other agents in a terminal**: they report neither, so nothing is said.

Terminal output is never taken for a reply: a spinner or a resize prints too.

## For agents

`process.listActivity` (`bctl activity`) and `msg.directory` (`process_list`) carry `promptCache` on each row where it is known:
`{state, repliedAt, warmUntil, contextTokens, warns, working}`, with `state` one of `warm`, `lapsing`, `lapsed` and `unknown`.
The states and their rules are in the model: [prompt-cache](../states/prompt-cache.md). The messages are in
[messages](../api/messages.md#paused-agents).
