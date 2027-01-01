# Secrets — enter a key once, use it on every host you connect to

Status: a design from 2026-11-25, built in phases. §10 says what is built; the sections above it describe
the whole design, unbuilt parts included.

## 1. The problem

A developer keeps a handful of credentials — an `OPENAI_API_KEY`, a `GITHUB_TOKEN`, a cloud
access key, a registry password — and works across this PC, two WSL distros and four SSH hosts.
Today each host needs its own copy: pasted into a `~/.bashrc`, a `.env` file, a shell history, a
`~/.config/<tool>` file. Every copy is plaintext at rest on a machine the user may not fully
control, every rotation is N edits, and nobody knows which hosts still hold the old key.

BeagleTerm already sits on the one path every one of those sessions goes through: the GUI is on
the user's own machine and every remote terminal is reached through a session server it deployed
and talks to over an authenticated channel (SSH, or the WSL relay). That makes it the natural
place to keep the key and hand it to the session that needs it, when it needs it.

**Goal:** a secret is typed once, on the user's own machine, into a BeagleTerm dialog. From then
on any terminal, command or agent that is allowed to use it gets it — locally, in WSL, over SSH —
without the value ever being written to disk anywhere except the user's own encrypted vault.

## 2. Non-goals

- **Not a password manager.** No browser autofill, no sharing between people, no team vault.
  A backend for an existing manager (1Password, Bitwarden, the OS store) is phase 3, §10.
- **Not protection from a compromised host.** A process running as the user, or root, on a host
  the secret was given to can read it (`/proc/<pid>/environ`, ptrace, a core dump). The spec limits
  WHICH hosts get a secret and for HOW LONG; it cannot make a host that has it unable to read it.
  The UI must say this in plain words where a secret is first allowed on a host (§6.2).
- **No revoking a value from a running process.** An environment variable cannot be withdrawn
  from a process that already has it. Revoke stops future deliveries and wipes caches (§5.5).

## 3. Threat model

The security section of AGENTS.md applies unchanged: the daemon runs with the connecting user's
uid and an authenticated client is the threat model. On top of that:

| Asset | Where it may exist | Where it must never exist |
| --- | --- | --- |
| Secret value at rest | The vault file on the GUI machine, encrypted (§4.2) | Any other disk: remote hosts, `sessions.db`, transcripts, history, env tickets, logs, crash dumps we write |
| Secret value in memory | The local daemon's vault (decrypted on demand); a remote daemon's lease cache (§5.2); the environment of a process it was granted to | The webview after entry; the GUI backend beyond the hop that carries it in |
| Secret value in transit | GUI → local daemon socket (owner-only); local daemon → remote daemon over the existing bridge (SSH channel / WSL relay) | Any message the frontend receives; any broadcast |

The channels below already exist, already carry user data, and are the realistic leaks. Each one
needs a specific answer, not a general "be careful":

1. **Transcripts and screens.** `TranscriptStore` writes console timelines, agent transcripts and
   pipe rings to disk; `PtyScreen` keeps scrollback. A user who runs `echo $OPENAI_API_KEY` or a
   tool that prints its config puts the value there. → Output redaction (§7.1).
2. **Command history.** PSReadLine history, the console timeline behind `sm.getHistory`, and
   bash history on the remote. A value typed on a command line is recorded. → Never ask the user
   to type a value into a command; the reference form (`$secret:NAME`, §5.3) is what gets typed.
3. **Env tickets.** `SessionEnvironmentTickets` hands a session's environment to a native command
   through a JSON file (Windows) or a self-deleting `sh` script (Unix) — the VALUES, on disk, for
   up to an hour if unconsumed. A secret must not ride that path (§5.3).
4. **Logs.** `ServerLog`, the GUI debug log (`BEAGLE_PHOTINO_LOG_VERBOSITY` logs every web message
   when on), the frontend console. → The secret messages are named and their payloads are never
   logged by any layer (§8).
5. **Errors.** `RpcErrorScrub` / `ErrorSanitizer` already allowlist public errors; a secret RPC's
   own errors must carry names, never values.
6. **Persisted layout.** `desktop_attachments.payload_json` (editor drafts), the recorded command
   line a restart re-spawns. → The reference form keeps values out of both by construction.
7. **Agents.** An agent in a terminal that was granted a secret can read it like any process.
   That is a grant decision, and the grant UI names agents explicitly (§6.2).

## 4. Where the secrets live

### 4.1 Owner: the local session server

This is a deliberate refinement of the tmux model, not an exception to it. The session server is
still the source of truth — but **the local one**, the daemon on the user's own machine. A remote
daemon is the source of truth for that host's sessions; it is not trusted to keep the user's keys,
and it never stores one.

Why the local daemon and not the GUI: the vault must outlive the GUI, and the local daemon is what
outlives it. Why not each remote daemon: that is the N-copies problem this exists to remove.

**The carrier is the GUI backend (as built).** The bridges to remote daemons (`WorkspaceConnection`,
`WslConnection`) live in the GUI backend, not in the local daemon, so a lease travels
local daemon → GUI backend (`App/Secrets/SecretBroker`) → remote daemon. The broker decides nothing:
it asks the vault `secret.leasesFor {connectionKey}` (policy applied there) and forwards the answer
as `secret.lease`. The consequence: while the GUI is gone nothing is renewed, and a remote host
lives on what it holds until the lease expires. That is the intended "ownership is not lifetime"
behaviour, and it means an on-request fetch at minute 40 of a GUI-less job (§5.3) waits for phase 2.

**Same-uid is inside the boundary.** The local daemon's socket is owner-only, which is the whole
of its authentication: a program running as the user that shows no process token is not told apart
from the window's backend. That is no wider than the vault key file (or the DPAPI scope) already is;
it is stated so nobody mistakes the vault for protection against the user's own processes.

**Who may call what.** `SecretCallerRules` lists every `secret.*` method with its caller rule, and a
method without a row can't be registered. Inside that boundary a terminal is told apart by one rule
(`CallerIdentity.IsTerminal`): a request that carries a process token, or comes on a connection that has
shown a live one, is a terminal's.

Who is answered with a value:

- `secret.leasesFor`, `secret.credential`, `secret.recovery.create` (the recovery key): anyone but a
  terminal, which is refused with `not-you`.
