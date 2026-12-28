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
import { CancelledWithNote, transferStore } from '$lib/stores/transfer.svelte';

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

  it('dismissing a stopped transfer of the page gives up what it kept for Retry', async () => {
    const discard = vi.fn();
    await transferStore.runHere({ filename: 'proj/', work: async () => { throw new Error('disk full'); }, discard });
    await settle();
    expect(discard).not.toHaveBeenCalled();
    (host!.querySelector('[data-testid="transfers-tray-dismiss"]') as HTMLButtonElement).click();
    await settle();
    expect(discard).toHaveBeenCalledTimes(1);
    expect(host!.querySelector('[data-testid="transfers-tray"]')).toBeNull();
  });

  it('says what a cancel left behind, also after a Retry', async () => {
    let tries = 0;
    await transferStore.runHere({
      filename: 'proj/',
      work: ({ signal }) => ++tries === 1
        ? Promise.reject(new Error('disk full'))
        : new Promise((_, reject) => signal.addEventListener('abort', () => reject(new CancelledWithNote('Some files may be there.')))),
    });
    await settle();
    (host!.querySelector('.transfer-retry') as HTMLButtonElement).click();
    await settle();
    expect(tries).toBe(2);
    (host!.querySelector('.transfer-cancel') as HTMLButtonElement).click();
    await settle();
    expect(host!.querySelector('[data-testid="transfer-cancel-note"]')?.textContent).toBe('Some files may be there.');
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

  it('a finished folder row keeps its name, summary, actions and dismiss in separate parts', async () => {
    // The row that overflowed the old fixed-width card: a long folder name, its summary, and
    // "Open folder". The name is the only part that may truncate, so it carries the full text in
    // its tooltip; the button lives in its own actions container; the dismiss is beside the row,
    // never inside it.
    const name = 'a-very-long-project-folder-name-that-will-not-fit-the-card';
    deliver('transfer:started', { transferId: 'f1', fileName: name, operation: 'download', totalBytes: 11_366, folder: true });
    deliver('transfer:complete', { transferId: 'f1', bytesTransferred: 11_366, duration: 1, filesTransferred: 1, localPath: '/work/dest/' + name, folder: true });
    await settle();

    const item = host!.querySelector('[data-testid="transfers-tray-item"]') as HTMLElement;
    expect(item.dataset.status).toBe('complete');
    const nameEl = item.querySelector('[data-testid="transfer-name"]') as HTMLElement;
    expect(nameEl.getAttribute('title')).toBe(`${name}/`);
    expect(nameEl.textContent).toBe(`${name}/`);

    const detail = item.querySelector('.transfer-detail') as HTMLElement;
    expect(detail.textContent).toContain('1 file, 11.1 KB');
    expect(nameEl.contains(detail)).toBe(false);

    const actions = item.querySelector('[data-testid="transfer-actions"]') as HTMLElement;
    const open = actions.querySelector('[data-testid="transfer-open-folder"]') as HTMLButtonElement;
    expect(open).not.toBeNull();
    expect(open.getAttribute('title')).toBe('/work/dest/' + name);
    expect(actions.contains(nameEl) || actions.contains(detail)).toBe(false);
    // Order in the row: name, summary, actions.
    expect(nameEl.compareDocumentPosition(detail) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(detail.compareDocumentPosition(actions) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();

    const dismiss = item.querySelector('[data-testid="transfers-tray-dismiss"]') as HTMLButtonElement;
    expect(dismiss.parentElement).toBe(item);
    expect(item.querySelector('.tray-widget')!.contains(dismiss)).toBe(false);

    // A folder download stays until dismissed, however long it has been.
    await vi.advanceTimersByTimeAsync(10_000);
    await settle();
    expect(host!.querySelectorAll('[data-testid="transfers-tray-item"]')).toHaveLength(1);
  });

  it('every row state puts its name in a tooltip-carrying part and its buttons in an actions container', async () => {
    deliver('transfer:started', { transferId: 'a', fileName: 'running.iso', operation: 'upload', totalBytes: 100 });
    deliver('transfer:started', { transferId: 'e', fileName: 'broken.bin', operation: 'download', totalBytes: 1 });
    deliver('transfer:error', { transferId: 'e', error: 'Permission denied' });
    await settle();
    const items = [...host!.querySelectorAll<HTMLElement>('[data-testid="transfers-tray-item"]')];
    expect(items.map((x) => x.dataset.status)).toEqual(['active', 'error']);
    for (const [item, name] of [[items[0], 'running.iso'], [items[1], 'broken.bin']] as const) {
      expect(item.querySelector('[data-testid="transfer-name"]')!.getAttribute('title')).toBe(name);
      const actions = item.querySelector('[data-testid="transfer-actions"]') as HTMLElement;
      expect(actions.querySelector('button')).not.toBeNull();
    }
  });
});
