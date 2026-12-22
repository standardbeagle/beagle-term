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

  // happy-dom lays nothing out (every offset is 0), so a drag downward lands the item last.
  const move = (y: number) =>
    window.dispatchEvent(new PointerEvent('pointermove', { pointerId: 1, clientX: 5, clientY: y, cancelable: true }));
  const up = (y: number) => window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 1, clientX: 5, clientY: y }));

  it('the handle drags at once, and release reports the new order exactly once', async () => {
    const onReorder = render(rows);
    await tick();
    const handle = itemEl('a').querySelector<HTMLElement>('[data-testid="sortable-handle"]')!;
    handle.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: 1, button: 0, clientX: 5, clientY: 5 }));
    await tick();
    expect(itemEl('a').classList).toContain('dragging');
    move(30);
    move(60);
    await tick();
    expect(onReorder).not.toHaveBeenCalled();
    up(60);
    await tick();
    expect(onReorder).toHaveBeenCalledTimes(1);
    expect(onReorder).toHaveBeenCalledWith(['b', 'c', 'a']);
    expect(host!.querySelector('.dragging')).toBeNull();
  });

  it('a touch on the item drags only after a hold; moving first is a swipe', async () => {
    const onReorder = render(rows);
    await tick();
    const touchDown = () => itemEl('a').dispatchEvent(new PointerEvent('pointerdown',
      { bubbles: true, cancelable: true, pointerId: 1, button: 0, pointerType: 'touch', clientX: 5, clientY: 5 }));
    touchDown();
    move(40);
    await tick();
    expect(host!.querySelector('.dragging')).toBeNull();
    up(40);

    touchDown();
    await new Promise((r) => setTimeout(r, 320));
    await tick();
    expect(itemEl('a').classList).toContain('dragging');
    move(60);
    up(60);
    await tick();
    expect(onReorder).toHaveBeenCalledWith(['b', 'c', 'a']);
  });
});

describe('SortableList: dragging out, and marking a drop place', () => {
  const move = (x: number, y: number) =>
    window.dispatchEvent(new PointerEvent('pointermove', { pointerId: 1, clientX: x, clientY: y, cancelable: true }));
  const up = (x: number, y: number) => window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 1, clientX: x, clientY: y }));
  const handleDown = (id: string) => itemEl(id).querySelector<HTMLElement>('[data-testid="sortable-handle"]')!
    .dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: 1, button: 0, clientX: 5, clientY: 5 }));

  it('released where `outside` holds, the item goes to onDropOutside and no reorder is sent', async () => {
    const onDropOutside = vi.fn();
    const onReorder = render(rows, vi.fn(), { outside: (x: number) => x > 500, onDropOutside });
    await tick();
    handleDown('a');
    move(600, 60);
    await tick();
    expect(itemEl('a').classList).toContain('outside');
    up(600, 60);
    await tick();
    // With where it was released: a dock column under that point takes it.
    expect(onDropOutside).toHaveBeenCalledWith('a', { x: 600, y: 60 });
    expect(onReorder).not.toHaveBeenCalled();
  });

  it('one item can still be dragged out when there is somewhere to drag it', async () => {
    const onDropOutside = vi.fn();
    render([rows[0]], vi.fn(), { outside: (x: number) => x > 500, onDropOutside });
    await tick();
    handleDown('a');
    move(600, 5);
    up(600, 5);
    expect(onDropOutside).toHaveBeenCalledWith('a', { x: 600, y: 5 });
  });

  it('Esc mid-drag cancels: neither a reorder nor a drop outside', async () => {
    const onDropOutside = vi.fn();
    const onReorder = render(rows, vi.fn(), { outside: (x: number) => x > 500, onDropOutside });
    await tick();
    handleDown('a');
    move(600, 60);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    up(600, 60);
    await tick();
    expect(onDropOutside).not.toHaveBeenCalled();
    expect(onReorder).not.toHaveBeenCalled();
    expect(host!.querySelector('.dragging')).toBeNull();
  });

  it('insertAt marks the gap before an item, or after the last', async () => {
    render(rows, vi.fn(), { insertAt: 1 });
    await tick();
    expect(itemEl('b').classList).toContain('insert-before');
    expect(host!.querySelectorAll('.insert-before, .insert-after')).toHaveLength(1);
    unmount(mounted!);
    host!.remove();
    render(rows, vi.fn(), { insertAt: 3 });
    await tick();
    expect(itemEl('c').classList).toContain('insert-after');
  });

  describe('a fixed row', () => {
    const fixed = createRawSnippet(() => ({ render: () => '<b class="fixed">fixed</b>' }));
    const drawn = () => [...host!.querySelectorAll('.row, .fixed')].map((e) => e.textContent);

    it('stands before the item it is told to, in the document too, and is no item', async () => {
      const onReorder = render(rows, vi.fn(), { fixed, fixedAt: 1 });
      await tick();
      expect(drawn()).toEqual(['A', 'fixed', 'B', 'C']);
      expect(host!.querySelectorAll('.sortable-item')).toHaveLength(3);
      expect(host!.querySelectorAll('[data-testid="sortable-handle"]')).toHaveLength(3);
      // The items around it move past it as if it were not there.
      itemEl('b').querySelector('button')!.dispatchEvent(alt('ArrowUp'));
      expect(onReorder).toHaveBeenLastCalledWith(['b', 'a', 'c']);
      host!.querySelector('.fixed')!.dispatchEvent(alt('ArrowDown'));
      expect(onReorder).toHaveBeenCalledTimes(1);
    });

    it('is drawn in an empty list, last when there are fewer items than its place, and leaves the drop mark on its item', async () => {
      render([], vi.fn(), { fixed, fixedAt: 0 });
      await tick();
      expect(drawn()).toEqual(['fixed']);
      unmount(mounted!);
      host!.remove();
      render(rows, vi.fn(), { fixed, fixedAt: 9, insertAt: 1 });
      await tick();
      expect(drawn()).toEqual(['A', 'B', 'C', 'fixed']);
      expect(itemEl('b').classList).toContain('insert-before');
      expect(host!.querySelectorAll('.insert-before, .insert-after')).toHaveLength(1);
    });
  });
});
