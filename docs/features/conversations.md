# Conversations of open panels

`bctl conversations --json` lists every agent conversation that an open terminal or chat of this host shows or can resume, whether or not its agent
runs. Whoever cleans up transcripts can ask it which ones are still wanted. It works without a window. Agents have the MCP tool `conversation_list`;
the server's method is `conversations.list`.

```json
{"complete": true, "problems": [], "instance": "default",
 "conversations": [{"provider": "claude", "conversation": "3de6…", "earlier": ["91c0…"], "process": "p-1", "folder": "/work/app",
   "desktop": "d-1", "detached": false, "state": "process-gone", "instance": "default"}],
 "unseen": [{"process": "p-7", "kind": "pty", "host": "ssh://basebox", "desktop": "d-1", "detached": false, "instance": "default"}]}
```

| Field | |
| --- | --- |
| `provider` | The agent: `claude`, `codex`, `opencode`, … `acp` when an agent chat does not say which agent it has. |
| `conversation` | Its id as the agent itself names it. `null`: not known, and any conversation of `folder` may be it. |
| `earlier` | Ids the same conversation had before, oldest first. Claude Code begins a new id at `/clear`, for example. |
| `process` | The terminal or chat. One panel can have several conversations. |
| `desktop`, `detached` | The desktop that shows it. `null`: none on this computer does; a window on another computer may. |
| `state` | `running`; `process-gone` (a restart or a crash ended it, and the panel can resume it); `ended-by-user` (you ended the agent, and its terminal is still open). |
| `instance` | The BeagleTerm instance it is in. All of the host are read. |

## When is a conversation closed?

A conversation has no open panel when **all** of these hold:

1. `complete` is `true`. When something can't be read, `complete` is `false`, `problems` says why, and `bctl` exits with 1. It still prints the rest.
2. It is in no `conversation` and no `earlier`.
3. No entry with `conversation: null` has its folder.
4. It can't be one of `unseen`: panels of this computer's desktops or server that run on another computer, whose conversations only that computer knows. Ask there too
   (`--host`), and when you can't, take the conversation for open.

## What counts as open

A terminal or chat is open while it runs, while a desktop has it (also a detached one), or while the server keeps what it takes to bring it back. It is gone from
the list once you close it. What is only kept because a message or a question still waits for its agent is not open.

- **You ended Claude, and the terminal stays open:** the conversation stays listed as `ended-by-user` until the terminal is closed, also over a restart.
- **Two seconds:** another instance's server writes what changes down a moment later, so an agent that was started in it just now can be missing that long.
- **Ids from before this version** that a conversation no longer has are not known, unless a chat's own record still names them.

## Where

`src/BeagleTerm.SessionServer/Conversations/`: `PanelRecords` (the one reader of what is kept of panels, also for the
[disk clean-up](disk-cleanup.md)), `ConversationList` (what is open and what it has), `ConversationRpcHandler`. Earlier ids are in the table
`past_conversations` of `posts.db`, written by `AgentConversations`. They are linked by the conversation alone. A terminal that
was lost and opened again has a new id; `continued_terminals` says whose place it took, so what was ended there stays listed until the new one is closed. Both
tables are for this list only: no mail follows them. Model: [listed-conversation](../states/listed-conversation.md). Once per server start, those older than 30 days that no open panel leads to are deleted.
