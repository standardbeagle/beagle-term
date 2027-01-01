---
id: ai-integration
title: AI Integration
sidebar_label: AI Integration
sidebar_position: 5
---

# AI Integration

BeagleTerm opens AI agents as chat panels beside your terminals. There are two agent
commands: `/claude` and `/acp <agent>` (GitHub Copilot CLI, Antigravity, opencode, or any other
ACP agent). Type `/` in the command input to see everything that is available; the list shown
there is generated from the same registry the commands dispatch from.

## Agent chats

| Command | Opens | Backed by |
|---------|-------|-----------|
| `/claude [prompt]` | Claude chat | The `claude` CLI, run on a PTY/pipe process |
| `/claude [options] [prompt]` | Claude chat, started that way: `--model`, `--effort`, `--permission-mode`, `--add-dir` | The same |
| `/claude --resume [id \| words]` | An earlier conversation, from the list | The same |
| `/claude --continue` | The newest conversation of this folder | The same |
| `/acp --resume [agent]` | An earlier conversation of that agent, from the list | The same |
| `/acp [agent [args]]` | ACP agent chat | An Agent Client Protocol agent CLI (`copilot`, `agy`, `opencode`, `codex`, `cursor`, or any other) |

Text after `/claude` becomes the first prompt (`/claude Review my script`). There are no
aliases (`/c`, `/cp`) and no `/pilot` or `/copilot` command: GitHub Copilot is `/acp copilot`.

### The message box

The same in every agent chat, `/claude` and `/acp`:

- **What you have not sent is kept**: through a reload, a closed window, another desktop and a restart of the agent, on the
  computer BeagleTerm's window runs from. It goes when you send or delete it, and when you close the chat. One nobody came back to
  goes after 60 days. Attached files are not kept.
- **Attached files**: a picture is shown small in your message. An agent that takes pictures gets it with the message, up to 10 MB each;
  any other reads the file. Reading a file you attached is not asked about for as
  long as that agent runs; changing it is.
- **Earlier prompts**: ↑ in an empty box brings back what you last sent to an agent in this folder on this host, ↑ and ↓ go on
  from there. Ctrl+R searches them for the words in the box; Enter puts one in the box, Escape closes the list. What you wrote yourself is
  never replaced by ↑. The last 100 are kept, none longer than 4,000 characters.
- **`@`** offers the files of the agent's folder, without those git ignores.

### Claude (`/claude`)

```powershell
/claude
/claude "Review my PowerShell script for best practices"
```

BeagleTerm runs the Claude CLI and renders its JSON stream as a chat. The CLI must be installed
and on the PATH of the machine the session runs on. In a WSL or SSH workspace the CLI runs on
that host, not on the Windows GUI machine.

**Earlier conversations.** `/claude --resume` lists this project's conversations, also those made with
`claude` in a terminal. Words after it search; an id goes straight to that one. The same list opens with
`/resume` in a chat. `/claude --continue` opens the newest conversation of the folder without asking.

- Each row shows when it was last used, its folder, branch and size, and whether something has it open.
  An open one is gone to, never opened twice.
- **Details** shows the last messages. **Rename** gives the conversation a name of your own, kept by BeagleTerm on
  that machine; Claude's file is not changed, so `claude --resume` in a terminal still shows its title. An empty
  name brings the title back.
- **Copy in the same folder** goes on with a copy beside the original. **Copy to new worktree** gives the copy
  a worktree and branch of its own.

**How Claude starts.** These come before the message, `--resume` and `--continue`, in any order:

| Option | Takes |
|--------|-------|
| `--cwd <dir>`, or just a folder | Where Claude works |
| `--model <name>` | An alias (`opus`) or a full name |
| `--effort <level>` | `low`, `medium`, `high`, `xhigh`, `max` |
| `--permission-mode <mode>` | `default`, `acceptEdits`, `plan`, `auto`, `dontAsk`, `bypassPermissions`, `manual` |
| `--add-dir <dir>` | One more folder Claude may work in; repeat it for more |

