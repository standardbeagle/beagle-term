import { describe, it, expect, vi } from 'vitest';
import { serveMenuItems, type ServeMenuActions } from './serve-menu';
import type { ServeEntry, ServeState } from '$lib/stores/serve.svelte';

const entry = (over: Partial<ServeEntry> = {}): ServeEntry => ({
  id: 'package.json:dev', label: 'dev', source: 'package.json', command: 'pnpm', args: ['dev'],
  display: 'pnpm dev', title: 'pnpm dev · web', serveLike: true, running: null, ...over
});

function ready(commands: ServeEntry[], staticEntry: ServeEntry | null = null): ServeState {
  return { status: 'ready', at: 0, detection: { path: '/w', directory: '/w', isDirectory: true, static: staticEntry, commands, notes: [] } };
}

function actions(canOpen = true): ServeMenuActions & { calls: string[] } {
  const calls: string[] = [];
  return {
    calls,
    start: vi.fn((e) => calls.push(`start ${e.id}`)),
    goTo: vi.fn((e) => calls.push(`goto ${e.id}`)),
    open: vi.fn((e) => calls.push(`open ${e.id}`)),
    canOpen: () => canOpen
  };
}

describe('serveMenuItems', () => {
  it('says it is looking while the host has not answered, and why when it cannot', () => {
    expect(serveMenuItems(undefined, actions())).toMatchObject([{ testId: 'serve-loading', disabled: true }]);
    expect(serveMenuItems({ status: 'loading' }, actions())).toMatchObject([{ testId: 'serve-loading' }]);
    expect(serveMenuItems({ status: 'error', error: 'too old', at: 0 }, actions()))
      .toMatchObject([{ label: 'Cannot tell: too old', disabled: true }]);
  });

  it('shows the command each entry runs, and starts it', () => {
    const a = actions();
    const items = serveMenuItems(ready([entry(), entry({ id: 'make:serve', label: 'serve', display: 'make serve', source: 'Makefile' })]), a);
    expect(items.map((i) => i.label)).toEqual(['dev  —  pnpm dev', 'serve  —  make serve']);
    expect(items[1].title).toBe('Run make serve in a new terminal (from Makefile)');
    items[0].run();
    expect(a.calls).toEqual(['start package.json:dev']);
  });

  it('a running entry is go-to and open, never a second start', () => {
    const a = actions();
    const items = serveMenuItems(ready([entry({ running: { processId: 'p1', ports: [5173] } })]), a);
    expect(items.map((i) => i.testId)).toEqual(['serve-goto', 'serve-open']);
    items[0].run();
    items[1].run();
    expect(a.calls).toEqual(['goto package.json:dev', 'open package.json:dev']);
  });

  it('a running entry with no port it could read offers only go-to', () => {
    const items = serveMenuItems(ready([entry({ running: { processId: 'p1', ports: [] } })]), actions(false));
    expect(items.map((i) => i.testId)).toEqual(['serve-goto']);
  });

  it('puts the static server first, and an unavailable one says why, disabled', () => {
    const s = entry({ id: 'static', label: 'Serve folder (static)', command: null, args: [], display: '', reason: 'install Python 3' });
    const items = serveMenuItems(ready([entry()], s), actions());
    expect(items[0]).toMatchObject({ label: 'Serve folder (static) (unavailable)', title: 'install Python 3', disabled: true });
    expect(items[1].label).toBe('dev  —  pnpm dev');
  });

  it('a folder with nothing to serve says so', () => {
    expect(serveMenuItems(ready([]), actions())).toMatchObject([{ label: 'Nothing to serve here', disabled: true }]);
  });
});
