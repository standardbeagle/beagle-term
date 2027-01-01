# Backing up your secrets: recovery key, backups, restore

BeagleTerm's secrets vault (Settings › Secrets) protects its key with your operating system: your
Windows account, your macOS keychain or your Linux keyring. That protection also ties the vault to that
computer: if you lose it or reinstall the OS, every secret goes with it.

On Linux without a session bus and `secret-tool`, the vault key is a file beside the vault that only your
user can read. Settings says which protection is in use.

Backups close that gap with two parts you keep apart:

- A **recovery key**: 256 random bits that you store in your password manager.
- An **encrypted backup file**: written to a folder you choose (OneDrive, Dropbox, a NAS) ten seconds
  after the last change, and at least once a day, while the session server runs.

With both, you can restore on any computer. Neither one alone opens a secret. The design and threat model
are in [`docs/design/secrets/SPEC.md`](../design/secrets/SPEC.md) §4.4 and §4.5.

## Set it up (once)

1. **Set up the recovery key.** Open Settings › Secrets and go to *Recovery and backups*. Press
   **Set up recovery key**.
   - The key appears once, as eight groups of seven characters.
   - Press **Copy**, or **Download as LastPass import CSV**. The CSV is one secure note; import it with
     LastPass › Advanced options › Import. It is made in the window and saved as a download, in plain
     text. Delete the CSV after you import it.
   - Type the key's last group and press **I saved it**. BeagleTerm keeps only an encrypted copy of
     the vault key under the recovery key, never the recovery key itself.
2. **Choose a folder.** Under *Backup folder*, press **Browse…** (or type the full path) and then
   **Save**.
   - The first backup is written at once. The status line says when the last good backup was written.
   - The folder is never created for you. If it goes away (an unmounted drive, OneDrive signed out),
     backups fail with a warning instead of quietly filling a local folder.
