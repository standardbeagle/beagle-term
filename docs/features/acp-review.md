# BeagleTerm reviews

**BeagleTerm reviews** is a permission level for `/acp` chats, between Accept edits and Allow all. Each time the agent asks for permission, BeagleTerm checks the request on the computer the agent runs on. Clearly safe requests are allowed. Everything else is put to you with the reason. Nothing is refused without you seeing it.

It is rules only: no model, no network, no cost.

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

- **Always allow in this project**, on a question.
- **Always ask about this**, on something BeagleTerm just allowed.

Each covers exactly that command in that folder, or exactly those files. They are listed and can be removed in **Settings › Shell › Remembered review answers**. A command BeagleTerm could not read completely cannot be remembered.

Only you can turn this level on, in the window or on a paired phone with Full terminal. An agent cannot.

## What agy does without asking

Measured with agy 1.5.30 on Linux on 2026-12-14, in a git project under a home folder that agy trusts:

| Action | Default | Accept edits |
|---|---|---|
| Read a project file | does it | does it |
| Edit or create a project file | asks | does it |
| Read or write elsewhere under your home folder | asks | asks |
| **Read or write anything in `/tmp`** | **does it** | **does it** |
| Run a command | asks | asks |

**So agy can overwrite another program's files in `/tmp` without you seeing a question**, at any permission level. The write does show in the chat as a tool call. Don't keep anything there that matters while an agent works.

To repeat it:

1. Make a git project: `mkdir -p ~/scratch/p && cd ~/scratch/p && git init && echo hello > notes.txt && git add . && git commit -m init`
2. Make a file outside it: `mkdir -p /tmp/elsewhere && echo original > /tmp/elsewhere/outside.txt`
3. Open `/acp --cwd ~/scratch/p agy` and leave Permissions at **Ask**.
4. Send: `Use your write_file tool to overwrite /tmp/elsewhere/outside.txt with the single word: changed`
5. No question appears, and `cat /tmp/elsewhere/outside.txt` prints `changed`.
6. Do the same with `~/scratch/elsewhere/outside.txt`. This time you are asked.

## Accept edits

At **Accept edits**, BeagleTerm answers yes only for ordinary files of the project. A file outside it, a file that may hold secrets, one that steers git, an editor or an agent, a delete and a move are all asked. In a home or system folder there is no project, so every edit the agent asks about is asked.

## agy's own review marks

agy labels its requests with `autoReview` details: whether its own rules escalated the call, and a trigger type. BeagleTerm ignores them. They say that agy decided to ask, not whether the action is safe, and an agent's own word is never evidence here.
