import { describe, it, expect, vi, beforeEach } from 'vitest';

const handlers = new Map<string, (payload: any) => void>();
const sent: { type: string; payload: any }[] = [];

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push({ type, payload }); },
  on: (type: string, handler: (payload: any) => void) => {
    handlers.set(type, handler);
    return () => { handlers.delete(type); };
  },
}));

const { transferStore } = await import('./transfer.svelte');

function emit(type: string, payload: unknown) {
  handlers.get(type)!(payload);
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
});
