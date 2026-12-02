# Agent templates

A template is a named agent role: the command that starts an agent, plus the role (system prompt)
it plays. Save it once, then start a specialist with one name and a task:

```sh
beaglectl templates
beaglectl op start --template reviewer --name review "Review src/x.rs only. Read-only."
beaglectl term split --template reviewer "Review src/x.rs only."    # in a pane beside this terminal
```

From an agent, use the MCP tools: `templates_list`, then `run_command` or `terminal_split` with
`template` and `task`.

BeagleTerm does not install any templates. The two below are examples to copy.

## Where templates live

One file per template, `<name>.kdl`, in the `templates` folder of the host's data root:

- `~/.config/beagleterm/templates/` by default (on Windows that is `%USERPROFILE%\.config\beagleterm\templates`)
- `<data>/templates/` if you moved the data root (`data = …` in `paths.conf` or `BEAGLE_DATA_DIR`)

All instances on a host share this folder: the installed app, a dev build and an E2E run start the
same `reviewer`. `BeagleTerm.SessionServer --paths` prints where it is.

**Templates belong to the host that runs the agent.** A WSL distro or SSH host reads its own
`~/.config/beagleterm/templates/`. A template you save on Windows is not used for an agent started
on WSL. Pass `--host wsl://…` to `beaglectl templates` or `op start` to choose the host.

Files are read again every time a template is used, so an edit applies to the next start.

## Example: a read-only reviewer for Claude Code

`reviewer.kdl`:

```kdl
description "Read-only code review. Give it file paths and the scope."
command "claude" "--permission-mode" "plan" "--append-system-prompt" "{role}" "{task}"
role "You are a focused review agent. Read the code before giving findings.
Do not edit files or start other agents.
Report bugs with file paths, line numbers and a short reason, most serious first.
When a parent assigned the review, send your findings back with beaglectl msg."
name-prefix "review"
```

## Example: a read-only reviewer for Codex

`codex-reviewer.kdl`:

```kdl
description "Read-only review with Codex in a read-only sandbox."
command "codex" "--sandbox" "read-only" "{task}"
role "You are a focused review agent. Do not modify files.
List concrete bugs with file:line and why they matter."
name-prefix "codex-review"
```

This command has no `{role}`, so the role is put in front of the task, with a blank line between
them. Use this for agents that take no separate system prompt.

## File format

The file uses [KDL](https://kdl.dev) nodes, one per line, with each value in double quotes. `//`
starts a comment. A string can run over several lines. `\n`, `\t`, `\"` and `\\` are escapes.

| Node | Required | Meaning |
| --- | --- | --- |
| `command "prog" "arg" …` | yes | The program and its arguments, each quoted. This is argv, not a shell line. |
| `description "…"` | no | One line for `beaglectl templates`. |
| `role "…"` | no | The role or system prompt. |
| `cwd "…"` | no | Working directory: an absolute path or `~/…`. `--cwd` on the command line wins. |
| `env "NAME" "value"` | no | An environment variable. Repeat the node for more. Names starting with `BEAGLE_` are refused. |
| `name-prefix "…"` | no | The terminal's name is `<prefix>-<n>` unless `--name` is given. The default prefix is the template's name. |

- The template's name is its file name without `.kdl`. Allowed characters are letters, digits,
  `.`, `_` and `-`, up to 64 characters. A `name` node inside the file is ignored.
- Unknown nodes are ignored, so a file written for a newer BeagleTerm still loads on an older one.

## How the role and the task reach the program

`{task}` and `{role}` may appear in any `command` argument except the program itself.

- Each placeholder is replaced inside its argument, so `"--prompt={task}"` works.
- The task always lands in **one** argument, exactly as written. Spaces, quotes, `$(…)`, backticks
  and newlines are passed through. Nothing runs through a shell, and text inserted for one
  placeholder is never scanned for another.
- An argument that is just `{task}` (or `{role}`) is left out when the value is empty. The agent
  then starts with no prompt instead of an empty one.
- If no argument contains `{role}`, the role goes in front of the task, with a blank line between.
- If no argument contains `{task}`, the task is added as the last argument.

How common agents take an initial prompt:

| Agent | Initial prompt | System prompt |
| --- | --- | --- |
| `claude` | positional `"{task}"` | `--append-system-prompt "{role}"` |
| `codex` | positional `"{task}"` | none: leave `{role}` out so the role goes in front of the task |
| `opencode` | `--prompt "{task}"` | none: same as codex |

Check your agent's `--help`, because these flags change between versions.

## Limits and errors

- File: at most 64 KB, UTF-8. Role: at most 8,192 characters. Task: at most 16,384 characters.
  At most 64 `command` arguments of 4,096 characters each, and 32 `env` entries.
- A listing reads at most 100 templates. The rest are reported, not read.
- A bad file does not stop the listing. `beaglectl templates` prints each one on stderr with the
  reason, for example `template broken.kdl not usable: 'command' is required …`. The MCP and JSON
  output put these under `problems`.
- An unknown name fails with `No template named 'x' on this host`.
- A started terminal is tagged `template:<name>`, so
  `beaglectl events watch --select tag:template:reviewer` follows every reviewer.

## Wire reference

These calls are for the daemon of the host that runs the agent:

- `template.list` returns `{directory, templates: [{name, description, command, role, roleChars,
  cwd, env, namePrefix}], problems: [{name, file, reason}]}`. The role is cut to 500 characters
  here, and `env` gives names only.
- `process.spawn {sessionManagerId, template, task?, title?, cwd?, …}` takes `template` in place
  of `command`/`args`. Sending both is an error. The reply includes `template`.
- `pane.split {target, template, task?, title?, cwd?, dir?}` takes `template` in place of `argv`.

Refusals are JSON-RPC errors whose `data.reason` is `template-not-found`, `template-invalid`,
`template-and-command`, `bad-task`, `bad-template` or `bad-cwd`.
