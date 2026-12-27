import { describe, expect, it } from 'vitest';
import type { TransferEntry, TransferOutcome } from '$lib/stores/transfer.svelte';
import { transferEnd } from './transfer-end';

const done = (entry: Partial<TransferEntry>, more: object = {}): TransferOutcome =>
  ({ ok: true, transferId: 't', entry: { filename: 'a.txt', bytesTransferred: 1024, ...entry } as TransferEntry, ...more });

describe('transferEnd', () => {
  it('says what arrived and where', () => {
    expect(transferEnd('Upload', done({}, { localPath: '/srv/a.txt' }))).toEqual({ failed: false, text: 'Upload complete: a.txt (1.0 KB) -> /srv/a.txt' });
    expect(transferEnd('Download', done({ filename: 'src', folder: true, skippedCount: 1 }, { filesTransferred: 2 })).text)
      .toBe('Download complete: src/ (2 files, 1.0 KB) — 1 entry not copied (see the transfer panel)');
  });

  it('tells a cancel from a failure, and names the folder when it is given', () => {
    expect(transferEnd('Upload', { ok: false, error: 'Cancelled' }, '/srv')).toEqual({ failed: false, text: 'Upload to /srv cancelled' });
    expect(transferEnd('Upload', { ok: false, error: 'Cancelled', note: 'Look there.' }, '/srv').text).toBe('Upload to /srv cancelled. Look there.');
    expect(transferEnd('Sync', { ok: false, error: 'disk full' })).toEqual({ failed: true, text: 'Sync failed: disk full' });
  });
});
