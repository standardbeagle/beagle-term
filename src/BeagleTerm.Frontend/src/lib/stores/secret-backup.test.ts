import { describe, it, expect, vi, beforeEach } from 'vitest';

const mockTryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import {
  secretBackupStore,
  csvField,
  lastPassCsv,
  lastGroupOf,
  ago,
  defaultChoices,
  restoreCount,
  hookStatusLine,
  backupStatusLine,
  type BackupStatus,
  type RestorePreview,
} from './secret-backup.svelte';

const KEY = 'ABCDEFG-HJKMNPQ-RSTVWXY-Z012345-6789ABC-DEFGHJK-MNPQRST-VWXYZ01';
const NOW = Date.parse('2026-12-11T12:00:00Z');

function status(over: Partial<BackupStatus> = {}): BackupStatus {
  return {
    state: 'ok', instance: 'default', machine: 'PC-A', recovery: { keyId: 'ab12cd34ef567890', shortId: 'AB12-CD34', createdAt: '2026-12-01T00:00:00Z' },
    folder: 'C:\\OneDrive\\Backups', lastSuccessAt: '2026-12-11T11:57:00Z', lastFile: 'b.btbackup', lastAttemptAt: null,
    lastFailure: null, lastFailureAt: null, lastFailureMessage: null, hook: null, hookState: null, ...over,
  };
}

describe('LastPass CSV', () => {
  it('quotes only what must be quoted', () => {
    expect(csvField('plain')).toBe('plain');
    expect(csvField('a,b')).toBe('"a,b"');
    expect(csvField('say "hi"')).toBe('"say ""hi"""');
    expect(csvField('two\nlines')).toBe('"two\nlines"');
  });

  it('is one secure note carrying the key, in LastPass import columns', () => {
    const csv = lastPassCsv(KEY, { machine: 'PC-A', shortId: 'AB12-CD34', createdAt: new Date(NOW) });
    const [header, row] = csv.split('\r\n');
    expect(header).toBe('url,username,password,totp,extra,name,grouping,fav');
    expect(row.startsWith('http://sn,,,,"')).toBe(true);
    expect(csv).toContain(KEY);
    expect(csv).toContain('Key AB12-CD34');
    expect(csv).toContain('BeagleTerm recovery key (PC-A, 2026-12-11)');
    expect(csv).toContain(',BeagleTerm,0');
  });
});

describe('helpers', () => {
  it('reads the last group the user must retype', () => {
    expect(lastGroupOf(KEY)).toBe('VWXYZ01');
  });

  it('phrases times relative to now', () => {
    expect(ago('2026-12-11T11:59:50Z', NOW)).toBe('just now');
    expect(ago('2026-12-11T11:57:00Z', NOW)).toBe('3 minutes ago');
    expect(ago('2026-12-11T10:00:00Z', NOW)).toBe('2 hours ago');
    expect(ago(null, NOW)).toBe('');
  });

  it('defaults each conflict to the newer side, and counts what would change', () => {
    const preview: RestorePreview = {
      from: { instance: 'default', machine: 'PC-B', createdAt: '2026-12-10T00:00:00Z' },
      secrets: [
        { name: 'NEW', status: 'new', backupUpdatedAt: '2026-12-01T00:00:00Z' },
        { name: 'SAME', status: 'same', backupUpdatedAt: '2026-12-01T00:00:00Z' },
        { name: 'B_NEWER', status: 'conflict', backupUpdatedAt: '2026-12-09T00:00:00Z', localUpdatedAt: '2026-12-01T00:00:00Z', newer: 'backup' },
        { name: 'L_NEWER', status: 'conflict', backupUpdatedAt: '2026-12-01T00:00:00Z', localUpdatedAt: '2026-12-09T00:00:00Z', newer: 'local' },
      ],
    };
    const choices = defaultChoices(preview);
    expect(choices).toEqual({ B_NEWER: 'backup', L_NEWER: 'local' });
    expect(restoreCount(preview, choices)).toBe(2);
    expect(restoreCount(preview, { ...choices, L_NEWER: 'backup' })).toBe(3);
  });

  it('says a failing hook as a warning with how long ago and why', () => {
    expect(hookStatusLine({ lastOutcome: 'exit', lastFailureAt: '2026-12-11T10:00:00Z', lastMessage: 'exit 1' }, NOW))
      .toEqual({ warn: true, text: 'Last upload failed 2 hours ago: exit 1.' });
    expect(hookStatusLine({ lastOutcome: 'ok', lastSuccessAt: '2026-12-11T11:57:00Z' }, NOW))
      .toEqual({ warn: false, text: 'Last upload succeeded 3 minutes ago.' });
    expect(hookStatusLine(null, NOW)).toBeNull();
  });

  it('says the backup state, a failure and a missing recovery key as warnings', () => {
    expect(backupStatusLine(status(), NOW)).toEqual({ warn: false, text: 'Last good backup 3 minutes ago (b.btbackup).' });
    expect(backupStatusLine(status({ state: 'no-recovery-key', recovery: null }), NOW)?.warn).toBe(true);
    const failing = backupStatusLine(status({ state: 'failing', lastFailure: 'folder-missing', lastFailureAt: '2026-12-11T10:00:00Z',
      lastFailureMessage: 'The backup folder does not exist' }), NOW);
    expect(failing?.warn).toBe(true);
    expect(failing?.text).toContain('Backup failed 2 hours ago: The backup folder does not exist.');
    expect(failing?.text).toContain('Last good backup 3 minutes ago');
  });
});

describe('secret backup store', () => {
  beforeEach(() => {
    mockTryRequest.mockReset();
    secretBackupStore.status = null;
    secretBackupStore.error = null;
  });

  it('confirms a recovery key with the pending id and the typed group, then refreshes', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { keyId: 'x', shortId: 'AB12-CD34', createdAt: '2026-12-11T00:00:00Z' } });
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: status() });
    const r = await secretBackupStore.confirmRecovery('rk-1', 'vwxyz01');
    expect(r.ok).toBe(true);
    expect(mockTryRequest).toHaveBeenNthCalledWith(1, 'secret:recoveryConfirm', { pendingId: 'rk-1', lastGroup: 'vwxyz01' });
    expect(mockTryRequest).toHaveBeenNthCalledWith(2, 'secret:backupStatus', {});
    expect(secretBackupStore.status?.recovery?.shortId).toBe('AB12-CD34');
  });

  it('restores with explicit choices and never a default overwrite', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { added: ['A'], replaced: [], keptLocal: ['B'], same: [], recovery: 'adopted' } });
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: status() });
    await secretBackupStore.restore('C:\\b.btbackup', KEY, { B: 'local' });
    expect(mockTryRequest).toHaveBeenNthCalledWith(1, 'secret:restore',
      { path: 'C:\\b.btbackup', recoveryKey: KEY, onConflict: 'ask', choices: { B: 'local' } });
  });

  it('keeps a refusal message for the page', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'The backup folder does not exist' } });
    const r = await secretBackupStore.configure('D:\\gone');
    expect(r.ok).toBe(false);
    expect(secretBackupStore.error).toBe('The backup folder does not exist');
  });
});
