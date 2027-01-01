# Claude's commands run without asking, except a blocklist

Claude Code stops and asks before it runs many Bash commands, and nobody may be looking at that terminal for hours. With command approval on,
the session server of the host answers for you: a command runs, unless it is on the blocklist.

It is a switch of each host, in **Settings > General > Claude's commands**, and it is **off** until you turn it on. It is for every project you open
in a BeagleTerm terminal on that host. No project's and no person's Claude settings are changed.

**It guards against ordinary mistakes. It is no sandbox.** A script, a Makefile or a line of Python can do everything the blocklist names, and
nothing here sees it.

## What happens to a command

| The command | |
|---|---|
| has nothing on the blocklist in it | It runs. You are not asked, and the terminal does not show as waiting for you. |
| has something on the blocklist | Claude asks you, as it does without this. |
| has something on the blocklist that there is a safer way for | It is refused, and Claude is told the safer way. This wins over asking. |
| can't be read for certain | Claude asks you. So it is with a program whose name is in a variable, `eval "$line"`, an open quote, or a shell that runs what another program writes (`cat setup.sh \| bash`). |

The command is taken apart first, and each part is looked at by itself: both sides of `&&`, `;` and `|`, what is in `$(...)`, loops and functions,
what `env`, `timeout`, `xargs`, `find -exec`, `npx` and `docker exec` run, what is handed to `bash -c`, and what `ssh host '...'` runs there.
A program that runs others in a way BeagleTerm does not know is looked at only for itself. Text that
only mentions a command, in a search or a message, is not one.

Claude Code asks BeagleTerm only when it is about to ask you. What your Claude settings allow never gets here, and what they **deny** stays denied.
What they say to **ask** about is answered here too, so put such a command on the blocklist if you want to go on being asked.

## The blocklist

Always on it:

| | |
|---|---|
| A download run as a program: `curl … \| sh`, `bash -c "$(wget …)"` | Refused: download it to a file, read the file, then run that file. |
| `git push --force`, `-f`, `+branch` | Refused: use `--force-with-lease`. |
| `git push --force-with-lease`, `--mirror` | You are asked. |
| `git reset --hard`, `clean -f`, `filter-branch`, `filter-repo`, `reflog expire`, `gc --prune` | You are asked. |
| `rm -r`, `find -delete` | You are asked. |
| `sudo`, `su`, `doas`, `pkexec` | You are asked. |
| Publishing: `npm publish`, `cargo publish`, `twine upload`, `docker push`, `gh release create` and their like, without `--dry-run` | You are asked. |
| `shutdown`, `reboot`, `poweroff`, `halt` | You are asked. |
| `systemctl`, `service`, `launchctl`, when they change something | You are asked. |

`git commit --amend` and `git rebase` are not on it: what was there before can be got back, and a branch that others have needs a forced push.

Your own entries go in the field under the switch, one on each line:

```
terraform destroy
git push origin main => Open a pull request instead
```

An entry covers a command of that program (its first word) that has the other words in that order, whatever is in between: `terraform destroy`
covers `terraform -chdir=live destroy -auto-approve`. `*` stands for any text in a word. What follows `=>` is what Claude is told instead of you being
asked.

## Who decides, and who can change it

The session server decides; `bctl activity hook permission-request`, which the BeagleTerm plugin runs, passes the command on and Claude the
answer (`commandPolicy.judge`). When the server does not answer, or is too old, Claude asks you. The command is not stored or logged.

Only a BeagleTerm window on your computer can change the switch or the entries (`commandPolicy.set`). An agent, a program in a terminal and a phone
can't. They are in `command-policy.kdl` in the server's data folder ([live settings](../design/live-settings.md)) and count from the next command.
With a mistake in the file nothing of it counts; the values from before stay, and the settings page says so. This keeps an agent from changing it by
way of BeagleTerm. It does not keep a program that runs as you from writing the file, or from speaking to the server as if it were a window.

## Where it does not reach

- **Other tools of Claude**, such as PowerShell, file edits and MCP tools. Only Bash.
- **Other agents**: Codex, agy, Copilot, opencode.
- **`/acp` chats.** They have a [permission level](../domain-dictionary.md) of their own, chosen in the chat.
- **Plan mode, and a command that asks to leave Claude's sandbox.** There the question is about more than the command, so Claude asks you.
- **Auto mode.** There a classifier refuses a command instead of asking, so there is no question to answer.
- **Claude outside a BeagleTerm terminal**, or without the BeagleTerm plugin.
- **A permission hook of your own.** Claude Code runs all of them; what it does when one allows and another refuses is up to it.

It does answer in `/claude` chats and for `claude -p` started in a BeagleTerm terminal, where a command that needs leave is otherwise refused.
