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

/**
 * The dock hands the list a new array with every word its terminals say. Svelte then measures each item, lets it change,
 * and measures again: an item that grew a line is not where it was, and neither is any item under it. That is no move.
 */
type Row = { id: string };
const [a, b, c]: Row[] = [{ id: 'a' }, { id: 'b' }, { id: 'c' }];
const item = createRawSnippet((row: () => Row) => ({ render: () => `<span>${row().id}</span>` }));

let host: HTMLElement;
let mounted: ReturnType<typeof mount>;
const realAnimate = Element.prototype.animate;

afterEach(() => {
  void unmount(mounted);
  host.remove();
  Element.prototype.animate = realAnimate;
  vi.restoreAllMocks();
});

/** The list with `a` as its first item, and what slid since. happy-dom lays nothing out, so the boxes are made here. */
async function render() {
  const props = $state({ items: [a, b, c], key: (r: Row) => r.id, onReorder: vi.fn(), item });
  const slid: Record<string, string> = {};
  // Reads left at the old height: the list measures each item once before it changes.
  let old = Infinity;
  vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
    const first = old-- > 0 ? 20 : 40;
    const at = [...host.querySelectorAll('[data-sortable-id]')].indexOf(this);
    const id = (this as HTMLElement).dataset?.sortableId;
    return new DOMRect(0, at <= 0 ? 0 : first + (at - 1) * 20, 100, id === 'a' ? first : 20);
  });
  Element.prototype.animate = function (this: HTMLElement, frames: unknown) {
    const drawn = JSON.stringify(frames);
    if (drawn.includes('transform')) slid[this.dataset.sortableId!] = drawn;
    return { cancel() {}, onfinish: null, currentTime: 0, playState: 'finished' } as unknown as Animation;
  } as typeof realAnimate;
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(SortableList<Row>, { target: host, props });
  await tick();
  return {
    slid,
    async set(items: Row[], grows = false) {
      if (grows) old = items.length;
      props.items = items;
      await tick();
      await tick();
    }
  };
}

describe('SortableList: what slides', () => {
  it('nothing, when an item grew and the order is the same', async () => {
    const list = await render();
    await list.set([a, b, c], true);
    expect(list.slid).toEqual({});
  });

  it('every item whose place changed with the order, at its own size', async () => {
    const list = await render();
    await list.set([c, a, b]);
    expect(Object.keys(list.slid).sort()).toEqual(['a', 'b', 'c']);
    for (const frames of Object.values(list.slid)) expect(frames).not.toContain('scale');
  });
});