3. *(Optional)* **After each backup, run.** Enter a command that copies the backup somewhere else. See
   [the backup hook](#the-backup-hook) below.

From the command line:

```sh
bctl secret backup-status        # recovery key, folder, last good backup, any failure (exit 2 if failing, stale or without a recovery key)
```

### What gets written

- **The file name:** `beagleterm-secrets-<instance>-<machine>-<yyyyMMdd-HHmmss>Z.btbackup`.
- **What is in it:** a JSON header (the instance, the machine, the time, the number of secrets, and
  the vault key wrapped by your recovery key) and one encrypted payload. Without the recovery key,
  the file does not show even the names of your secrets.
- **How it is written:** each backup is written to a `.tmp` file, read back and decrypted to check it,
  and only then renamed into place.
- **What is kept:** the newest 10, plus the newest from each of the last 8 weeks. Retention only
  touches this instance's and this machine's files, so two computers, or the installed app and a dev
  build, can share a folder.
- **When it fails:** every failure shows as a warning in Settings. The first of a run of failures also puts a
  notice in the Inbox, which the next good backup clears.

### Making a new recovery key

**Make a new recovery key…** replaces the key for every backup written after that. Backups already in
the folder still need the **old** key until retention removes them, which takes about eight weeks
of successful backups. Keep both keys until then. Each key has a short id (`Key 1A2B-3C4D`) that Settings shows, and a
restore names the id it needs.

## Restore

On the new computer, open Settings › Secrets and go to **Restore from backup…**. The empty Secrets
page also offers it.

1. Pick the `.btbackup` file and enter the recovery key. Case and dashes do not matter, and a typo is
   caught before anything is opened.
2. **Open backup** lists every secret in the file:
   - *new*: it is not on this computer yet.
   - *already here, identical*: nothing to do.
   - *differs from this computer's*: you choose which copy to keep, the backup's or this computer's. The newer one is
     selected for you, but nothing is overwritten until you press **Restore N secrets**.
3. Restored secrets are re-encrypted under this computer's own protection. If this computer had no
   recovery key, it adopts the one you typed, so its backups open with the key you already keep. A computer with a recovery key
   of its own keeps that one.

A restore never deletes a secret that the backup does not have.

From the command line:

```sh
bctl secret restore ~/OneDrive/Backups/beagleterm-secrets-default-PC-20261211-090000Z.btbackup
# asks for the recovery key without echo, then which copy to keep for each secret that differs;
# without a terminal, pass --keep newer|local|backup
```

From a BeagleTerm terminal the command then waits until you press **Restore** in the BeagleTerm window,
which shows each secret it would add or replace.

On a WSL or SSH host, `bctl secret restore` decrypts the backup on that host. It then asks the
BeagleTerm window to approve storing the secrets, exactly as `secret set` does. Those secrets are
allowed on this computer and that host, and you can widen that in Settings. Only do this on a host you
trust, because you type the recovery key there.

## The backup hook

The hook is a command that runs after every backup that was written **and verified**: never for a
failed one, and one run at a time. Backups that land while it runs become one more run with the newest
file.

Set it in Settings › Secrets › *After each backup, run*, or:

```sh
bctl secret backup-hook set ~/bin/upload-backup.sh --secret B2_APPLICATION_KEY_ID --secret B2_APPLICATION_KEY --timeout 5m
bctl secret backup-hook show | test | log | clear
```

You can only set it on the computer that runs BeagleTerm, because it runs commands as you there. A
WSL or SSH host's `bctl` is refused. From a terminal, `backup-hook set` waits until you press **Set the
command** in the BeagleTerm window, which shows the whole command and the secrets it gets.

**What it gets:** environment variables, and nothing on the command line.

| Variable | Value |
| --- | --- |
| `BEAGLE_BACKUP_FILE` | the backup's absolute path |
| `BEAGLE_BACKUP_DIR` | the backup folder (also the working directory) |
| `BEAGLE_BACKUP_SHA256` | lowercase hex SHA-256 of the file |
| `BEAGLE_BACKUP_CREATED_AT` | `2026-12-11T09:00:00Z` |
| `BEAGLE_BACKUP_INSTANCE` | `default`, `dev`, … |
| `BEAGLE_BACKUP_MACHINE` | the computer's name |
| `BEAGLE_BACKUP_FORMAT_VERSION` | `1` |
| `BEAGLE_BACKUP_REASON` | `change`, `daily`, `manual` or `test` |

The file is the **encrypted** backup. The hook never gets the vault key or the recovery key, and no
secret except the ones you name for it. That is what makes it safe to copy to a cloud bucket.

**Credentials for the upload.** Name the secrets the hook needs (`--secret NAME`, or the *Secrets it
may use* field). Each is set in the hook's environment under its name and its aliases. No other
secret is ever set. A named secret must be allowed on *This computer*; if it is missing, the hook
does not start, and Settings says which one.

> **Keep those cloud keys outside the vault too.** They live in the vault, but on a new computer you
> need them to download the backup before the vault exists. Store them in your password manager next
> to the recovery key.

**How it runs.**

- The shell is `pwsh -NoProfile -NonInteractive -Command <command>` on Windows (or `powershell.exe`
  if pwsh is not installed) and `/bin/sh -c <command>` elsewhere.
- The working directory is the backup folder.
- It is killed after the timeout: 5 minutes by default, between 10 seconds and 1 hour.
- Its output goes to `secrets-backup-hook.log` beside the session server's log, with every secret
  value replaced by `‹secret:NAME›`. The log rotates at 1 MB. **View log** in Settings shows the end
  of it.
- Exit 0 is success. Anything else, a timeout included, shows in Settings ("Last upload failed 2
  hours ago: exit 1"). The first failure of a run, and every failed test, is also an Inbox notice.

**Test hook** (or `bctl secret backup-hook test`) runs it now against the newest backup, with
`BEAGLE_BACKUP_REASON=test`.

### Example: upload to Backblaze B2 and DigitalOcean Spaces

> **This is an example, not part of BeagleTerm.** Read it, adapt the bucket names and test it with
> **Test hook** before you rely on it.

It uploads under a dated key and checks the uploaded copy's SHA-256 against `BEAGLE_BACKUP_SHA256`.
It uses the `b2` CLI for B2, and `aws s3` with `--endpoint-url` for Spaces, which is S3-compatible.
The secrets it lists are `B2_APPLICATION_KEY_ID`, `B2_APPLICATION_KEY`, `DO_SPACES_KEY` and
`DO_SPACES_SECRET`.

```sh
#!/bin/sh
# upload-backup.sh: EXAMPLE ONLY. Copies the encrypted BeagleTerm secrets backup to B2 and DO Spaces.
set -eu

: "${BEAGLE_BACKUP_FILE:?run by BeagleTerm after a backup}"
day=$(printf '%s' "$BEAGLE_BACKUP_CREATED_AT" | cut -c1-10)          # 2026-12-11
key="beagleterm/$BEAGLE_BACKUP_MACHINE/$day/$(basename "$BEAGLE_BACKUP_FILE")"

# Backblaze B2 (b2 CLI v4; reads B2_APPLICATION_KEY_ID / B2_APPLICATION_KEY from the environment).
b2 file upload --sha1 "$(sha1sum "$BEAGLE_BACKUP_FILE" | cut -d' ' -f1)" \
  --info sha256="$BEAGLE_BACKUP_SHA256" my-backups-bucket "$BEAGLE_BACKUP_FILE" "$key" >/dev/null
b2 file download "b2://my-backups-bucket/$key" ./.verify-b2
echo "$BEAGLE_BACKUP_SHA256  ./.verify-b2" | sha256sum -c - && rm -f ./.verify-b2

# DigitalOcean Spaces (S3 API).
export AWS_ACCESS_KEY_ID="$DO_SPACES_KEY" AWS_SECRET_ACCESS_KEY="$DO_SPACES_SECRET"
endpoint=https://nyc3.digitaloceanspaces.com
aws s3 cp --endpoint-url "$endpoint" --metadata sha256="$BEAGLE_BACKUP_SHA256" "$BEAGLE_BACKUP_FILE" "s3://my-spaces-bucket/$key"
aws s3 cp --endpoint-url "$endpoint" "s3://my-spaces-bucket/$key" ./.verify-do
echo "$BEAGLE_BACKUP_SHA256  ./.verify-do" | sha256sum -c - && rm -f ./.verify-do

echo "uploaded $key to B2 and Spaces ($BEAGLE_BACKUP_REASON)"
```

With [rclone](https://rclone.org) the same idea is two lines per remote. Configure the remotes so
that rclone reads their keys from the environment (for example `RCLONE_CONFIG_B2_ACCOUNT` /
`RCLONE_CONFIG_B2_KEY`, and list those as the hook's secrets):

```sh
rclone copyto "$BEAGLE_BACKUP_FILE" "b2:my-backups-bucket/$key"
rclone hashsum sha256 "b2:my-backups-bucket/$key" | grep -q "^$BEAGLE_BACKUP_SHA256 " || { echo "B2 checksum mismatch" >&2; exit 1; }
```

On Windows, the hook runs under pwsh. Put the script in a `.ps1` and set the hook to
`& "$HOME\bin\upload-backup.ps1"`. Inside it, read the same variables as `$env:BEAGLE_BACKUP_FILE`
and so on, and compare `(Get-FileHash -Algorithm SHA256 $file).Hash.ToLower()` with
`$env:BEAGLE_BACKUP_SHA256`.
