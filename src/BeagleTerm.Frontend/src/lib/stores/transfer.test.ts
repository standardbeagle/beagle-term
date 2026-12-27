import { describe, it, expect, vi, beforeEach } from 'vitest';

const handlers = new Map<string, (payload: any) => void>();
const sent: { type: string; payload: any }[] = [];

// Several listeners per type: the store listens, and so does each in-flight run().
const listeners = new Map<string, Set<(payload: any) => void>>();
const connectionHandlers = new Set<(change: { status: string }) => void>();

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push({ type, payload }); },
  on: (type: string, handler: (payload: any) => void) => {
    handlers.set(type, handler);
    if (!listeners.has(type)) listeners.set(type, new Set());
    listeners.get(type)!.add(handler);
    return () => { handlers.delete(type); listeners.get(type)?.delete(handler); };
  },
  onConnectionChange: (handler: (change: { status: string }) => void) => {
    connectionHandlers.add(handler);
    return () => { connectionHandlers.delete(handler); };
  },
  discardQueued: () => {},
}));

const { transferStore, MAX_FINISHED_TRANSFERS } = await import('./transfer.svelte');

function emit(type: string, payload: unknown) {
  for (const handler of [...(listeners.get(type) ?? [])]) handler(payload);
}

describe('transferStore wire contract', () => {
  beforeEach(() => {
    transferStore.destroy();
    transferStore.transfers = new Map();
    sent.length = 0;
    transferStore.initialize();
  });

  it('shows the byte count of a single-file transfer that completes with only totalSize', () => {
    emit('transfer:started', { transferId: 't1', fileName: 'a.bin', operation: 'download', totalBytes: null });
    // The shape DownloadViaSessionBridge used to send: totalSize, no bytesTransferred.
    emit('transfer:complete', { transferId: 't1', filesTransferred: 1, totalSize: 4096, duration: 5 });

    expect(transferStore.get('t1')?.status).toBe('complete');
    expect(transferStore.get('t1')?.bytesTransferred).toBe(4096);
  });

  it('a folder download records its file count, landing folder and what was not copied', () => {
    emit('transfer:started', { transferId: 'tf', fileName: 'proj', filename: 'proj', operation: 'download', direction: 'download', totalBytes: null, folder: true });
    emit('transfer:progress', { transferId: 'tf', bytesTransferred: 10, totalBytes: 40, files: 2 });
    expect(transferStore.get('tf')).toMatchObject({ folder: true, files: 2, filename: 'proj', direction: 'download' });

    emit('transfer:complete', {
      transferId: 'tf', filesTransferred: 5, bytesTransferred: 40, duration: 3, localPath: 'C:\\Users\\me\\Downloads\\proj (2)',
      folder: true, skipped: [{ path: 'bin/link', reason: 'symlink' }], skippedCount: 1
    });
    expect(transferStore.get('tf')).toMatchObject({
      status: 'complete', files: 5, localPath: 'C:\\Users\\me\\Downloads\\proj (2)', skippedCount: 1,
      skipped: [{ path: 'bin/link', reason: 'symlink' }]
    });
  });

  it('keeps when a file that was still growing was as long as the saved copy', () => {
    const asOf = '2026-12-23T10:00:00+00:00';
    emit('transfer:started', { transferId: 'tg', fileName: 'live.log', operation: 'download', totalBytes: 40 });
    emit('transfer:complete', { transferId: 'tg', bytesTransferred: 40, duration: 3, asOf });
    expect(transferStore.get('tg')).toMatchObject({ status: 'complete', asOf });
  });

  it('Cancel ends an active transfer here at once, and settles a run() waiting on it', async () => {
    const pending = transferStore.run('transfer:download', { path: '/x' });
    const req = sent.find((s) => s.type === 'transfer:download')!;
    emit('transfer:started', { transferId: 'tc', fileName: 'x', operation: 'download', totalBytes: 100, correlationId: req.payload.correlationId });
    await Promise.resolve(); await Promise.resolve();

    transferStore.cancel('tc');

    expect(sent).toContainEqual({ type: 'transfer:cancel', payload: { transferId: 'tc' } });
    expect(transferStore.get('tc')?.status).toBe('cancelled');
    expect(await pending).toEqual({ ok: false, transferId: 'tc', error: 'Cancelled' });

    // The host finished before it heard the cancel: that is the truth about the file.
    emit('transfer:complete', { transferId: 'tc', bytesTransferred: 100, duration: 1 });
    expect(transferStore.get('tc')?.status).toBe('complete');
  });

  it('run() reports the transfer id as soon as the backend starts it, before it ends', async () => {
    const started: string[] = [];
    const pending = transferStore.run('transfer:download', { path: '/z' }, { onStarted: (id) => started.push(id) });
    const req = sent.find((s) => s.type === 'transfer:download')!;
    emit('transfer:started', { transferId: 'ts', fileName: 'z', operation: 'download', totalBytes: 1, correlationId: req.payload.correlationId });
    await Promise.resolve(); await Promise.resolve();
    expect(started).toEqual(['ts']);
    emit('transfer:complete', { transferId: 'ts', bytesTransferred: 1, duration: 1 });
    expect((await pending).ok).toBe(true);
  });

  it('the link dropping ends every active transfer with an unknown outcome, keeping its retry', () => {
    const retry = { type: 'transfer:download', payload: { path: '/y' } };
    emit('transfer:started', { transferId: 'ta', fileName: 'y', operation: 'download', totalBytes: 10, retry });
    emit('transfer:started', { transferId: 'td', fileName: 'z', operation: 'download', totalBytes: 10 });
    emit('transfer:complete', { transferId: 'td', bytesTransferred: 10, duration: 1 });

    for (const h of [...connectionHandlers]) h({ status: 'disconnected' });

    expect(transferStore.get('ta')?.status).toBe('error');
    expect(transferStore.get('ta')?.retry).toEqual(retry);
    expect(transferStore.get('td')?.status).toBe('complete');
  });

  it('prefers bytesTransferred when both spellings are present (tree upload)', () => {
    emit('transfer:started', { transferId: 't2', filename: 'dir', direction: 'upload', totalBytes: 10 });
    emit('transfer:complete', { transferId: 't2', bytesTransferred: 10, totalSize: 10, duration: 1 });

    expect(transferStore.get('t2')?.bytesTransferred).toBe(10);
  });

  it('retry replays the full original request, not just a filename', () => {
    const retry = {
      type: 'transfer:download',
      payload: { path: '/srv/data/a.bin', localPath: 'C:\\dl', sessionId: 'sess-9' },
    };
    emit('transfer:started', { transferId: 't3', fileName: 'a.bin', operation: 'download', totalBytes: null, retry });
    emit('transfer:error', { transferId: 't3', error: 'boom' });

    transferStore.retry('t3');

    expect(sent).toEqual([{ type: 'transfer:download', payload: retry.payload }]);
  });

  it('retry of a tree upload keeps every local path and the target', () => {
    const retry = {
      type: 'transfer:uploadTree',
      payload: { localPaths: ['C:\\a', 'C:\\b.txt'], targetDir: '/home/u/in', sessionManagerId: 'sm-1' },
    };
    emit('transfer:started', { transferId: 't4', filename: '2 items', direction: 'upload', totalBytes: 3, retry });
    emit('transfer:error', { transferId: 't4', error: 'nope' });

    transferStore.retry('t4');

    expect(sent).toEqual([{ type: 'transfer:uploadTree', payload: retry.payload }]);
  });

  it('retry without a descriptor sends nothing', () => {
    emit('transfer:started', { transferId: 't5', fileName: 'x', operation: 'upload', totalBytes: 1 });
    emit('transfer:error', { transferId: 't5', error: 'e' });

    transferStore.retry('t5');

    expect(sent).toEqual([]);
  });

  it('a transfer refused before it starts becomes a visible failed entry with its retry', () => {
    const retry = { type: 'transfer:upload', payload: { localPath: 'C:\\gone.bin', sessionId: 's' } };
    // No transfer:started ever arrives for a missing file.
    emit('transfer:error', {
      transferId: 't-early', error: 'Local file not found', fileName: 'gone.bin', operation: 'upload', retry,
    });

    const entry = transferStore.get('t-early');
    expect(entry?.status).toBe('error');
    expect(entry?.error).toBe('Local file not found');
    expect(entry?.filename).toBe('gone.bin');

    transferStore.retry('t-early');
    expect(sent).toEqual([{ type: 'transfer:upload', payload: retry.payload }]);
  });

  it('run() settles with the reason when the backend refuses before starting', async () => {
    const pending = transferStore.run('transfer:upload', { localPath: 'C:\\gone.bin' });
    const correlationId = sent[0].payload.correlationId;
    expect(correlationId).toBeTruthy();

    emit('transfer:error', { transferId: 't-r1', correlationId, error: 'Local file not found', fileName: 'gone.bin' });

    await expect(pending).resolves.toEqual({ ok: false, transferId: 't-r1', error: 'Local file not found' });
  });

  it('run() follows a started transfer to completion', async () => {
    const pending = transferStore.run('transfer:download', { path: '/srv/a.bin' });
    const correlationId = sent[0].payload.correlationId;

    emit('transfer:started', { transferId: 't-r2', correlationId, fileName: 'a.bin', operation: 'download', totalBytes: null });
    await Promise.resolve();
    emit('transfer:complete', { transferId: 't-r2', totalSize: 7, duration: 1, localPath: 'C:\\dl\\a.bin' });

    const outcome = await pending;
    expect(outcome.ok).toBe(true);
    if (outcome.ok) {
      expect(outcome.entry.bytesTransferred).toBe(7);
      expect(outcome.localPath).toBe('C:\\dl\\a.bin');
    }
  });

  it('run() reports a failure that arrives after the transfer started', async () => {
    const pending = transferStore.run('transfer:download', { path: '/srv/a.bin' });
    const correlationId = sent[0].payload.correlationId;

    emit('transfer:started', { transferId: 't-r3', correlationId, fileName: 'a.bin', operation: 'download', totalBytes: null });
    await Promise.resolve();
    emit('transfer:error', { transferId: 't-r3', error: 'Access denied' });

    await expect(pending).resolves.toEqual({ ok: false, transferId: 't-r3', error: 'Access denied' });
  });
});