A folder that is not on the host, a value Claude does not know and any other option are refused with a message, and nothing
starts. To start with words that look like an option, write `/claude -- --like this`. In the chat, model, effort and
permission mode are in the header at any time. Extra folders can be added while nothing has been said yet: Claude is
started again with them, and what you have typed stays. A restart, a resume and a new thread keep all of these.
`/acp` agents have no such options: what an agent offers is in its chat's header.

**Signed out.** When Claude refuses a message because its sign-in has expired, the header says "Signed out" and the
message stays in the chat's queue. **Sign in** starts Claude Code's own sign-in on the chat's host and opens its page in
your browser; `/login` does the same. Once you have authorized it there, the message is sent again by itself. BeagleTerm never reads or shows the
sign-in it makes. The page opens from the BeagleTerm app only, not from a browser window or a phone. If you signed in
somewhere else, with `claude` in a terminal say, press **Continue**.

**Limit reached.** When the account's usage limit is used up, the header says until when, in your time, and the message
stays in the queue. **Send it by itself then** sends it when the limit ends, also after a reload or a restart of the
session server; **Cancel** takes that back. You choose it each time: without it, the chat says that the limit is over and
waits for **Continue**. When Claude does not say when the limit ends, only Continue is offered.

**Permission requests.** When Claude asks to use a tool, the card shows what you need to judge it:

- For a file change, the changed lines with their line numbers and the lines around them, compared with
  the file as it is now on Claude's host. A write says whether the file is new or overwritten. If the
  file cannot be read, or the change no longer fits it, the card says so and shows no lines.
- For a command, the whole command and what Claude says it is for. A command that would run without
  Claude's sandbox says so.
- Everything else Claude gives the tool, by name.
- For a plan, all of it as formatted text, or as it was written where formatting would leave something
  out. Links show where they go. An approved plan stays in the chat. After you ask for a
  change, the next version shows what is different.

Characters that would hide or reorder text are shown as marks.

**What an answer covers.** The card says how far each answer reaches:

- **Approve** is for this once.
- **Accept edits for this session** changes Claude's own permission mode, so the picker in the header
  follows. In that mode Claude creates, changes and deletes files in its working folder,
  and in folders added to it, without asking, also with commands such as `rm`. Changes elsewhere are
  still asked about.
