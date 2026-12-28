// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest';

/** The panel's store as the panel's own effects use it. */

// Force Svelte's client build (see NoticeColumn.mounted.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('./messages', () => ({ send: () => {} }));
vi.mock('./ui-prefs', () => ({ loadUiPrefs: async () => true }));

import { flushSync, tick, untrack } from 'svelte';
import { noticeColumn, postItemKey } from './notice-column.svelte';

const n1 = { hostKey: 'local', id: 'n-1', windowKey: 'w' };
const n2 = { hostKey: 'local', id: 'n-2', windowKey: 'w' };

describe('an item chosen by an effect', () => {
  it.each([['the next item opens', () => noticeColumn.open(n2), postItemKey(n2)], ['the panel closes', () => noticeColumn.close(), null]])(
    '%s after the effect has ended, not inside it',
    (_, act, shown) => {
      noticeColumn.reset();
      noticeColumn.open(n1);
      let answered = $state(false);
      const order: string[] = [];
      const stop = $effect.root(() => {
        $effect(() => { order.push(`shows ${noticeColumn.shownKey}`); });
        $effect(() => {
          if (!answered) return;
          order.push('effect starts');
          untrack(() => { act(); });
          order.push('effect ends');
        });
      });
      flushSync();
      answered = true;
      flushSync();
      stop();
      expect(order).toEqual([`shows ${postItemKey(n1)}`, 'effect starts', 'effect ends', `shows ${shown}`]);
    });

  it('is drawn without anybody asking for it', async () => {
    noticeColumn.reset();
    const seen: (string | null)[] = [];
    const stop = $effect.root(() => { $effect(() => { seen.push(noticeColumn.shownKey); }); });
    flushSync();
    noticeColumn.open(n1);
    await tick();
    stop();
    expect(seen).toEqual([null, postItemKey(n1)]);
  });
});
