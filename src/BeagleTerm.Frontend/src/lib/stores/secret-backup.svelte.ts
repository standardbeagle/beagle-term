/**
 * The vault's recovery key, its backups, the after-backup command and restore, as Settings › Secrets
 * sees them (docs/design/secrets/SPEC.md §4.4, §4.5). Everything is decided by the local daemon; this
 * store relays and phrases it.
 *
 * The recovery key reaches the page exactly once, in `secret:recoveryCreate`'s reply, and lives only in
 * the setup dialog's state until it closes. The LastPass CSV is built here from that string, as a Blob,
 * so it never touches the daemon's disk.
 */
import { tryRequest } from './rpc';

export interface RecoveryInfo {
  keyId: string;
  /** `1A2B-3C4D`: which key in the password manager this is. */
  shortId: string;
  createdAt: string;
}

export interface HookSettings {
  command: string;
  secrets: string[];
  timeoutSeconds: number;
}

export interface HookState {
  lastRunAt?: string | null;
  lastSuccessAt?: string | null;
  lastFailureAt?: string | null;
  lastExitCode?: number | null;
  /** `ok`, `exit`, `timeout`, `not-started`, `missing-secret`. */
  lastOutcome?: string | null;
  lastMessage?: string | null;
  lastReason?: string | null;
}

export type BackupState = 'no-recovery-key' | 'no-folder' | 'failing' | 'stale' | 'pending' | 'ok';

export interface BackupStatus {
  state: BackupState;
  instance: string;
  machine: string;
  recovery: RecoveryInfo | null;
  folder: string | null;
  lastSuccessAt: string | null;
  lastFile: string | null;
  lastAttemptAt: string | null;
  lastFailure: string | null;
  lastFailureAt: string | null;
  lastFailureMessage: string | null;
  hook: HookSettings | null;
  hookState: HookState | null;
  keep?: { newest: number; weeks: number };
}

export type RestoreStatus = 'new' | 'same' | 'conflict' | 'unknown';

export interface RestoreSecret {
  name: string;
  status: RestoreStatus;
  backupUpdatedAt: string;
  localUpdatedAt?: string | null;
  /** For a conflict: which side was changed later. */
  newer?: 'backup' | 'local' | null;
}

export interface RestorePreview {
  from: { instance: string; machine: string; createdAt: string; keyId?: string; shortId?: string };
  secrets: RestoreSecret[];
}

export interface RestoreOutcome {
  added: string[];
  replaced: string[];
  keptLocal: string[];
  same: string[];
  /** `adopted` / `same` / `kept` / `not-adopted` (SPEC §4.4 step 5). */
  recovery: string;
}

export type Choice = 'backup' | 'local';