describe('transferStore retention', () => {
  beforeEach(() => {
    transferStore.destroy();
    transferStore.transfers = new Map();
    sent.length = 0;
    transferStore.initialize();
  });

  it('keeps only the most recent ended transfers, and never evicts a running one', () => {
    emit('transfer:started', { transferId: 'running', fileName: 'big', operation: 'upload', totalBytes: 10 });
    const total = MAX_FINISHED_TRANSFERS + 20;
    for (let i = 0; i < total; i++) {
      const id = `t${i}`;
      emit('transfer:started', { transferId: id, fileName: id, operation: 'download', totalBytes: 1 });
      if (i % 2 === 0) emit('transfer:complete', { transferId: id, bytesTransferred: 1, duration: 1 });
      else emit('transfer:error', { transferId: id, error: 'nope' });
    }

    expect(transferStore.transfers.size).toBe(MAX_FINISHED_TRANSFERS + 1);
    expect(transferStore.get('running')?.status).toBe('active');
    expect(transferStore.get(`t${total - 1}`)).toBeDefined();
    expect(transferStore.get('t0')).toBeUndefined();
  });

  it('counts refused, cancelled and link-lost transfers against the same cap', () => {
    for (let i = 0; i < MAX_FINISHED_TRANSFERS + 5; i++) {
      emit('transfer:error', { transferId: `refused-${i}`, error: 'missing file' });
    }
    emit('transfer:started', { transferId: 'c', fileName: 'c', operation: 'upload', totalBytes: 1 });
    transferStore.cancel('c');
    emit('transfer:started', { transferId: 'l', fileName: 'l', operation: 'upload', totalBytes: 1 });
    for (const handler of [...connectionHandlers]) handler({ status: 'disconnected' });

    expect(transferStore.transfers.size).toBe(MAX_FINISHED_TRANSFERS);
    expect(transferStore.get('c')?.status).toBe('cancelled');
    expect(transferStore.get('l')?.status).toBe('error');
  });
});