- **Always allow** appears when the CLI suggests a rule (the one its terminal UI offers as "don't ask
  again"). It grants that rule only until this Claude session ends. BeagleTerm never writes it to
  `.claude/settings.local.json`, which is where the CLI's own suggestion would save it.
- **Deny** can carry a reason, which Claude gets word for word. On a plan the same button is
  **Change the plan…**.

**Keys.** The card never takes the keyboard by itself. **Alt+A** in the chat brings it there. Then a
number chooses the button that shows it and Escape denies. In the field for a reason, Enter sends the
denial. After the answer the keyboard is back where it was.

### ACP agents (`/acp`)

```powershell
/acp copilot
/acp agy
/acp opencode
/acp codex
/acp cursor
```

Everything after `/acp` is the agent CLI to attach to. Five agents are built in, and BeagleTerm
adds the flags that put each into ACP mode:

| You type | Runs | Agent |
|----------|------|-------|
| `/acp copilot` | `copilot --acp --stdio` | GitHub Copilot CLI |
| `/acp agy` | `agy acp` | Google Antigravity CLI |
| `/acp opencode` | `opencode acp` | opencode (the picker's default choice) |
| `/acp codex` | `codex-acp` | Codex, through the official ACP adapter (install: `npm install -g @agentclientprotocol/codex-acp`) |
| `/acp cursor` | `agent acp` | Cursor CLI (install: `curl https://cursor.com/install -fsS \| bash`; it also ships with the Cursor app) |

`gemini` and `goose` are also known names (not offered in the picker): `/acp gemini` runs
`gemini --experimental-acp` (stripping allow-all flags) and `/acp goose` runs `goose acp`.
BeagleTerm puts the ACP arguments before your flags unless you already specified ACP mode. Any other agent runs as you typed it, and
flags you type are passed verbatim and never added to (`/acp my-agent --serve`). Each agent
uses its own sign-in; there is no API key or model setting in BeagleTerm. Gemini CLI is
end-of-life and replaced by Antigravity: use `/acp agy`.

**Earlier conversations.** `/resume` in the chat, **Resume an earlier conversation** in an empty one, or `/acp --resume agy` lists
what the agent keeps for this folder, also from a terminal. Words after `/resume` search. The chosen conversation opens with its
messages: in the chat's place while nothing was said there, else beside it. One that is open already is gone to. An agent that keeps no list says so.

**Commands of the agent's terminal.** `/resume`, `/login` and `/artifact` are not sent to an agent that does not offer them here: the
chat says what to do instead.

**Bare `/acp` opens a picker.** It lists the built-in agents with their install hints, and the
agent this project last started on this host is already selected, so **Enter** starts it again.
Type to filter, use **Up**/**Down** to choose, **Esc** to cancel. The host that runs the session
remembers each project's last agent (`acp-agents.db` in its data directory), so every window and
`bctl` on that host see the same choice; a project with no history preselects opencode.
`/acp --cwd <dir>` with no agent opens the picker for that directory's project and starts the
chosen agent there. `/acp <name>` skips the picker. If the host has `BEAGLE_ACP_COMMAND` set, bare `/acp` starts that
command without asking. `bctl chat open --kind acp` without `--agent` starts the same agent
the picker would preselect.

Claude is not an `/acp` agent. It runs through its own CLI only: the `/claude` chat, or `claude`
in a terminal. `/acp claude`, `/acp claude-agent-acp` and `/acp claude-code-acp` (by name, path,
or through `npx`) are refused with that message: Claude's ACP adapters bundle a second, older copy
of Claude Code and measured about 2.6x the memory and 4x the idle CPU of the CLI. A chat recorded
before this that ran Claude through an adapter still reopens read-only from its transcript, and
its **Continue in /claude** button resumes the same conversation (`claude --resume`) in a
`/claude` chat.

If a built-in agent is not installed on the host that runs the session, the chat says how to
install it and sign in. For Copilot CLI that is `npm install -g @github/copilot` (or
`winget install GitHub.Copilot`, or `brew install --cask copilot-cli`), then running `copilot`
once and signing in with `/login`.

### What an ACP agent runs with

An ACP agent gets the same environment as a terminal on its host, so it finds the same tools,
with three differences that make it a chat rather than a shell:

- **No `auto` secrets.** As for `/claude`, an agent gets only the secrets named for it; the
  `auto` secrets a terminal receives are left out.
- **The chat's identity.** When the chat is offered BeagleTerm's tools, the agent's
  `BEAGLE_PROCESS_ID` names the chat and its `BEAGLE_PROCESS_TOKEN` proves it, so `bctl`
  run from the agent's own shell acts as the chat. The token is revoked when the agent exits or
  the chat is closed, and a token the agent prints is masked before the chat, its transcript or
  a log sees it.
- **BeagleTerm's tools.** The chat hands the agent `bctl mcp` as an MCP server named
  `beagleterm`, plus any servers listed in Settings → Add-ons; see
  [MCP servers for `/acp` agents](acp-mcp-servers.md). Set `BEAGLE_AGENT_PLUGIN=off`, or turn
  the Settings switch off, to leave BeagleTerm's server out; the agent then has no identity.

### Model, mode and approval settings

The chat header shows the settings the agent itself reports over ACP, with the agent's own names
and values. BeagleTerm keeps no list of models; it shows whatever the agent offers on that host.
Agents that report nothing get no controls. What each built-in agent offered when it was last
checked (2026-12-12):

| Agent | Settings in the header |
|-------|------------------------|
| Copilot CLI | Model, Mode (Agent / Plan / Autopilot), Reasoning effort, Allow all (off / auto / on) |
| Antigravity | Model, Thinking level, Mode (Default / Accept edits / Plan) |
| opencode | Model, Effort, Mode (build / plan) |
| Codex | Mode (read-only / workspace-write / agent / full access), Collaboration mode (default / plan), Model, Reasoning effort, Fast mode (a toggle) |

"Always allow for this session" is the agent's own choice too. When the agent offers it on a
permission prompt, it appears as a button on that prompt. Otherwise the agent's approval setting
above does the same job: Copilot's Allow all, Antigravity's Accept edits, or Codex's full access.
BeagleTerm never adds a session grant the agent did not offer. An `/acp` permission prompt can
carry BeagleTerm's own "Always allow in this project" button, which saves a
[project rule](acp-review.md) on the host and answers later matching requests itself.

**What an `/acp` chat shows of the work, so that you can judge it:**

- **Approvals wait in line.** An agent and its subagents can ask several things at once. One is on screen, the oldest first, with
  "1 of 2 requests that wait for you"; the chat says that it waits for you until the last is answered. The line is the same after a
  reload and in a second window, and an answer given in one window is gone from the other.
- **The change is on the card** of an edit, and a long one scrolls. **Deny, and say why** sends your reason as your next
  message, because the protocol has no place for one in the answer.
- **A row of the work opens** on what its command printed, its exit code, or the lines it changed. Long output keeps its beginning
  and its end and says how much is left out. A command that ended with an error is marked as failed, whatever the agent calls it. What you
  denied says so, and nothing counts as edited or run before it was.
- **Plans** come as a card when the agent's turn is over: Approve, Change the plan (with what to change) or Reject. The answer goes
  as a message, and an approval takes the agent out of its Plan mode first.
- **Questions stay in the chat** with the answers that were chosen. An answer to a secret field is not shown.
- **Subagents** have the name, task and state their agent gives them.

An agent that sends less has plain rows and a plain card. What the agents do not send, and BeagleTerm does not guess:

| Agent | Not sent |
|-------|----------|
| Antigravity | That a subagent ended, and how. Which of several subagents asks: the card then lists the ones it can be |
| opencode | Approvals of its subagents |
| Codex | Names of its subagents |

**Codex and opencode ask because BeagleTerm has them ask.** Codex starts in Auto review, where it judges its own
commands. Below Allow all, BeagleTerm puts it in Read-only before your first message; there it asks before it changes a file or runs a command
that does more than read. opencode acts without asking unless its rules say otherwise, so BeagleTerm starts it with rules that ask. What
you deny or allow in opencode's own configuration stays as you wrote it. If either can't be done, the chat's header says that the agent may not ask.

The header follows the agent: a mode the agent changes on its own (its `/plan` command, for
example) shows the new value. An agent that reports its mode or model only through the older ACP
`modes` and `models` blocks gets the same controls, changed with `session/set_mode` and
`session/set_model`.

A chat that **Plan work** opens (docs/features/project-view.md) can name a model and an effort. The host puts the agent on them
before the first message. One the agent does not take is said in the chat, which goes on with the agent's own setting.

### Questions, compaction and usage

**File changes.** When the agent sends the change with its permission request, the prompt shows the
changed lines. ACP does not say where in the file they are, so they have no line numbers. If the
agent sends none, the prompt says so.

**Questions.** An agent can ask you something in the middle of a turn: Codex in plan mode and
Antigravity's ask-question tool both do. The question appears where a permission prompt does, as a
form built from what the agent asks for (choices, text, numbers, yes/no), or as a link to open with
its host shown. Answer, Decline and Cancel go back to the agent as ACP's accept, decline and
cancel. Stop answers an open question with cancel. Cursor's questions come as one form too, with
several answers where Cursor takes several. opencode has no question tool over ACP.

**Plans.** When Codex or Cursor has finished a plan, its text is in the chat and a card under it asks
whether to carry it out. Stop answers it with cancel.

No permission level answers a question or a plan, not even Allow all: they wait for you.

**Compaction.** A Compact button appears in the chat header when the agent offers its own
`/compact` command (Claude, Codex, Copilot CLI and Antigravity do; opencode does not), and sends
that command. BeagleTerm never compacts or summarizes on its own. While the agent compacts, the
chat shows one line that says so, and that line is updated when it finishes or fails. Claude
reports this on its own; ACP agents send it as `compaction_update`.

**Usage.** The stats strip shows what the agent reports and leaves out what it does not. It never
shows a zero for a number nobody reported. Context fill and cost come from ACP `usage_update`.
Token counts come from each turn's result, which opencode, Codex and Antigravity include. Copilot
CLI reports context fill but no token counts, so it shows none. Only opencode reports a cost.

### One-shot commands

Every agent chat, `/claude` and `/acp` with any agent, understands six commands that BeagleTerm
expands into a prompt: `/summarize`, `/explain`, `/fix`, `/translate`, `/rewrite` and `/extract`,
each followed by the text to work on (`/translate to Python: ...`). The chat shows what you typed
and the agent gets the full request. They appear in the slash menu beside the agent's own
commands. If the agent has its own command with the same name, the agent's command is used instead.

### Links in a chat

Web addresses and file paths in an agent's output are links in every agent chat: in its replies
(plain, as inline code or as a markdown link), in its folded working notes, and on the recorded screen
of a finished ACP terminal. Fenced code blocks stay plain text, with Copy and Insert.

- A web address opens as links do everywhere in BeagleTerm. A `localhost` address is the agent's
  host's, and its port is forwarded first.
- A file opens in the viewer, read on the agent's host. A relative path starts at the folder the
  agent works in. The viewer does not go to the line in `src/a.ts:12`; **Open in editor** does.
- Shift+click or a middle click opens the page or file in a panel. A right click offers the rest.

### Sessions survive the GUI

Agent chats live in the session server, not in the window. Reloading the GUI or losing a VPN
link detaches a chat rather than ending it, and a running agent keeps working. When you reconnect,
the chat reattaches with its transcript replayed. If the session server itself restarted, the
chat reopens read-only over the recorded conversation, with a Resume button when
BeagleTerm has a matching resume record, or Start over otherwise. Resume starts a new session if
the provider cannot resume the recorded one.

When the agent of an open chat ends by itself, the chat says so at once, with the exit code if it is
known, and offers Start over. The conversation and what you typed but did not send stay where they are.

The chat's close button
closes the view only and docks the agent, still running (panel-close.ts); Shut down on its dock
card, Ctrl+C twice in an idle chat, or shutting down its desktop is what ends it.

### Finding your way in a long chat

| Key | What it does |
|-----|--------------|
| `Page Up` / `Page Down` | Scroll the chat, also while you type |
| `Alt+Page Up` / `Alt+Page Down` | Go to your message before or after this place |
| `Ctrl+F` | Find in the whole chat, folded work included. `Enter` goes on, `Shift+Enter` goes back, `Escape` closes it |
| `Ctrl+O` | Open or fold all the work |
| `Escape` | Stop the running turn. In a chat at rest, two presses leave the chat; the agent keeps running |

### Copilot chats from older versions

Earlier versions ran GitHub Copilot through the Copilot SDK (`/pilot`). A desktop that still
holds one of those chats reopens it read-only over its saved transcript, with **Start an ACP
chat**, which opens `/acp copilot` beside it. Closing it removes it from the desktop; the
transcript stays on the host.

## Configuration

Agent behaviour is configured with environment variables, not a config file:

| Variable | Effect |
|----------|--------|
| `BEAGLE_ACP_COMMAND` | Agent CLI a bare `/acp` starts without opening the picker |
| `BEAGLE_AGENT_PLUGIN=off` | No `bctl mcp` server for ACP agents (and no agent plugin for terminals) |

## Troubleshooting

**Claude does not start.** Check that the CLI is installed where the session runs:

```powershell
claude --version
```

**An ACP agent will not authenticate.** Sign in with the agent's own CLI (`copilot` then `/login`,
`agy`, `opencode auth login`, `agent login` for Cursor; Codex asks for a ChatGPT login, or reads
`CODEX_API_KEY` / `OPENAI_API_KEY`; Cursor also reads `CURSOR_API_KEY`); BeagleTerm uses its credentials.

**Unknown command.** A slash-shaped word that no command claims is reported as unknown with
suggestions. `/pilot` and `/copilot` are unknown: use `/acp copilot`.