- `secret.takeStore`, and `secret.answerStore`, which reports what became of it: the user's local
  window, and no terminal.
- `secret.resolve`: any caller, terminals included. `bctl secret run` asks it, and it gives what the
  host holds.

**Who changes the vault.** The same rule, on the computer that has the vault:

- `secret.put`, `secret.update`, `secret.delete`: anyone but a terminal, which is refused with `not-you`.
- `secret.store`, `secret.setDelivery`, `secret.backup.hook.set`, `secret.backup.configure`,
  `secret.restore`: done at once for the window, and for a
  program that shows no token. For a terminal they are a question to the user in a local window, over the
  exchange a host without a vault uses (`secret.storeRequested`, `secret.deliveryRequested`,
  `secret.hookRequested`, `secret.folderRequested`, `secret.restoreRequested`; model
  `secret-terminal-request`). The dialog names the terminal and shows each
  secret as it would be stored (places, aliases, delivery, description; what the request leaves out stays
  as it is in a secret it replaces), the whole command, or the backup folder with the one set now. For a
  restore it shows each secret that would be added or replaced, which ones it replaces, and whether the
  backup's recovery key becomes this computer's; the window restores exactly that, and a restore that
  would change nothing is answered without a question. With no window the caller hears `no-window`. What the vault
  would refuse is refused before anybody is asked, and one window's answer ends the request, because all
  windows of this computer have the same vault.
- `secret.backup.hook.clear`, `.test` and `.log`: any caller.

**Who lends.** `secret.lease` and `secret.revoke`, on every host: anyone but a terminal, which is refused
with `not-you`. The window's `SecretBroker` is the one that lends.

`secret.status` tells a caller with `asksUser` that its change will wait for the user.

New code: `BeagleTerm.SessionServer/Secrets/` — `SecretVault` (storage), `SecretPolicy` (who may
have what), `SecretRpcHandler` (`secret.*`), plus `SecretLeaseCache` on the remote side (§5.2).
The vault is a **capability-plane** feature: DTOs in `BeagleTerm.Capabilities`, handler in the
daemon, thin proxy in the GUI, zero transport edits (`CapabilityBoundaryInvariantTests` applies).

### 4.2 At rest

One file, `<data dir>/secrets/vault.json`, path owned by `BeagleTermPaths` (a new `SecretsDir`
rule, following "every location has one owner"). Per instance, like the database: the E2E and dev
instances never see the installed app's vault.

- **Envelope:** each secret's value is encrypted with AES-256-GCM under a random 256-bit vault
  key; the file holds names, metadata and ciphertext only.
- **The vault key is wrapped by the OS:** DPAPI (`ProtectedData`, CurrentUser scope) on Windows,
  Keychain on macOS, libsecret (Secret Service) on Linux desktops. Unlocking needs no prompt while
  the user is logged in — which is what "enter it once" means in practice.
- **No OS store** (a headless Linux box running the GUI is the case): the vault key is wrapped
  with a passphrase through Argon2id, asked once per daemon start. The vault says which it is
  using, in Settings.
- **E2E test unlock** (tests only): `BEAGLE_E2E_VAULT_PASSPHRASE` set AND the instance named `e2e`.
  - Effect: the vault key is wrapped with that passphrase instead of the OS. The wrap is AES-256-GCM under
    PBKDF2-HMAC-SHA256 with 600,000 iterations, stored as `vault.key.passphrase` in the e2e instance's
    vault directory.
  - Why: the Windows E2E boxes run the daemon under a key-authenticated SSH logon, and DPAPI refuses it.
  - Other instances: the switch is logged and ignored.
  - Visibility: its use is logged once without the value, and Settings shows "TEST UNLOCK".
  - This is not the Argon2id passphrase wrap above, which is still not built: a machine with no OS store
    uses an owner-only key file today (`OwnerOnlyFileKeyProtector`). The test unlock is never offered to
    a user.
- Metadata stays readable without unlocking — names, scopes, last-used — so the UI can list what
  exists without decrypting anything.
- File mode 0600 / owner-only ACL; written by replace-rename so a crash never leaves half a vault.

### 4.3 The model

```
Secret
  name          OPENAI_API_KEY        unique; always set as this variable
  aliases       [OPENAI_KEY]          also set as these (at most 8, valid variable names, not the name)
  description?  "personal key, $20 cap"
  scopes        Scope[]               where it may be delivered (§6.1); empty = local only
  delivery      auto | auto-agents | on-request     §5.3
  createdAt, updatedAt, rotatedAt
  lastUsed      { connectionKey -> epoch }   shown in the UI, never the value
  value         (ciphertext)
```

