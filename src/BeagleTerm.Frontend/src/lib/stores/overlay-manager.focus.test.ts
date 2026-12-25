// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * Closing a view / edit / database overlay puts keyboard focus back where it was when the overlay
 * opened — the listing row it was opened from — rather than dropping it on the page body or
 * stealing it into the command input. This is the overlay system's job, not each widget's.
 */

const handlers = new Map<string, Set<(payload: unknown) => void>>();
function emit(type: string, payload: unknown) {
  for (const h of handlers.get(type) ?? []) h(payload);
}

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.(), setContext: vi.fn() };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: vi.fn(),
    createSessionManager: vi.fn(() => Promise.resolve({ sessionManagerId: 'sm-local' })),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

vi.mock('$lib/stores/process.svelte', () => ({
  processStore: { adoptProcess: vi.fn(), foregroundProcess: vi.fn(), onOutput: vi.fn(() => () => {}) }
}));

import { tick } from 'svelte';
import { withEffectRoot } from '$lib/utils/effect-root.svelte';
import { createOverlayManager as create } from './overlay-manager.svelte';
import { desktopStore } from './desktop.svelte';
import { centerFocus } from './center-focus.svelte';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

/** Under happy-dom svelte is its client build, where the manager's `$effect` needs a root. */
const roots: (() => void)[] = [];
function createOverlayManager(...args: Parameters<typeof create>) {
  const { value, dispose } = withEffectRoot(() => create(...args));
  roots.push(dispose);
  return value;
}

/** The terminal layer of the overlay stack, as OverlayStack renders it: where every listing lives. */
function terminalLayer(): HTMLElement {
  let layer = document.querySelector<HTMLElement>('.overlay-layer.terminal-layer');
  if (!layer) {
    layer = document.createElement('div');
    layer.className = 'overlay-layer terminal-layer';
    document.body.appendChild(layer);
  }
  return layer;
}

function listingRow(execId: string, rowId: string): HTMLElement {
  const block = document.createElement('div');
  block.dataset.executionId = execId;
  const row = document.createElement('div');
  row.setAttribute('data-tree-row', rowId);
  row.tabIndex = -1;
  block.appendChild(row);
  terminalLayer().appendChild(block);
  return row;
}

async function settle() {
  await tick();
  await Promise.resolve();
}

describe('overlay focus return', () => {
  beforeEach(() => {
    document.body.innerHTML = '';
    while (roots.length) roots.pop()!();
  });

  it('closing the viewer puts focus back on the row that opened it', async () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    const focusInput = vi.fn();
    overlay.terminalRef = { focusInput } as never;
    const row = listingRow('e1', 'a.png');
    row.focus();

    manager.openViewer(overlay, '/srv/a.png');
    // The viewer takes focus while it is open.
    (document.activeElement as HTMLElement).blur();
    manager.closeViewer(overlay);
    await settle();

    expect(document.activeElement).toBe(row);
    expect(focusInput).not.toHaveBeenCalled();
  });

  it('falls back to the desktop\'s foreground process when nothing returnable had focus', async () => {
    emit('desktop:restored', {
      desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [], attachments: [] }]
    });
    const manager = createOverlayManager(() => {});
    await settle();
    const overlay = manager.getOrCreateOverlay('d1');
    const focusInput = vi.fn();
    overlay.terminalRef = { focusInput } as never;
    centerFocus.reset();

    manager.openViewer(overlay, '/srv/a.txt');
    manager.closeViewer(overlay);
    await settle();

    // The center owner decides what that is (chat, terminal or command input), not focusInput.
    expect(centerFocus.current?.desktopId).toBe('d1');
    expect(focusInput).not.toHaveBeenCalled();
  });

  it('an explicit returnFocus wins over whatever is focused', async () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    overlay.terminalRef = { focusInput: vi.fn() } as never;
    const row = listingRow('e1', 'b.txt');
    const other = document.createElement('button');
    document.body.appendChild(other);
    other.focus();

    manager.openEditor(overlay, '/srv/b.txt', { returnFocus: row });
    // By the time it closes the keyboard is in the editor, as it is in the app.
    const layer = document.createElement('div');
    layer.className = 'overlay-layer editor-layer';
    const text = document.createElement('textarea');
    layer.appendChild(text);
    document.body.appendChild(layer);
    text.focus();
    manager.closeEditor(overlay);
    layer.remove();
    await settle();

    expect(document.activeElement).toBe(row);
  });

  it('a close while the user types somewhere else (an agent\'s editor close) leaves the keyboard there', async () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    const focusInput = vi.fn();
    overlay.terminalRef = { focusInput } as never;
    const row = listingRow('e1', 'c.txt');
    manager.openEditor(overlay, '/srv/c.txt', { returnFocus: row });
    const field = document.createElement('input');
    field.type = 'text';
    document.body.appendChild(field);
    field.focus();
    manager.closeEditor(overlay);
    await settle();

    expect(document.activeElement).toBe(field);
    expect(focusInput).not.toHaveBeenCalled();
  });

  it('View → Edit hands the viewer\'s return target to the editor', async () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    overlay.terminalRef = { focusInput: vi.fn() } as never;
    const row = listingRow('e1', 'c.cs');
    row.focus();

    manager.openViewer(overlay, '/srv/c.cs', { ownerProcessId: 'p1' });
    // The Edit button inside the viewer has focus when it is pressed.
    const editBtn = document.createElement('button');
    const layer = document.createElement('div');
    layer.className = 'overlay-layer';
    layer.appendChild(editBtn);
    document.body.appendChild(layer);
    editBtn.focus();

    manager.switchViewerToEditor(overlay, '/srv/c.cs');
    expect(overlay.viewerFilePath).toBeNull();
    expect(overlay.editingFilePath).toBe('/srv/c.cs');
    expect(overlay.editorOwnerProcessId).toBe('p1');

    layer.remove();
    manager.closeEditor(overlay);
    await settle();
    expect(document.activeElement).toBe(row);
  });

  it('re-finds a row the listing rebuilt while the overlay was open', async () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    overlay.terminalRef = { focusInput: vi.fn() } as never;
    const row = listingRow('e1', 'd.md');
    row.focus();
    manager.openViewer(overlay, '/srv/d.md');

    row.parentElement!.remove();
    const rebuilt = listingRow('e1', 'd.md');
    manager.closeViewer(overlay);
    await settle();

    expect(document.activeElement).toBe(rebuilt);
  });
});

describe('the active overlay', () => {
  beforeEach(() => {
    document.body.innerHTML = '';
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('is the desktop\'s own overlay object, so a row action\'s viewer returns focus when the stack closes it', async () => {
    // Row actions open through `activeOverlay`; OverlayStack closes through the desktop's overlay.
    // A deep `$state` made the first a proxy of the second, and focus returns are keyed by the
    // object — so every View/Edit opened from a listing row lost its return target.
    emit('desktop:restored', {
      desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [], attachments: [] }]
    });
    const manager = createOverlayManager(() => {});
    await settle();
    const overlay = manager.getOrCreateOverlay('d1');
    expect(manager.activeOverlay).toBe(overlay);

    const focusInput = vi.fn();
    overlay.terminalRef = { focusInput } as never;
    const row = listingRow('e1', 'f.cs');
    row.focus();
    manager.openViewer(manager.activeOverlay!, '/srv/f.cs', { ownerProcessId: 'p1' });
    row.blur();
    manager.closeViewer(overlay);
    await settle();
    expect(document.activeElement).toBe(row);
    expect(focusInput).not.toHaveBeenCalled();
  });
});