describe('a transfer the page sends itself', () => {
  beforeEach(() => {
    transferStore.destroy();
    transferStore.transfers = new Map();
    sent.length = 0;
    transferStore.initialize();
  });
  const only = () => [...transferStore.transfers.values()][0];

  it('is shown while it runs, and complete with what arrived', async () => {
    let finish!: () => void;
    const done = transferStore.runHere({
      filename: 'proj/',
      work: ({ progress }) => new Promise((resolve) => { progress(5, 10); finish = () => resolve({ files: 2, bytes: 8 }); }),
    });
    expect(only()).toMatchObject({ filename: 'proj/', direction: 'upload', status: 'active', bytesTransferred: 5, totalBytes: 10 });
    // It waits for the link itself, and goes on.
    for (const handler of connectionHandlers) handler({ status: 'disconnected' });
    expect(only().status).toBe('active');
    finish();
    expect(await done).toMatchObject({ ok: true, filesTransferred: 2 });
    expect(only()).toMatchObject({ status: 'complete', bytesTransferred: 8, files: 2 });
    expect(sent).toEqual([]);
  });

  it('is cancelled here at once, and what comes later changes nothing', async () => {
    const done = transferStore.runHere({
      filename: 'a',
      work: ({ signal, progress }) => new Promise((_, reject) => signal.addEventListener('abort', () => { progress(9, 10); reject(new Error('Cancelled')); })),
    });
    transferStore.cancel(only().transferId);
    expect(only()).toMatchObject({ status: 'cancelled', bytesTransferred: 0 });
    expect(await done).toEqual({ ok: false, transferId: only().transferId, error: 'Cancelled' });
    expect(only().status).toBe('cancelled');
    expect(sent).toEqual([]);
  });

  it('runs its own work again on Retry', async () => {
    let tries = 0;
    const failed = await transferStore.runHere({
      filename: 'a',
      work: async () => { if (++tries === 1) throw new Error('disk full'); return { files: 1, bytes: 1 }; },
    });
    expect(failed).toMatchObject({ ok: false, error: 'disk full' });
    expect(only()).toMatchObject({ status: 'error', error: 'disk full' });
    transferStore.retry(only().transferId);
    await vi.waitFor(() => expect(only().status).toBe('complete'));
    expect(transferStore.transfers.size).toBe(1);
    expect(sent).toEqual([]);
  });

  it('lets a cancelled run end before Retry begins', async () => {
    const log: string[] = [];
    let clean!: () => void;
    let tries = 0;
    void transferStore.runHere({
      filename: 'a',
      work: async () => {
        if (++tries === 2) { log.push('second'); return { files: 1, bytes: 1 }; }
        await new Promise<void>((resolve) => { clean = resolve; });
        log.push('first gave up');
        throw new Error('Cancelled');
      },
    });
    const id = only().transferId;
    await vi.waitFor(() => expect(tries).toBe(1));
    transferStore.cancel(id);
    transferStore.retry(id);
    expect(only().status).toBe('active');
    clean();
    await vi.waitFor(() => expect(only().status).toBe('complete'));
    expect(log).toEqual(['first gave up', 'second']);
  });
});