**Aliases.** A secret is delivered under its own name AND every alias — the same key under the
different names projects expect (`ANTHROPIC_API_KEY` / `CLAUDE_API_KEY`). Every lookup by name
(`secret has/run`, `secret.resolve`, `--askpass`, `Get-BeagleSecret`, the `secret:` drive) takes the
name or any alias; a secret's own name wins over another secret's alias. One rule decides which
variables a secret sets and when two collide (`SecretVariables`, in the local daemon's model):

- At save time the vault refuses a secret whose name or alias is another secret's name or alias
  when their scopes overlap (`SecretPolicy.Overlaps`: both `local`, a shared `host:`, or `hosts:*`
  against any remote scope). The error names both secrets and the variable.
- At the point of use a host that holds two secrets setting one variable anyway (a vault from
  before aliases, leases from elsewhere) never picks one: the variable is in no terminal's
  environment and no session runspace, `secret.status` / `secret.list` report it under
  `conflicts`, and `secret.resolve` / `process.spawn {secrets}` asked for both, or for an alias two
  secrets share, fail with `reason: secret-conflict` naming both.

Format 1 of `vault.json` carried one `envName` (default: the name), and delivery set only it. Format
2 replaces it with `aliases`. Opening a format 1 vault migrates it once: an `envName` that differs
from the name becomes the one alias (so the old variable is still set, and the name now is too),
the file is staged and renamed over the old one, read back and compared field for field (every
sealed value byte-identical), and any failure restores the original bytes. Format 1 stays readable
forever — a rolled-back migration leaves one — and the next save writes format 2. A build from
before aliases refuses a format 2 vault rather than misreading it.

Older clients: every RPC that takes `aliases` also takes a legacy `envName` as one alias (added,
never replacing the list). Replies keep `envName` for one release: `secret.list` sends the name
(what an older GUI shows), and the value-bearing wires (`secret.lease`, `secret.resolve`,
`secret.status`) send the first alias, else the name — the one variable an older daemon or
`bctl` sets.

### 4.4 Recovery key, backups and restore

The vault opens only where its key's wrap can be undone: this Windows account, this login
keychain, this desktop keyring. Lose the machine or the profile and every secret is gone, and
nothing could move one elsewhere. A **recovery key** the user keeps (in a password manager) plus an
**encrypted copy of the vault** written to a folder they choose (OneDrive, a NAS) after every change
closes that gap: restore on any machine with the file and the key.

**The recovery key.** 32 random bytes (256 bits) plus a 24-bit check, written as 56 characters of
Crockford base32 in eight groups of seven: `XXXXXXX-XXXXXXX-…`. The check (the first three bytes of
SHA-256 over a domain string and the key) lives in the last group, so a typo anywhere is caught
before anything is decrypted (a 1-in-16-million miss). Parsing ignores case, spaces and dashes, and
reads `I`/`L` as `1` and `O` as `0`. It is generated by the local daemon on request
(`secret.recovery.create`) and shown exactly once. The daemon holds it in memory, pending, for
ten minutes. It commits the key only when the user retypes the last group
(`secret.recovery.confirm`, compared in constant time), then zeroes it. A key the user never
confirmed protects nothing.

- **The second wrap.** The vault key is wrapped a second time, beside the OS wrap, in
  `<secrets dir>/vault.recovery.json`:
  - The wrapping key is HKDF-SHA256 with the recovery key as input, a random 16-byte salt, and
    `info` `BeagleTerm vault recovery wrap v1`.
  - The vault key is sealed with AES-256-GCM. The associated data names the format and the key's id.
  - The id is a fingerprint: 8 bytes of HKDF over the recovery key with a different `info`. It is
    shown as `Key 1A2B-3C4D`, so the user can tell which key in their password manager a backup
    needs, and it lets a restore say "wrong key" rather than "damaged file".
  - HKDF and not a password hash on purpose. The input is 256 random bits, not something a person
    chose, so there is nothing for a slow KDF to protect against. (Argon2id is not in the BCL
    either, and this is the one place it would have been a new dependency.)
  - The recovery key itself is never stored anywhere: not in the daemon, the GUI, the log, or a
    backup.
- **Regenerating** replaces the wrap. Backups written from then on need the new key. Backups already
  in the folder still need the **old** key until retention removes them, so keep both until then.
  Settings says this before it makes the new key and again in the dialog, and the old key's id
  stays visible on the backups it opens.
- **The CSV** for LastPass import is built in the page from the key on screen (a `Blob`, never a
  daemon file). It holds one secure note (`url` = `http://sn`) carrying the key, its id, the
  machine and the date. Copy is offered beside it.

**The backup file** (`beagleterm-secrets-<instance>-<machine>-<yyyyMMdd-HHmmss>Z.btbackup`, JSON,
self-contained):

```
{ format: "beagleterm-secrets-backup", version: 1,
  instance, machine, createdAt, secretCount,
  recovery: { keyId, createdAt, salt, nonce, wrapped, tag },   // the vault key under the recovery key
  payload:  { nonce, cipher, tag } }                           // the vault's secrets, see below
```

- **What the payload holds.** The `payload` is the vault's records as `vault.json` holds them
  (format 2): metadata, plus each value still sealed under the vault key with its name as
  associated data. It is encrypted again with AES-256-GCM under a subkey, HKDF(vault key,
  `BeagleTerm backup payload v1`). The associated data is a fixed rendering of every header field
  above, so the header cannot be edited either.
- **What a stolen backup shows.** Nothing beyond the header: not even a secret's name or scopes.
  Editing a scope to `hosts:*` fails the tag.
- **What it never holds.** The OS wrap (`vault.key.dpapi`, the keychain item) is never in a backup.
  It is useless anywhere else, and leaving it out keeps a backup equally strong on every platform.

**Writing it** (`SecretBackupService`, local daemon only):

- **When.** A write is triggered by any vault change (put, update, delete, restore, a new recovery
  key), debounced by 10 s; by "Back up now"; and at least daily, checked hourly while the daemon
  runs. `lastUsed` bookkeeping does not trigger one.
- **Stage, verify, rename, in the folder itself** (one filesystem, so the rename is atomic):
  1. Check that the folder exists. It is never created: an unmounted OneDrive must fail loudly, not
     fill a local stub.
  2. Check for free space (twice the size plus 64 KB, when the volume can say).
  3. Write `<name>.tmp` and flush it to disk.
  4. Read it back, decrypt the payload with the in-memory vault key, and compare its SHA-256 with
     what was sealed. Check that the recovery block matches the current wrap.
  5. Rename it into place.
  6. Any failure removes the `.tmp`.
- **Bounds.** A backup is refused over 16 MiB. A daemon start sweeps this instance's leftover
  `.tmp` files older than an hour.
- **Retention**, over this instance and machine's files only. Two instances, or two machines, can
  share a folder and never prune each other.
  - Keep the newest 10.
  - Also keep the newest file in each of the last 8 seven-day windows.
  - Delete the rest.
  - A file whose name does not parse is never touched. At most 18 files are kept.
- **State** lives in `<secrets dir>/backup.json` (per instance, beside the vault, under
  `BeagleTermPaths.SecretsDirectory`). It holds the folder, the last good backup (time and file),
  the last failure (time and an allowlisted reason), and the hook (below).
  - **Failure reasons** are a fixed list, never an exception's message: `no-folder`,
    `folder-missing`, `no-space`, `write-failed`, `verify-failed`, `too-large`, `no-recovery-key`.
    The log line carries the exception's type only.
  - **Settings shows the state.** It always shows the last good backup and the folder. A failure is
    a warning in Settings plus a notice in the Inbox, posted once per run of failures and resolved
    by the next success. "No recovery key" is shown as its own state with **Set up recovery key**,
    because no backup can be written without one.
- **No default folder.** There is no `BeagleTermPaths` setting, because the user always names the
  folder. A backup placed under the instance's own data directory would share the fate it insures
  against.

**Restore** (`secret.restore.inspect` then `secret.restore`; Settings › Secrets › Restore, also
offered in the empty state):

1. **Read and check the file** (by path from the window, or its bytes from `bctl`).
   - Bounds are checked before anything is allocated. The file must be at most 16 MiB, every
     base64 field at most its expected length, and `secretCount` at most 2000.
   - The recovery key's check group must pass.
   - Its id is compared with the backup's in constant time. A mismatch is "made with a different
     recovery key (Key 1A2B-3C4D, created …)".
   - The vault key is unwrapped. A failed tag with a matching id is "damaged or changed".
2. **Decrypt and validate the payload.** Each record must pass the vault's own rules: name,
   aliases, scopes, delivery, value size. One bad record refuses the whole file.
3. **Merge, per secret.**
   - A secret this vault lacks is added.
   - One whose value and metadata are identical (values compared in constant time) is left alone.
   - Anything else is a **conflict**, shown with both `updatedAt`s. Its default choice is the
     newer, but the user confirms it. The CLI asks per secret on a terminal, and otherwise needs
     `--keep newer|local|backup`.
   - Nothing is overwritten silently, and a restore never deletes a secret the backup lacks.
4. **Re-seal and write.** Restored values are re-sealed under **this** machine's vault key, which
   its OS wrap already protects. This keeps the restored secrets' `createdAt`/`updatedAt`/
   `rotatedAt` and drops `lastUsed`, which was another machine's bookkeeping. The write is all or
   nothing, through the same rollback as `PutAll`.
5. **Adopt the recovery key** when this vault has none: its key gets a recovery wrap under the key
   just typed, so backups from here keep working with the key the user already keeps. When it
   already has a different one, that one is kept and the reply says so.

**From a terminal of this computer**, the user approves the restore in the window (§4.1).

**From another host.** `bctl secret restore <file>` on a WSL/SSH host decrypts there.
That daemon has no vault, so the secrets go through the `secret.store` question exactly as
`secret set` does. The user approves in the window, and scopes are narrowed to this computer and
that host. Typing a recovery key on a host the user does not trust is the user's call, and the CLI
warns before it prompts.

**Threat model additions** (§3):

| Threat | Answer |
| --- | --- |
| A stolen backup file | Useless without the recovery key. The header names the instance, machine and date; names, scopes and values are all inside the payload. |
| A stolen recovery key | Useless without a backup file. It never reaches this computer's own vault: the OS wrap is independent. Regenerate it to make future backups need a new key. |
| A modified backup (wider scopes, swapped values, a forged header) | The payload's GCM tag covers every byte of it and every header field; each value is also bound to its name. Restore refuses, `bad-backup`. |
| A malformed or hostile file (huge, truncated, deeply nested, wrong types) | Size is checked before reading; JSON depth is limited; lengths are checked before base64 decoding; every error is from a fixed list and names no value. |
| The key on screen | It is in the page while the dialog is open, and in the GUI's reply once. `secret:*` payloads are never logged by any layer (§7.2). Closing the dialog drops it. |
| A recovery key typed into a compromised remote host | Out of scope like any credential typed there (§2). The CLI says so before prompting. |

### 4.5 After each backup: the hook

A user who wants the backup off-site (a cloud bucket) configures a command that runs after each
backup. BeagleTerm runs it; it does not ship an uploader.

- **Configure** it in Settings › Secrets › Backups ("After each backup, run"), or with
  `bctl secret backup-hook set <command> [--secret NAME]... [--timeout 5m]`, plus `show`,
  `clear` and `test`.
  - It is stored in `backup.json`, and the command is shown in Settings exactly as typed.
  - Only the local daemon takes it. That means the window, or the user's own processes on this
    computer through its owner-only socket.
  - A remote host's daemon refuses `secret.backup.hook.*` outright (`reason: not-here`). A hook
    runs arbitrary commands as the user here, so it is not a thing a host may even ask for.
- **When it runs.** Only after a backup was written **and verified**, and never for a failed one.
  - One run at a time, with a coalescing queue: backups that land while it runs are remembered as
    one more run, with the newest file.
  - "Test hook" / `backup-hook test` runs it now against the newest backup, with reason `test`.
- **What it receives.** Environment variables only; nothing on argv:
  - `BEAGLE_BACKUP_FILE` (absolute path) and `BEAGLE_BACKUP_DIR`
  - `BEAGLE_BACKUP_SHA256` (of the file's bytes) and `BEAGLE_BACKUP_CREATED_AT` (ISO 8601 UTC)
  - `BEAGLE_BACKUP_INSTANCE` and `BEAGLE_BACKUP_MACHINE`
  - `BEAGLE_BACKUP_FORMAT_VERSION`
  - `BEAGLE_BACKUP_REASON`: `change`, `daily`, `manual` or `test`

  The file is the **encrypted** backup. The hook never sees a decrypted secret, the vault key or the
  recovery key, which is why copying it to a cloud bucket is safe.
- **Credentials for the upload.** The hook may name secrets (`--secret B2_APPLICATION_KEY`). They
  are resolved through the local daemon's lease cache, the grant path `bctl secret run` uses
  (`secret.resolve`'s cache, `local` scope).
  - Each listed secret is set in the hook's environment under its name and its aliases. Only the
    listed ones are set; an unlisted secret is never set.
  - A listed name that is not held, or two that would set one variable, fails the run before it
    starts.
  - **The circle.** The vault holds the cloud keys that would fetch the vault back. A restore on a
    new machine needs those keys from somewhere else: keep them next to the recovery key in the
    password manager. The setup UI says so.
- **How it runs.**
  - The shell: `pwsh -NoProfile -NonInteractive -Command <command>` on Windows (falling back to
    `powershell.exe`), `/bin/sh -c <command>` elsewhere.
  - The working directory is the backup folder.
  - The timeout is 5 minutes by default (10 s to 1 h). On a timeout the process tree is killed.
- **The hook log.** stdout and stderr go to `secrets-backup-hook.log` beside the daemon log, with
  values redacted: the hook's own secrets, and everything else held. The log is bounded (256 KB
  captured per run, rotated at 1 MB with one previous file kept). "View log" in Settings shows its
  tail.
- **The outcome.** Exit 0 is success. Anything else, a timeout or a failure to start included, is
  a warning in Settings ("Last upload failed 2 hours ago: exit 1", with View log) and an Inbox
  notice, never silent. The last success, the last failure and the exit code are recorded in
  `backup.json`.
- **An example script** (rclone, or `b2` plus `aws s3 --endpoint-url`, uploading under a dated key
  and verifying the uploaded SHA-256) is in `docs/features/secrets-backup.md`, labelled as an
  example.

## 5. Getting a secret to a session

### 5.1 One rule, one owner

`SecretPolicy.Allows(secret, TransportConfig)` decides, on the local daemon, whether a secret may
go to a session. It keys on `TransportConfig.ConnectionKey` / `Kind` — the transport identity's
one owner — and never re-derives a host from a URI. Nothing else decides: not the GUI, not the
remote daemon, not the frontend.

### 5.2 The lease

When a bridge to a host comes up, the GUI backend gets the leases that host may have from the local
daemon and sends them over that bridge (§4.1):

```
secret.leasesFor { connectionKey, leaseSeconds? } -> { leases[] }   GUI backend -> local daemon
secret.credential { name, keys[] } -> { value | null }             GUI backend -> local daemon
secret.lease { leases[{name, aliases, envName, value, delivery, expiresAt}], replace }
                                                                    GUI backend -> remote daemon
secret.revoke { names[] | all }                                     GUI backend -> remote daemon
secret.status -> { hasVault, held[{name, aliases, envName, delivery, expiresAt}], conflicts[{variable, secrets}] }
                                                                    any daemon, no values
```

`replace` says that the set is all this host may have. A daemon that takes over a chat after a crash holds no secret, and
reads none of the chat's output until it holds each secret its predecessor replaced there. "Not now", Deny and a removed
secret leave the chat waiting: the program has the value still, and without it the daemon could not keep it out of the
window and the transcript.

`secret.credential` is how a remembered SSH login password reaches the login it was saved for, and
nothing else. The GUI backend saves one only when the person ticks "Remember this password" on the
login prompt, and only after that login succeeds. It is stored as `SSH_PASSWORD_<…>`, delivery
`on-request`, scoped `host:ssh-login:<user@host:port>`. That login identity is never a session
server's connection key, and `secret.leasesFor` answers only for keys of that shape, so it is never
lent to a host. `secret.credential` gives a
value only under an explicit `host:` scope naming one of `keys`, never `hosts:*`, which is the rule
the `psremote://` credential already follows. It refuses a terminal, as `secret.leasesFor` does (§4.1). Deleting
the secret in Settings > Secrets forgets the password.

Every send is the host's whole answer (`replace: true`), so a narrowed scope or a delete is
forgotten by the same message that renews the rest; the broker re-sends to every connected host
after each vault change and every 4h. The local daemon leases its own `local` secrets to itself.

The remote daemon keeps it in `SecretLeaseCache` — memory only, pinned (no swap where the OS
allows it), given to nothing after expiry (§7.1 on masking). Leases expire (default 12h, per-secret
setting) and are renewed while the bridge is up; a remote daemon whose bridge has been gone longer than the lease forgets
everything. A remote restart forgets everything — the transcript rule ("what a restart keeps is the
record, never the process") becomes "nothing" for secrets, on purpose.

Ownership is not lifetime applies: a GUI disconnect does not revoke (a running build keeps
working), it stops renewal. Shutting down a desktop, or the user's own Revoke, revokes.

### 5.3 Delivery modes

**auto — into the environment of new terminals.** For a secret with `delivery: auto` and a scope
that covers the host, every NEW PTY, `process.spawn` and session runspace on that host starts with
`name=value` and `alias=value` for each alias. This is the "it just works" mode and the default for API keys. The daemon applies
it itself in `PtyEnvironment.Build` from its lease cache — the spawn request does not carry it.

`process.spawn`'s `env` parameter stays `BEAGLE_*`-only, as it is today. Secrets get their own
parameter that carries **names, never values**:

```
process.spawn { ..., secrets: ["GITHUB_TOKEN"] }     // the daemon resolves from its cache
```

so a value never passes through the frontend, the recorded command line, or the layout.

**A terminal started as an agent does not get them.** An agent is the program most likely to print a key or
send it on. The daemon decides from the command, before the start (`AgentStart`: `claude`, `codex`, `agy`…, also
behind `env`, `nice`, `bctl secret run … --`, `tman run … --`, `npx` or `bash -c`). The tile's key badge names what was left out and
how to get it, `bctl secret run` works as before, and `process.spawn {secrets}` still hands over what it names.
A secret agents are meant to have is `auto-agents`: `auto`, in an agent's terminal too. On the lease it is
`delivery: auto, agents: true`, and in the vault file and its backups too, because an older session server refuses a delivery it doesn't know, and so does an older restore; that session server
then gives it to agents, as it does every `auto` secret. Model: `secret-agent-terminal`.

Not covered: an agent typed into a shell that already runs has that shell's environment, and so has a shell an
agent opens in a new pane. A secret no agent may read this way is `on-request`.

**on-request — fetched by the program that needs it.** For a secret the user does not want in
every process's environment (a cloud admin key), nothing is injected. A program gets it by asking:

- `bctl secret run [NAME...] -- cmd args` — runs `cmd` with the variables set (every held
  secret when none is named), and nothing else gets them; exit status is `cmd`'s, 2 when a named
  secret is not held. This is the form scripts, docs and agents use (built: the daemon's
  `secret.resolve`, by secret name or alias). `secret list` / `secret has NAME` say what the
  host holds without values.
- No `secret get`. A verb that prints the value is the one an agent would reach for, and its
  output is the agent's transcript; `run` covers every case `$(...)` would, without the value ever
  being text. Revisit only for a tool that cannot be wrapped and reads a value from stdin.
- PowerShell: `Get-BeagleSecret NAME` returns a `SecureString`; `-AsPlainText` for the rest.
  A `$secret:NAME` provider drive (`Get-Item secret:GITHUB_TOKEN`) for use in a command line —
  the reference is what history records.
- Helpers for tools that already ask: a **git credential helper**
  (`git config credential.helper '!bctl secret git-helper'`), and an **askpass**
  (`SSH_ASKPASS` / `SUDO_ASKPASS` / `GIT_ASKPASS`) that maps a prompt to a secret by rule.

An on-request fetch goes `bctl` → host daemon (its socket, uid-checked as today) → cache, or,
on a miss, → `secret.request` up the bridge → the local daemon's policy → lease back. A request the
policy has no answer for becomes a consent prompt (§6.2); the caller blocks under the same
human-budget rules `CredentialPrompter` already uses (three minutes, the machine deadline
suspended while a person is answering), and `$/progress` keeps the RPC alive across the wait.

**Changing it.** Settings > Secrets, or `bctl secret delivery on-request NAME...` for several at once
(`secret.setDelivery {names, delivery}`). The value is neither read nor sent, and all of the names
change or none. For a terminal, and on a host without a vault, it is a request to the user over the exchange `secret set`
uses: the windows are told `secret.deliveryRequested`, one dialog lists every name that would change,
and the window it is approved in changes the vault (`SecretRpcHandler.Delivery.cs`, `SecretStoreRelay`,
model `secret-delivery-request`). A caller told "nothing was changed" can rely on it; when the window
that took the request could not say whether it was done, the caller is told to check instead.

- A host changes, and is told about, only secrets it may use (`forHost` on `secret.list` and
  `secret.setDelivery`).
- A host can have windows of two computers, each with its own vault. A window that has nothing to ask
  its user (no such name, delivered that way already) passes; the request ends that way only when
  every window passed. A user's refusal ends it for all.
- Every vault change is announced to the windows on that computer (`secret.vaultChanged`), which lend
  the new answer to their hosts at once. A host no window is connected to keeps the old one until its
  next connect or its lease's end (12 h).

**Never via env tickets, never via the process environment.** How a session runspace reads and
hands on a secret — through ps-bash's child-environment filter, not `$env:` — is §5.4.

### 5.4 Inside a session runspace: ps-bash's export filter is the hook

The session runspace is ps-bash, and ps-bash's environment model (`ps-bash/docs/specs/
environment-model.md`) decides two things for this design:

- **Every scalar shell variable lives in the process environment**, and the process environment is
  shared by every runspace in the host process (§11 there: a concurrent command, an in-process job,
  another session's runspace). In a daemon that hosts many sessions, a secret written as
  `$env:OPENAI_API_KEY` in one session is readable from all of them, and from anything the daemon
  starts without filtering. So **a secret is never put in the daemon's process environment** — not
  by the delivery code, and not as a side effect of `auto` delivery to a runspace.
- **A child's environment is already filtered, in one place.** `BashVariableStore.ApplyTo`
  (→ `ShellExports.RemoveUnexported`) is THE child-environment primitive: every child ps-bash starts
  goes through `ChildStdio.Start`, which calls it, and the few spawns outside it are held to it by
  `BashVariableStoreGuardTests` / `ChildEnvironmentGuardTests`. A child gets the exported variables
  only, plus what the caller set for it.

So secrets join ps-bash at those two seams, through a small extension point ps-bash exposes and
BeagleTerm implements (ps-bash stays usable without BeagleTerm; the default is "no secrets"):

1. **Reading in the shell.** A per-runspace **secret overlay**, resolved by `BashVariableStore` the
   way a job's `ScalarOverlay` already is (first, before the process environment). `$OPENAI_API_KEY`
   in a bash command line, and `$env:OPENAI_API_KEY` in PowerShell, read the leased value for THIS
   session only; another session's runspace resolves its own overlay, or nothing. The value never
   reaches `Environment.SetEnvironmentVariable`.
2. **Handing it to a child.** `ApplyTo` appends the overlay's **granted** secrets after
   `RemoveUnexported` — `auto` secrets for every child, an `on-request` one only inside
   `bctl secret run --with` or a `NAME=$secret:NAME cmd` temp export. A secret is
   "exported" by grant, never by the export table: `export OPENAI_API_KEY` does not change who
   gets it, and `env -i cmd` (§11 there, the command's own store) gives it to nobody.
3. **Listing.** `env`, `printenv`, `declare -x`, `Get-ChildItem env:` show a granted secret's NAME
   with the value `‹secret›`, so a habitual `env | grep KEY` does not paint the value into the
   screen, the transcript and the history. The value itself is read by name.

The env-ticket path (§3.3) is the Windows case of point 2: the launcher receives the session's
changes through a ticket, so the ticket carries the secret's lease id and the launcher resolves it
over the daemon socket at start; the ticket file never holds a value. The guards ps-bash already has
for "every child goes through `ApplyTo`" are what make "every child gets exactly its granted
secrets" testable in one place — extend them rather than writing a second walk of spawn sites.

### 5.5 Rotation and revocation

- **Rotate:** the user pastes the new value; the vault replaces it; every live lease is re-sent.
  New processes get the new value; running ones keep the old one, and the UI lists where it is
  still running ("3 processes on buildhost3 started before the rotation").
- **Revoke on a host:** `secret.revoke` → the daemon holds it no longer and only masks it (§7.1);
  `on-request` fetches fail from then on;
  running processes keep what they have (§2), and the UI says so with the same list.
- **Delete:** revoke everywhere, then the vault entry is removed.

## 6. Policy and consent

### 6.1 Scopes

A scope says where a secret may go. Kept small on purpose:

- `local` — this PC (and its local daemon only).
- `host:<connectionKey>` — exactly one host (`beagle@100.64.0.12:22`, `wsl://Ubuntu-24.04`).
- `hosts:*` — every host the user connects to. Allowed, but the UI calls it out in red.
- Optional narrowing on any scope: `desktop:<id>` (only terminals on that desktop) and
  `program:<name>` (only `on-request` fetches by this executable — e.g. `git`).

Scopes are matched by `SecretPolicy` against the `TransportConfig` of the session, never by
string-prefix on a URI.

### 6.2 Consent: the first use on a host is a question

A secret is never sent to a host it has not been allowed on. The first time a session there needs
it — an `auto` secret on a new host's first terminal, or an `on-request` fetch — the user is asked:

> **Use OPENAI_API_KEY on beagle@buildhost3?**
> Anything running as `beagle` on that host, including agents, will be able to read it while it
> is there. It is held in memory only and forgotten after 12 hours without this app.
> **Allow on this host** · Allow once · Deny

"Allow on this host" adds a `host:` scope; "Allow once" grants that one lease without changing
policy; "Deny" is remembered for the session so a loop does not re-ask every second.

The dialog closes after three minutes, and a refusal lasts until the app exits; what is held back
stays visible. The broker keeps, per connected host, the names it withheld and since when
(`SecretBroker.Waiting`), until the connection ends, and sends the whole list as `secret:waitingChanged`. Settings > Secrets
names each host still waiting ("Not on buildhost3 yet: it waits for your answer") with a button, and
the Inbox lists an unanswered one under Needs you. Both buttons send `secret:askAgain`, which puts
the dialog back and allows nothing by itself.

The question is an Inbox request — an `InboxRequestKind`, `'secret'`, beside `credential` and
`replace`, with the same "answered in its dialog, never by Enter on the row" rule. While it is
unanswered the asking terminal shows `needs-input` in the shared activity vocabulary, because that
is exactly what it is.

## 7. Keeping values out of what is recorded

### 7.1 Output redaction

Every daemon that holds a value (the local one, and a remote one with a lease) runs its PTY and
pipe output through a redactor **before** the ring, the screen and the transcript see it: a
multi-pattern matcher (over the leased values and their URL-encoded form) that replaces a match with
`‹secret:OPENAI_API_KEY›`. It must handle a value split across two output chunks (keep a tail of `maxLen-1` bytes between chunks) and must not cut an escape
sequence in half. Values shorter than 8 characters are not redacted (false positives on short
strings would mangle output) and the UI warns that they will not be.

A value stays in the matcher after it was replaced, revoked or ran out, as long as the daemon lives: a
program started with it has it still. It is in memory for that only; nothing is given it any more. A
daemon that started later never had it.

The HTTP client also masks, in a response, the Basic sign-in it made from a value.

Redaction is defence in depth, not a guarantee — a program can transform a value before printing
it. The spec does not claim more than that.

### 7.2 What else is scrubbed

- Execution history (`sm.getHistory`) and PSReadLine history: lines matching a value are dropped
  from the file, with a System entry saying a line was withheld.
- `ServerLog` / GUI debug log: the `secret.*` / `secret:*` messages log their method and names
  only, at every verbosity, including Photino's message log.
- Crash dumps the app itself writes (`crash` dir) exclude the vault and lease cache regions where
  the platform allows it; otherwise the crash writer drops to a minidump without heap.

## 8. The UI

### 8.1 Settings → Secrets

A list: name, where it is allowed (host chips), delivery mode, last used per host, rotated date.
Never the value. Row actions: Rotate, Allow on host…, Revoke on host, Delete.

**Add secret** is a dialog with: name (validated as an env var name), value (masked, paste only
is fine), description, delivery, scope (defaulting to `local`, with the hosts the user has open
offered as one-click chips). The value goes from the dialog straight to the local daemon in one
`secret:put` message and the frontend drops its copy as soon as the send is acknowledged — it is
never returned to the frontend, by any message, ever. **Reveal** is not offered in phase 1; when
it comes, it re-prompts the OS (Windows Hello / the login password) first.

### 8.2 Where it shows up elsewhere

- A terminal tile's badge area shows a small key glyph when the terminal was started with secrets;
  its tooltip lists the names. That answers "which of my processes have this key".
- The Inbox shows consent requests (§6.2) and, in Review, "OPENAI_API_KEY was rotated; 3 processes
  still run with the old value".
- The command bar completes `$secret:` names and `bctl secret` subcommands from the vault's
  metadata (names only).

### 8.3 Frontend ↔ GUI messages (`domain:action`)

| Message | Payload | Reply |
| --- | --- | --- |
| `secret:list` | — | names + metadata |
| `secret:put` | name, value, aliases?, description?, delivery, scopes | metadata (no value) |
| `secret:update` | name, metadata changes (no value) | metadata |
| `secret:rotate` | name, value | metadata + "still running with old" list |
| `secret:allow` / `secret:revoke` | name, connectionKey | metadata |
| `secret:delete` | name | — |
| `secret:consent` | requestId, allow-host / once / deny | — |
| `secret:askAgain` | connectionKey, name? | — (or why it could not ask) |
| `secret:waitingChanged` (GUI → frontend) | every `{connectionKey, name, denied, since, ask}` held back | — |
| `secret:request` (GUI → frontend) | requestId, name, connectionKey, program?, process | — |

All go through `lib/stores/rpc.ts` with correlation ids. The daemon methods mirror them as
`secret.*`. Ordering: every mutating `secret.*` method takes one ordering key, `secret-vault`, so
two puts never race on the file; `secret.lease` / `secret.request` take none. None is cancellable.

## 9. Testing

- **ps-bash (its own suite):** the secret overlay is per runspace (a second runspace in the same
  process reads nothing); `ApplyTo` appends exactly the granted secrets and `env -i` none;
  `export NAME` does not grant; listing masks; the existing child-environment guards cover the
  overlay too.
- **Unit (fast gate):** `SecretPolicy` scope matching against `TransportConfig`s, including the
  default-distro and user-less SSH keys the identity rules normalise; the redactor (split across
  chunks, inside escape sequences, encoded forms, short values ignored); vault envelope round
  trip with a fake key wrapper; the ticket path never contains a value.
- **Leak tests — the ones that matter:** run a session that is granted a known canary value,
  print it, run it on a command line, crash a command that had it, restart the daemon; then
  grep every file under the instance's data, state, log, transcript, history and runtime dirs,
  and `sessions.db`, for the canary and its encodings. Zero hits is the assertion. Local, WSL and
  SSH fixture variants (`backend-e2e`, the dedicated distro, never a developer's own).
- **E2E:** add a secret in Settings; open an SSH fixture terminal; answer the consent prompt;
  `printenv` shows `‹secret:…›` on screen while `bctl secret run --with … -- sh -c 'test
  "$X" = canary'` exits 0; revoke; the next fetch fails.

## 10. Phases

1. **Vault, UI, auto delivery.** Local vault with the OS key wrap; Settings → Secrets; `auto`
   delivery to new terminals on local, WSL and SSH, including ps-bash's secret overlay and
   `ApplyTo` hook (§5.4); leases with expiry; consent prompts in the
   Inbox; output redaction; the leak tests. This alone delivers "enter once, use everywhere".

   **Built so far (1a):** the vault (DPAPI on Windows; an owner-only key file elsewhere, shown as
   such), `secret.*`, the lease cache, the broker, injection into every PTY terminal
   (`PtyEnvironment.Build`, both id-spaces), output redaction in `PtyOutputPump`, and Settings →
   Secrets. **Not yet:** commands run in the command bar's runspace do not see secrets (that is the
   ps-bash overlay, §5.4, a cross-repo change); pipe processes (`/claude`) get none, which matches
   the recommendation to exclude agents; no consent prompt (a secret goes wherever its scope says);
   no history scrubbing (§7.2); no Keychain / libsecret.

   **Built (1b):** `secret.resolve` and `bctl secret list|has|run`, taught to agents by the
   plugin's `beagleterm-secrets` skill (which tells them never to ask for a key or print one).

   **Built (1c, with most of phase 2):** the consent question (§6.2) for secrets that reach a host
   only through `hosts:*` — its own dialog, not the Inbox; Allow on this host / Allow once / Deny,
   and a timeout is never a Deny. A pipes process (`/claude`) now gets no `auto` secrets, as
   recommended (it did, through the shared environment builder). `process.spawn {secrets}` resolves
   named secrets inside the daemon, so `bctl op start --secret` and MCP `run_command {secrets}`
   never carry a value; MCP `secret_list`. `bctl secret run --askpass` (ssh / sudo / git
   prompts) and `bctl secret git-helper`. `Get-BeagleSecret` in the command bar (SecureString,
   or `-AsPlainText`); command-bar output, objects, errors and the console timeline are redacted, and
   a history line holding a held value is not written (§7.2). The 🔑 badge on a terminal (§8.2) and
   Settings' "N processes still run with the previous value" (§5.5), from `secret.usage`.
   **Built (1c, the session runspace):** the ps-bash overlay (§5.4) is wired into every command-bar
   runspace (`SessionSecrets`, bound by reflection). An `auto` secret reads as `$env:NAME` / `$NAME`
   and reaches the programs a command starts (ps-bash's `ApplyTo`, beneath the env-ticket `exec env`,
   which only adds to what it inherits); an `on-request` one is readable in the shell and never
   reaches a child. `SessionEnvironmentProvider` keeps `Env:` and consults the runspace's overlay:
   `Get-ChildItem env:` lists a held secret masked, and assigning or removing one changes only that
   runspace. The overlay is registered per runspace and only while it holds something, re-synced
   before each command when a lease is granted, rotated or revoked, and unregistered on dispose —
   a spare host carries no lease. Nothing reaches the process environment. It takes effect with a
   ps-bash that ships `ShellSecretsSession` (0.15.3-dev.2 and later); on an older one (0.14.5) the
   session gets the drive and `Get-BeagleSecret` only, and no child gets a secret — it fails
   closed. The read-only `secret:` drive (`Get-ChildItem secret:` lists names and delivery, never
   values; `$secret:NAME` reads one, by name or variable) and `$secret:` tab completion work with
   any ps-bash. **Not yet:** `bctl` has no shell completion at all, so secret names are not
   completed there.

   **Built (1d):** every other path that relays command-bar text is redacted too — `ps.execute`'s
   streams (the bridge's command path), `sm.jobs.list` / `sm.jobs.output` and `job.discovered`,
   `sm.variable.get` (so `$k = Get-BeagleSecret K -AsPlainText` does not reach `bt var` or an agent),
   and `sm.widget.get`; `sm.complete` carries no command text (exit code, cwd, repository). While a
   consent question is open, every terminal on the asked host shows `needs-input`
   (`processActivity.hold`, matched by the backend's connection key). On macOS and Linux a new vault
   keeps its key in the login keychain (`security`) or the desktop keyring (`secret-tool`, only with a
   session bus), the key on standard input only; an existing key file keeps being used, a store that
   stops answering refuses to open rather than mint a new key, and with no store it is the file, as
   Settings says.
   **Built (1e, recovery and backups):** §4.4 and §4.5 as written. Covered:
   - the recovery key: its wrap, and Settings' setup with Copy, the LastPass CSV and the confirmation;
   - backups to a chosen folder: debounced and daily, staged, verified and renamed, with retention,
     warnings in Settings and Inbox notices;
   - restore with per-secret choices, in Settings and with `bctl secret restore` (through the
     window on a WSL/SSH host);
   - the after-backup hook (`bctl secret backup-hook`);
   - `bctl secret backup-status`.

   **Not yet:** a hook set from a WSL/SSH host through a window question. It is refused there; set it
   in Settings.

2. **On-request delivery.** `Get-BeagleSecret` and the `secret:`
   drive, the git credential helper and askpass, the ticket-by-lease change, rotation's
   "still running" list.
3. **External backends and hardening.** Read-through to 1Password / Bitwarden / the OS store
   instead of our own vault; Reveal behind OS re-auth; per-secret lease lengths; an audit log of
   deliveries (names, host, program, time — never values).

## 11. Open questions

1. **Default delivery for a new secret:** `auto` is the convenient answer and the riskier one
   (every process on the host, agents included, gets it). Recommendation: `auto` for secrets
   scoped to `local` or one host, `on-request` forced for `hosts:*`.
2. **Agents:** should a terminal running a detected agent (`AgentProcessDetector`) be excluded
   from `auto` delivery unless the secret explicitly allows agents? Decided: yes (§5.3, `auto-agents`).
3. **Hosts the user does not own** (a shared build box): should a scope be refusable per host
   from the host side, e.g. a `~/.config/beagleterm/paths.conf`-style `secrets = off` key the
   remote daemon honours? Cheap to add, and it lets an admin opt a shared machine out.
4. **Syncing the vault between the user's own machines** (desktop and tablet) is out of scope for
   phase 1; phase 3's external backend is the intended answer rather than a sync of our own.
