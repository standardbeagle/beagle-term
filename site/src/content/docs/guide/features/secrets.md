---
title: Secrets, with backup and restore
description: Store API keys in BeagleTerm's vault, deliver them to new terminals or individual commands, back them up encrypted, and restore them on another computer.
---

API keys in `.env` files, shell profiles, or shell history sit in plain text. BeagleTerm encrypts secret values in one vault, while names, descriptions, and hosts aren't encrypted. On Linux without a keyring, anyone who can read your files can open [the vault](#what-protects-the-vault). By default, every new terminal gets a stored key, though terminals of [coding agents](../../features/coding-agents/) don't. You can also limit a key to individual commands.

## Add a secret

Open **Settings** (`Ctrl+,` or the top-left `≡` menu) and go to **Secrets** > **+ Add secret** to store `WEATHER_API_KEY`.

- **Name** sets the variable name, such as `WEATHER_API_KEY`. You can't change it later.
- **Value** stays hidden while you type unless you click **Show**.
- An alias is another variable name that gets the same value, and **Aliases** is optional.
- **Description** is an optional note.

Choose **Delivery**:

| Option | What it does |
| --- | --- |
| **Every new terminal** (default) | New terminals get the variable, while open terminals and coding-agent terminals don't. |
| **Every new terminal, agents too** | Every new terminal gets the variable, including coding-agent terminals. |
| **Only when asked** | Only commands you run with the secret get the variable. This choice decides when a command gets the key, and BeagleTerm doesn't ask you each time. |

Under **Allowed on**, **This computer** is checked. You can also pick hosts BeagleTerm lists, **Another host**, or **Every remote host**. With **Every remote host**, BeagleTerm asks once per host whether that host may have your secrets.

Click **Add secret**. **Settings** never shows the value again, and there is no reveal or copy button. Use **Replace value** to change it.

## Use a secret

![Adding a weather key in BeagleTerm Secrets as Only when asked, running a script with bctl, and showing its name when printed](film:secrets)

[`bctl`](../../reference/bctl/) is BeagleTerm's command-line tool, and every BeagleTerm terminal has it.

Without a script, check on Linux, macOS, or WSL that `WEATHER_API_KEY` arrives without printing it:

```bash
bctl secret run WEATHER_API_KEY -- sh -c 'test -n "$WEATHER_API_KEY" && echo it is there'
```

`bctl secret run` puts the value in the command's environment, so it stays off the command line and out of shell history.

With **Only when asked**, run a script that reads `WEATHER_API_KEY`, like `forecast.mjs`, through `bctl secret run`:

```bash
bctl secret run WEATHER_API_KEY -- node forecast.mjs
```

With **Every new terminal**, open a new terminal and run `node forecast.mjs` directly:

```bash
node forecast.mjs
```

You can also run:

- `bctl secret list` prints secret names and delivery settings, and never prints values.
- With `bctl secret run --askpass NAME -- git push`, the secret answers when `git` asks for a password, and `--askpass` also works for `ssh` and `sudo`.

## What BeagleTerm doesn't do for you

- Any command, terminal, or coding agent given a secret gets the real value to use, store, or send. Run only what you trust, and allow secrets only on trusted hosts.
- BeagleTerm tries to catch a secret printed by accident in a BeagleTerm terminal and show its name instead, such as `‹secret:WEATHER_API_KEY›`, but you shouldn't rely on it. Masking only looks for values of 8 or more characters, and changed forms like base64 aren't recognized.
- **Delete** removes a secret for good. Running programs keep the value until they exit, and earlier backups still contain it.

## On WSL and SSH hosts

A **session server** is the background program that keeps your terminals running. When a WSL or SSH host runs a session server and is under **Allowed on**, the same `bctl` commands work on that host; see [Remoting](../../features/remoting/). BeagleTerm lends values for 12 hours, renews them while your window stays connected, and doesn't write them to disk on that host.

## Set up once so backups run on their own

![Backing up two BeagleTerm secrets with a recovery key, then using Open backup and Restore 2 secrets on an empty vault](film:secrets-restore)

Setup takes about a minute. You need both the encrypted backup file and your recovery key; without the key, you can't open the file. If you later use **Make a new recovery key…**, backups written before that still need the old key, so keep it if you might restore from them.

1. Open **Settings** > **Secrets** > **Recovery and backups** and click **Set up recovery key**. BeagleTerm shows eight groups of seven characters once and doesn't keep that key.
2. Click **Copy** for your password manager. If you use **Download as LastPass import CSV**, delete that plain-text file after importing.
3. Type the last group and click **I saved it**.
4. Under **Backup folder**, enter an existing folder's full path or click **Browse…**. Click **Save** to write the first backup.

BeagleTerm backs up 10 seconds after a change and at least daily while the session server runs. **After each backup, run** runs your own command, such as an upload; see [Secrets backup](../../../docs/features/secrets-backup/) in the developer docs.

## Restore on a new computer

Restore your vault in **Settings**:

1. Open **Settings** > **Secrets** and click **Restore from backup** (or **Restore from backup…** if secrets exist).
2. Pick **Backup file**, enter **Recovery key**, and click **Open backup**.
3. BeagleTerm shows the backup's computer and time, and marks each secret **new**, **already here, identical**, or **differs from this computer's**. When a secret differs, you pick which to keep, with the newer selected.
4. Click the restore button, such as **Restore 2 secrets**.

Nothing on the new computer is deleted. The new computer keeps the backup's recovery key unless it already has its own. Pick a backup folder again.

## What protects the vault

| OS | What protects the vault |
| --- | --- |
| **Windows** | Your Windows account |
| **macOS** (preview) | The login keychain |
| **Linux** | A keyring is used when the desktop has one and `secret-tool` is installed. Otherwise, the key is a file only your account can read, so anyone who can read your files can open the vault. |

**Settings** > **Secrets** shows which option your computer uses.

## When something doesn't work

- If a variable is empty, a few things can cause it. If the terminal was open before you added the secret, open a new terminal; if it belongs to a coding agent, use **Every new terminal, agents too** or `bctl secret run`. A secret set to **Only when asked** or not allowed on this host under **Allowed on** also leaves the variable empty, and a new terminal won't help there: use `bctl secret run` for **Only when asked**, or allow the host under **Allowed on** in **Settings** > **Secrets**.
- When `bctl secret run` exits with `2` and says `not held on this host`, the secret isn't stored or isn't allowed on this host under **Allowed on**, and nothing runs. Otherwise, it returns your command's exit code.
- `bctl secret backup-status` shows when the last good backup was written. It exits `2` when backups are failing, overdue, or missing a recovery key.