/** One CSV field, quoted when it must be (RFC 4180). */
export function csvField(value: string): string {
  return /[",\r\n]/.test(value) ? `"${value.replace(/"/g, '""')}"` : value;
}

/**
 * A LastPass "Import from CSV" file holding the recovery key as ONE secure note (`url` = `http://sn` is
 * how LastPass marks a note). Built from the key on screen; the page hands it to the browser as a Blob.
 */
export function lastPassCsv(key: string, info: { machine: string; shortId?: string; createdAt?: Date }): string {
  const created = (info.createdAt ?? new Date()).toISOString().slice(0, 10);
  const name = `BeagleTerm recovery key (${info.machine}, ${created})`;
  const note = [
    `BeagleTerm secrets vault recovery key${info.shortId ? ` — Key ${info.shortId}` : ''}`,
    '',
    key,
    '',
    `Made on ${info.machine}, ${created}.`,
    'Restore: Settings > Secrets > Restore from backup, pick a .btbackup file, enter this key.',
    'Keep the cloud keys your backup hook uploads with next to this note: a restore needs them first.',
  ].join('\n');
  const header = 'url,username,password,totp,extra,name,grouping,fav';
  const row = ['http://sn', '', '', '', note, name, 'BeagleTerm', '0'].map(csvField).join(',');
  return `${header}\r\n${row}\r\n`;
}

/** The key's last group: what the user retypes to confirm they saved it. */
export function lastGroupOf(key: string): string {
  const groups = key.split('-');
  return groups[groups.length - 1] ?? '';
}

/** "3 minutes ago" / "2 hours ago" / "yesterday" — for a time the daemon reported. Empty when absent. */
export function ago(iso: string | null | undefined, now = Date.now()): string {
  if (!iso) return '';
  const at = Date.parse(iso);
  if (Number.isNaN(at)) return '';
  const s = Math.max(0, Math.round((now - at) / 1000));
  if (s < 45) return 'just now';
  const rtf = new Intl.RelativeTimeFormat('en', { numeric: 'auto' });
  const [n, unit]: [number, Intl.RelativeTimeFormatUnit] =
    s < 3600 ? [Math.max(1, Math.round(s / 60)), 'minute']
    : s < 86400 ? [Math.round(s / 3600), 'hour']
    : [Math.round(s / 86400), 'day'];
  return rtf.format(-n, unit);
}

/** The default choice for every conflict: the side changed later. The user still confirms. */
export function defaultChoices(preview: RestorePreview): Record<string, Choice> {
  const out: Record<string, Choice> = {};
  for (const s of preview.secrets) if (s.status === 'conflict') out[s.name] = s.newer === 'local' ? 'local' : 'backup';
  return out;
}

/** How many secrets a restore with these choices would add or replace. */
export function restoreCount(preview: RestorePreview, choices: Record<string, Choice>): number {
  return preview.secrets.filter((s) => s.status === 'new' || s.status === 'unknown'
    || (s.status === 'conflict' && choices[s.name] === 'backup')).length;
}

/** The hook's last run as one line, and whether it is a warning (SPEC §4.5: a failure is never silent). */
export function hookStatusLine(st: HookState | null | undefined, now = Date.now()): { warn: boolean; text: string } | null {
  if (!st?.lastOutcome) return null;
  if (st.lastOutcome === 'ok') return { warn: false, text: `Last upload succeeded ${ago(st.lastSuccessAt ?? st.lastRunAt, now)}.` };
  return { warn: true, text: `Last upload failed ${ago(st.lastFailureAt ?? st.lastRunAt, now)}: ${st.lastMessage ?? st.lastOutcome}.` };
}

/** The backup's state as one line, and whether it is a warning. */
export function backupStatusLine(st: BackupStatus | null, now = Date.now()): { warn: boolean; text: string } | null {
  if (!st) return null;
  const last = st.lastSuccessAt ? `Last good backup ${ago(st.lastSuccessAt, now)}${st.lastFile ? ` (${st.lastFile})` : ''}.` : 'No backup yet.';
  switch (st.state) {
    case 'no-recovery-key': return { warn: true, text: 'No recovery key is set, so no backup can be written.' };
    case 'no-folder': return { warn: false, text: 'Choose a folder to start backing up.' };
    case 'failing': return { warn: true, text: `Backup failed ${ago(st.lastFailureAt, now)}: ${st.lastFailureMessage ?? st.lastFailure}. ${last}` };
    case 'stale': return { warn: true, text: `${last} Backups have not run for over two days.` };
    default: return { warn: false, text: last };
  }
}

type Result<T> = { ok: true; value: T } | { ok: false; error: string };

async function call<T>(type: string, payload: Record<string, unknown> = {}): Promise<Result<T>> {
  const outcome = await tryRequest<T>(type, payload);
  return outcome.ok ? { ok: true, value: outcome.value } : { ok: false, error: outcome.error.message };
}

class SecretBackupStore {
  status = $state<BackupStatus | null>(null);
  /** Why the last operation failed (written for the user), or null. */
  error = $state<string | null>(null);
  busy = $state(false);

  async refresh(): Promise<void> {
    const r = await call<BackupStatus>('secret:backupStatus');
    if (r.ok) {
      this.status = r.value;
      this.error = null;
    } else this.error = r.error;
  }

  private async withStatus<T extends { status?: BackupStatus }>(type: string, payload: Record<string, unknown> = {}): Promise<Result<T>> {
    this.busy = true;
    const r = await call<T>(type, payload);
    this.busy = false;
    if (!r.ok) {
      this.error = r.error;
      return r;
    }
    this.error = null;
    if (r.value?.status) this.status = r.value.status;
    else await this.refresh();
    return r;
  }

  configure(folder: string | null) {
    return this.withStatus<{ result?: { ok: boolean; message: string } | null; status?: BackupStatus }>('secret:backupConfigure', { folder });
  }

  backupNow() {
    return this.withStatus<{ result?: { ok: boolean; message: string }; status?: BackupStatus }>('secret:backupNow');
  }

  async setHook(command: string, secrets: string[], timeoutSeconds: number) {
    const r = await this.withStatus<BackupStatus & { status?: BackupStatus }>('secret:backupHookSet', { command, secrets, timeoutSeconds });
    if (r.ok) this.status = r.value;
    return r;
  }

  async clearHook() {
    const r = await this.withStatus<BackupStatus & { status?: BackupStatus }>('secret:backupHookClear');
    if (r.ok) this.status = r.value;
    return r;
  }

  testHook() {
    return this.withStatus<{ run: { ok: boolean; outcome: string; exitCode?: number | null; message: string }; status?: BackupStatus }>('secret:backupHookTest');
  }

  hookLog() {
    return call<{ log: string; path?: string | null }>('secret:backupHookLog');
  }

  createRecovery() {
    return call<{ pendingId: string; recoveryKey: string; replaces: boolean; expiresAt: string }>('secret:recoveryCreate');
  }

  async confirmRecovery(pendingId: string, lastGroup: string) {
    const r = await call<RecoveryInfo>('secret:recoveryConfirm', { pendingId, lastGroup });
    if (r.ok) await this.refresh();
    return r;
  }

  cancelRecovery(pendingId: string) {
    return call<unknown>('secret:recoveryCancel', { pendingId });
  }

  inspect(path: string, recoveryKey: string) {
    return call<RestorePreview>('secret:restoreInspect', { path, recoveryKey });
  }

  async restore(path: string, recoveryKey: string, choices: Record<string, Choice>) {
    const r = await call<RestoreOutcome>('secret:restore', { path, recoveryKey, onConflict: 'ask', choices });
    if (r.ok) await this.refresh();
    return r;
  }
}

export const secretBackupStore = new SecretBackupStore();
