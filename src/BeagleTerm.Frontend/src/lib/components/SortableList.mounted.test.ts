// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL list; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { createRawSnippet, mount, unmount, tick } from 'svelte';
import SortableList from './SortableList.svelte';

type Row = { id: string; label: string };

let mounted: ReturnType<typeof mount> | null = null;
let host: HTMLElement | null = null;

const item = createRawSnippet((row: () => Row) => ({
  render: () => `<button type="button" class="row" data-id="${row().id}">${row().label}</button>`
}));

function render(items: Row[], onReorder = vi.fn(), extra: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(SortableList<Row>, {
    target: host,
    props: { items, key: (r: Row) => r.id, onReorder, item, ...extra }
  });
  return onReorder;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

const rows: Row[] = [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }, { id: 'c', label: 'C' }];
const itemEl = (id: string) => host!.querySelector<HTMLElement>(`[data-sortable-id="${id}"]`)!;
const alt = (key: string) => new KeyboardEvent('keydown', { key, altKey: true, bubbles: true, cancelable: true });

describe('SortableList', () => {
  it('draws every item in order, each with a handle', async () => {
    render(rows);
    await tick();
    expect([...host!.querySelectorAll('.row')].map((e) => e.textContent)).toEqual(['A', 'B', 'C']);
    expect(host!.querySelectorAll('[data-testid="sortable-handle"]')).toHaveLength(3);
  });

  it('Alt+Up and Alt+Down move the focused item one place, and stop at the ends', async () => {
    const onReorder = render(rows);
    await tick();
    itemEl('b').querySelector('button')!.dispatchEvent(alt('ArrowUp'));
    expect(onReorder).toHaveBeenLastCalledWith(['b', 'a', 'c']);
    itemEl('c').querySelector('button')!.dispatchEvent(alt('ArrowDown'));
    expect(onReorder).toHaveBeenCalledTimes(1); // already last: nothing to report
  });

  it('is not sortable with one item, or when disabled', async () => {
    const onReorder = render([rows[0]]);
    await tick();
    expect(host!.querySelector('[data-testid="sortable-handle"]')).toBeNull();
    itemEl('a').dispatchEvent(alt('ArrowDown'));
    unmount(mounted!);
    host!.remove();
    render(rows, onReorder, { disabled: true });
    await tick();
    expect(host!.querySelector('[data-testid="sortable-handle"]')).toBeNull();
    itemEl('b').dispatchEvent(alt('ArrowUp'));
    expect(onReorder).not.toHaveBeenCalled();
  });

  it('a press that never moves is a click on the item, not a drag', async () => {
    const onReorder = render(rows);
    await tick();
    const clicked = vi.fn();
    const button = itemEl('a').querySelector('button')!;
    button.addEventListener('click', clicked);
    itemEl('a').dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, pointerId: 1, button: 0, clientX: 5, clientY: 5 }));
    window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 1, clientX: 5, clientY: 5 }));
    button.click();
    expect(clicked).toHaveBeenCalledTimes(1);
    expect(onReorder).not.toHaveBeenCalled();
    expect(host!.querySelector('.dragging')).toBeNull();
  });
});
