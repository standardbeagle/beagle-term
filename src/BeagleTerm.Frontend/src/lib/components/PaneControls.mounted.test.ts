// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const actions = vi.hoisted(() => ({
  state: vi.fn(() => ({ split: false, docked: false, targets: [{ id: 'd2', name: 'Two' }] })),
  toggleSplit: vi.fn(),
  toggleDock: vi.fn(),
  moveTo: vi.fn(() => true)
}));
vi.mock('$lib/stores/pane-actions-live', () => ({ paneActions: actions }));
vi.mock('$lib/stores/process-drag-live', () => ({ processDrag: { press: vi.fn() } }));

import { mount, unmount } from 'svelte';
import PaneControls from './PaneControls.svelte';

/**
 * The placement controls a terminal block carries: no Split (a terminal's place is the main panel),
 * the way back into the main panel for a tile, and Dock / Move done TO the block for a terminal
 * that runs inline in a shell's transcript — never to the shell that holds it.
 */

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(PaneControls, { target: host, props: { desktopId: 'd1', processId: 'shell', ...props } } as never) as Record<string, unknown>;
}
const q = (sel: string) => host?.querySelector(sel) as HTMLElement | null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  vi.clearAllMocks();
});

describe('PaneControls on a terminal', () => {
  it('an inline terminal offers Dock and Move, done to the block, and no Split or grip', () => {
    const inline = { dock: vi.fn(), move: vi.fn() };
    render({ inline });
    expect(q('[data-testid="pane-split"]')).toBeNull();
    expect(q('[data-testid="pane-drag-handle"]')).toBeNull();

    q('[data-testid="pane-dock"]')!.click();
    expect(inline.dock).toHaveBeenCalledOnce();
    expect(actions.toggleDock).not.toHaveBeenCalled();

    const select = q('[data-testid="pane-move"]') as HTMLSelectElement;
    select.value = 'd2';
    select.dispatchEvent(new Event('change', { bubbles: true }));
    expect(inline.move).toHaveBeenCalledWith('d2');
    expect(actions.moveTo).not.toHaveBeenCalled();
  });

  it('a terminal tile has no Split, and offers the way back into the main panel when it has one', () => {
    const merge = vi.fn();
    render({ processId: 'tile', noSplit: true, merge });
    expect(q('[data-testid="pane-split"]')).toBeNull();
    q('[data-testid="pane-merge"]')!.click();
    expect(merge).toHaveBeenCalledOnce();
  });

  it('a tile nothing in the main panel can hold shows no merge button', () => {
    render({ processId: 'tile', noSplit: true });
    expect(q('[data-testid="pane-merge"]')).toBeNull();
    expect(q('[data-testid="pane-dock"]')).not.toBeNull();
  });

  it('a panel that is not a terminal keeps Split', () => {
    render({ processId: 'page' });
    expect(q('[data-testid="pane-split"]')).not.toBeNull();
  });
});
