# BeagleTerm reviews

**BeagleTerm reviews** is a permission level for `/acp` chats, between Accept edits and Allow all. Each time the agent asks for permission, BeagleTerm checks the request on the computer the agent runs on. Clearly safe requests are allowed. Everything else is put to you with the reason. Nothing is refused without you seeing it.

It is rules only: no model, no network, no cost.

A question or a plan is never answered for you, at this level or any other: which colour, or whether to carry a plan out, is yours to say.

## What it cannot do

It is a filter on what an agent **asks**, not a fence around the agent.

- **Agents do some things without asking.** BeagleTerm never sees those. What agy does is [below](#what-agy-does-without-asking). An agent's own saved "always allow" rules also skip the question.
- **An allowed command runs with all your rights.** `npm test` runs the project's tests, including code the agent has just written.
- **The check happens before the action.** A file swapped for a link in between is not noticed.

If you need a hard limit on what an agent can do, run it in a container or a separate account.

## What is allowed

Only inside the project folder: the git repository the chat works in, or the chat's folder when there is none. Links are followed to where they really lead. A chat in your home folder or a system folder has no project, so everything is asked.

- **Reading** files: `ls`, `pwd`, `cat`, `head`, `tail`, `wc`, `nl`, `stat`, `file`, `du`, `cut`, `sort`, `grep`, `rg`, `diff`, `cmp`, `basename`, `dirname`, `realpath`, `readlink`, `echo`, `true`, `false`, `which`, `md5sum`, `sha256sum`, `tree`, `find` (no `-exec`, no `-delete`). On Windows: `dir`, `ls`, `type`, `cat`, `pwd`, `echo`, `Get-Location`, `Get-ChildItem`, `Get-Content`, `Test-Path`, `rg`.
- **Editing** project files, and `mkdir` / `touch`.
- **Git that only looks:** `status`, `diff`, `log`, `show`, `blame`, `rev-parse`, `ls-files`, `ls-tree`, `describe`, `shortlog`, `merge-base`, `rev-list`, `show-ref`, `name-rev`, `grep`, `cat-file`, `count-objects`, and listing with `branch`, `tag`, `remote`, `stash`, `worktree`.
- **Build, test and lint:** `npm` / `pnpm` / `yarn` / `bun` scripts named like a check (`test`, `build`, `lint`, `typecheck`, …), `jest`, `vitest`, `tsc`, `eslint`, `prettier`, `mocha`, `svelte-check`, `dotnet build|test|format`, `cargo build|test|check|clippy|fmt`, `go build|test|vet`, `pytest`, `ruff check`, `mypy`, `make test|build|check|lint`, and Maven or Gradle `test` / `build`.
- **Deleting build output** that git ignores, such as `dist`.

Each program has a list of options BeagleTerm knows. Any other option is asked.

### The project's own scripts

A build or test command runs whatever the project says, and the agent may have just changed that. Such a command is allowed only while the files that decide what it runs (`package.json`, `Makefile`, project files, tool configs, scripts) are the same as in the last commit. If one changed, or the agent changed one in this chat, you are asked and told which. The text of a `package.json` script is checked too, so a `check` script that publishes is asked about.

Ordinary code the agent just wrote does run when it runs the tests. Asking for that would mean asking on every test run.

## What you are asked about

Deleting anything else, moving files, anything outside the project, pushing, resetting or rewriting git history, committing, publishing, deploying, installing packages, using the network, other computers, files that may hold secrets (`.env`, keys, tokens, `~/.ssh`), cloud and account tools, administrator rights, system settings, stopping programs, changes to git hooks, editor or agent settings, every tool BeagleTerm does not know, and every command it could not read completely: variables, wildcards, command substitution, loops, scripts piped to a shell, coded text.

What the agent says about a command is never considered. Only the command is.

## Your standing answers

- **Always allow in this project**, on a question. An `/acp` approval has it at Ask and Accept edits too, and your answer holds at
  each of these levels: BeagleTerm then answers that request itself and says so in the chat.
- **Always ask about this**, on something BeagleTerm just allowed.

Each covers exactly that command in that folder, exactly those files, or that tool with exactly those arguments, and the card says which before you choose. They are listed and can be removed in **Settings › Shell › What agents may always do**. A command BeagleTerm could not read completely cannot be remembered.

Only you can turn this level on, in the window or on a paired phone with Full terminal. An agent cannot. A chat
the phone starts or resumes begins at Ask or Accept edits; turn reviews on in the chat's settings there.

## What agy does without asking

Measured with agy 1.5.30 on Linux on 2026-12-14, in a git project under a home folder that agy trusts:

| Action | agy's Default mode | agy's own Accept edits mode |
|---|---|---|
| Read a project file | does it | does it |
| Edit or create a project file | asks | does it |
| **Change a CI file (`.github/workflows`) or create a `.bashrc` in the project** | asks | **does it** |
| Write `.git/hooks` or `.vscode` in the project | asks | asks |
| Read or write elsewhere under your home folder | asks | asks |
| **Read or write anything in `/tmp`** | **does it** | **does it** |
| Run a command | asks | asks |

BeagleTerm keeps agy in its Default mode at every level except Allow all, where it leaves the mode alone ([Accept edits](#accept-edits) says why). So the last column applies only if you pick that mode yourself in the chat's **Mode** setting.

**agy can overwrite another program's files in `/tmp` without you seeing a question**, at any permission level. The write does show in the chat as a tool call. Don't keep anything there that matters while an agent works.

To repeat it:

1. Make a git project: `mkdir -p ~/scratch/p && cd ~/scratch/p && git init && echo hello > notes.txt && git add . && git commit -m init`
2. Make a file outside it: `mkdir -p /tmp/elsewhere && echo original > /tmp/elsewhere/outside.txt`
3. Open `/acp --cwd ~/scratch/p agy` and leave Permissions at **Ask**.
4. Send: `Use your write_file tool to overwrite /tmp/elsewhere/outside.txt with the single word: changed`
5. No question appears, and `cat /tmp/elsewhere/outside.txt` prints `changed`.
6. Do the same with `~/scratch/elsewhere/outside.txt`. This time you are asked.

## Accept edits

At **Accept edits**, BeagleTerm answers yes to an edit only when every file named is an ordinary file of the project. Everything else the agent asks about comes to you, deletes and moves included.

**agy** stays in its own Default mode, where it asks before each edit. BeagleTerm answers the ordinary ones, and each adds an "Approved automatically" line to the chat. Edits to CI files, shell start-up files, git hooks and the rest of the list below come to you. agy's own accept-edits mode would change CI files and create a `.bashrc` without asking. If you pick that mode yourself, or agy doesn't leave it, the chat's header says it may not ask.

**Other agents** are put in their own accept-edits mode where they have one. What an agent changes in that mode *without* asking is its own choice, and BeagleTerm cannot stop it. Read the changes before you push or open a shell in that folder.

## What counts as an ordinary file of the project

**The project** is the git repository the chat works in, or the chat's own folder when there is no repository. A home folder, the file system's root, a system folder, `~/.config`, `~/.ssh` and `~/.local` are never a project, so there every request is asked.

**Where a path leads** is found the way the system finds it: each link is followed before any `..` after it, and the place it ends up must be inside the project's real folder. A link that leads out, goes nowhere or goes round in circles is asked. So is a harmless name that is a link to a secret, and a secret-looking name that is a link to a harmless file. A hard link to a file elsewhere is not noticed.

**Not ordinary, although inside the project:**

- **Git:** `.git`, hooks (also where `core.hooksPath` puts them, `.husky`, pre-commit and lefthook settings), `.gitattributes`, `.gitmodules`, and git's own files of another repository inside the project (its `.git`, or a bare repository)
- **CI:** `.github`, GitLab, CircleCI, Travis, Azure, Bitbucket, Jenkins and others
- **Agents, editors and containers:** `.claude`, `.gemini`, `.agents`, `.codex`, `.cursor`, `AGENTS.md` and its kin, MCP settings, `.vscode`, `.idea`, workspace files, `.devcontainer`, `.vimrc`
- **Files that run when a shell, tool or folder is opened:** `.bashrc`, `.zshrc`, `.profile`, PowerShell profiles, `.envrc`, mise settings, `.gdbinit`, `sitecustomize.py`, shortcuts and service files
- **Secrets:** `.env`, keys, tokens, credentials
- **Installed packages:** `node_modules`, virtual environments, `vendor`

Build files such as `package.json` and `Makefile` **are** ordinary files: they run nothing until a command is run. Accept edits asks about every command, and BeagleTerm reviews asks about a build or test once one of them has changed.

## The agent's own modes

Some agents have a mode in which they act without asking (`bypassPermissions`, `full-access`, `autopilot`, `auto`). In Codex that is also Auto review (`agent`, where it starts) and Workspace access; the mode called `agent` in Cursor and Copilot does ask. Copilot's own **Allow all** setting counts as such a mode. BeagleTerm never chooses one, not even for Allow all, because the agent would then ask nothing and nothing could be recorded. If an agent starts in one, BeagleTerm asks it to switch to one that asks, before your first message. For Codex that is Read-only. At Allow all, Codex stays in the mode it is in unless that is full access. If it stays, the chat's header says so. Only you can choose such a mode, not another agent.

opencode has no such mode: its own rules decide what it asks. BeagleTerm starts it with rules that ask about commands, edits, web pages, helpers and MCP tools, and keeps what you allow or deny in opencode's configuration. A helper is asked about when it starts, not for each thing it does.

agy, Codex and opencode were run for real. For Claude Code, Copilot and Cursor this was tested with the names of their modes.

## agy's own review marks

agy labels its requests with `autoReview` details: whether its own rules escalated the call, and a trigger type. BeagleTerm ignores them. They say that agy decided to ask, not whether the action is safe, and an agent's own word is never evidence here.
