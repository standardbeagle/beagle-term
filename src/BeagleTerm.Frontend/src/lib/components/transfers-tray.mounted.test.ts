// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL tray; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import TransfersTray from './TransfersTray.svelte';
import { transferStore } from '$lib/stores/transfer.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

beforeEach(() => {
  vi.useFakeTimers();
  transferStore.destroy();
  transferStore.transfers = new Map();
  transferStore.initialize();
  mockSend.mockClear();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(TransfersTray as never, { target: host, props: {} }) as Record<string, unknown>;
});

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  vi.useRealTimers();
});

describe('TransfersTray', () => {
  it('shows nothing while there is no transfer', async () => {
    await settle();
    expect(host!.querySelector('[data-testid="transfers-tray"]')).toBeNull();
  });

  it('gives a transfer started from anywhere a Cancel, and says how it ended until dismissed', async () => {
    // A terminal `/upload` or a drop: nothing else on screen offers a way to end it.
    deliver('transfer:started', { transferId: 't1', fileName: 'big.iso', operation: 'upload', totalBytes: 100 });
    await settle();
    const item = host!.querySelector('[data-testid="transfers-tray-item"]') as HTMLElement;
    expect(item.dataset.status).toBe('active');
    const cancel = item.querySelector('.transfer-cancel') as HTMLButtonElement;
    expect(cancel).not.toBeNull();

    cancel.click();
    await settle();
    expect(mockSend).toHaveBeenCalledWith('transfer:cancel', { transferId: 't1' });
    const ended = host!.querySelector('[data-testid="transfers-tray-item"]') as HTMLElement;
    expect(ended.dataset.status).toBe('cancelled');

    (ended.querySelector('[data-testid="transfers-tray-dismiss"]') as HTMLButtonElement).click();
    await settle();
    expect(host!.querySelector('[data-testid="transfers-tray"]')).toBeNull();
  });

  it('a completed transfer clears itself; a failed one stays until dismissed', async () => {
    deliver('transfer:started', { transferId: 'ok', fileName: 'a', operation: 'download', totalBytes: 1 });
    deliver('transfer:started', { transferId: 'bad', fileName: 'b', operation: 'download', totalBytes: 1 });
    deliver('transfer:complete', { transferId: 'ok', bytesTransferred: 1, duration: 1 });
    deliver('transfer:error', { transferId: 'bad', error: 'Permission denied' });
    await settle();
    expect(host!.querySelectorAll('[data-testid="transfers-tray-item"]')).toHaveLength(2);

    await vi.advanceTimersByTimeAsync(10_000);
    await settle();
    const left = [...host!.querySelectorAll<HTMLElement>('[data-testid="transfers-tray-item"]')];
    expect(left.map((x) => x.dataset.status)).toEqual(['error']);
    expect(left[0].textContent).toContain('Permission denied');
  });
});
