---
name: beagleterm-secrets
description: Use API keys and tokens the user stored in BeagleTerm (Settings > Secrets) without ever seeing, asking for or printing them - bctl secret list, has and run (plus --askpass, a git credential helper, op start --secret, and the secret_list MCP tool / run_command secrets), which starts a script or command with the keys in its environment on the local machine or any WSL/SSH host they are allowed on. Use when a command needs a credential such as OPENAI_API_KEY, GITHUB_TOKEN or a database password, when an environment variable a script expects is missing, or before asking the user to paste a key.
---

# Secrets

The user enters a key once, in BeagleTerm's Settings > Secrets, and chooses where it is allowed:
this computer, every remote host, or named hosts. Each allowed host's session server holds it in
memory. You never need the value, and you must never ask the user to paste one into the chat or a
command line: send them to Settings > Secrets instead.

Instead of "please paste your OPENAI_API_KEY" or `export KEY=...` in a command line: `bctl
secret has OPENAI_API_KEY`, then `bctl secret run OPENAI_API_KEY -- <cmd>` (MCP: `secret_list`,
then `run_command` with `secrets`). If it is missing, post a kind-`action` notice asking the user to
add it in Settings > Secrets (beagleterm-notices).

## See what this host has

    bctl secret list                 # NAME, ALIASES, DELIVERY, EXPIRES - never a value
    bctl secret list --json
    bctl secret has OPENAI_API_KEY   # exit 0 held, 1 not (by secret name or any alias)

A secret is set as its own name and as each of its aliases (the same key under the names different
projects expect, e.g. ANTHROPIC_API_KEY and CLAUDE_API_KEY). If two held secrets would set the same
variable, `secret list` says so, that variable is set as neither, and `secret run` naming both
fails with an error that names them: tell the user to remove the alias from one in Settings > Secrets.

Delivery `auto` means the variable is already set in every terminal started after the key reached
this host, except one started as an agent: you do not have it in your environment, and the tile says
which were left out. `auto-agents` ones you have. Everything else needs `secret run`: an `on-request`
secret, an `auto` one for you, and any secret in a terminal opened before the key came.

## Run a command with them

    bctl secret run OPENAI_API_KEY -- python eval.py --model small
    bctl secret run GITHUB_TOKEN NPM_TOKEN -- npm publish
    bctl secret run -- ./deploy.sh                 # every secret this host holds
    bctl secret run DB_PASSWORD --allow-missing -- make test

Everything after `--` is the command, run in the foreground with your terminal; the exit status is
the command's. Name a secret by its name or by any alias; it is set under all of them. If a named one is not
held here, nothing runs and the exit status is 2: tell the user which one and that it must be added
or allowed for this host in Settings > Secrets.

The value goes from the session server straight into that process's environment. It never appears
in the command line, your shell, `ps`, or your transcript. There is deliberately no command that
prints one. Do not work around that: no `secret run -- env`, `printenv`, or `echo $KEY`. Terminal
output is masked anyway (`‹secret:NAME›`); a value under 8 characters is not.

## Programs that prompt for a password

    bctl secret run --askpass SUDO_PASSWORD -- sudo -A make install
    bctl secret run --askpass DEPLOY_KEY_PASSPHRASE -- ssh deploy@prod uptime
    bctl secret run --askpass GITHUB_TOKEN --askpass-user x-access-token -- git push

`--askpass` answers the command's ssh / `sudo -A` / git prompt with that secret instead of putting
it in the environment. For git over https, a credential helper is the lasting form:

    git config --global credential.https://github.com.helper '!bctl secret git-helper --secret GITHUB_TOKEN'

Without `--secret` it answers github.com with GITHUB_TOKEN or GH_TOKEN and gitlab.com with
GITLAB_TOKEN; for any other host it says nothing and git falls through to its prompt. Both refuse to
print to a terminal: never run them by hand.

## Moving a key into BeagleTerm (only when the user asks)

    direnv exec . bctl secret import B2_APPLICATION_KEY_ID B2_APPLICATION_KEY
    bctl secret set OPENAI_API_KEY --from-env OPENAI_API_KEY --description "evals"
    pass show deploy/token | bctl secret set DEPLOY_TOKEN
    bctl secret set ANTHROPIC_API_KEY --from-env ANTHROPIC_API_KEY --alias CLAUDE_API_KEY

`import` stores each variable of its environment under its own name; `set` takes `--alias VAR`
(repeatable; `--env VAR` is the old spelling) for the other names it should also be set as, and reads the value from
`--from-env`, a pipe, or a prompt that does not echo — never an argument, which it refuses. The user
must press Store in the BeagleTerm window, on their own computer too (exit 4 if they decline or do not
answer, exit 1 if no window is open). A key from a WSL/SSH host is then allowed on the user's computer
and that host; one from the user's own computer stays there unless `--hosts` says otherwise.
Exit 3 means it is already stored: pass `--replace` only if the user said to overwrite it. Never
pipe a value from a command whose output you can see, and never add a key the user did not ask for.

## Backups (the user's, not yours)

`bctl secret delivery on-request NAME...` stops new terminals from getting those secrets by
themselves (`auto` puts them back, `auto-agents` for agents too); the value stays, and the user approves once in the window for all
of them. Run it only when the user asked for the change.

`bctl secret backup-status` says whether the vault has a recovery key and when the last good
backup was written. It exits 2 when backups are failing or overdue, or when there is no
recovery key, and 0 when only the backup folder is missing. If the user asks why, report
what it prints. Recovery keys, restores (`bctl secret restore`) and the after-backup hook
(`bctl secret backup-hook`) are the user's acts:
- never type a recovery key;
- never set a hook unless asked (the user then approves the command in the window; exit 4 if not);
- never restore over their secrets.

## Commands that outlive you, and MCP

    bctl op start --secret OPENAI_API_KEY -- python long_eval.py

MCP: `secret_list` says what is held; `run_command` takes `secrets: ["OPENAI_API_KEY"]`. The host's
session server resolves the names itself, so the value never passes through you.

## Where it works

`secret run` uses the secrets of the host it runs on, so run it where the command runs: in a WSL or
SSH terminal it uses that host's leases. `bctl secret list --host ssh://user@host` checks
another host (`--host` is refused for `run`). A remote host's lease expires within about 12 hours
and is renewed while the BeagleTerm window is connected to it.

In the PowerShell command bar, programs get the secrets set to automatic delivery; hand any other to
one command with `KEY=$secret:KEY cmd`. `/claude` chats do not receive secrets; use a terminal, or
`bctl secret run` from one.
