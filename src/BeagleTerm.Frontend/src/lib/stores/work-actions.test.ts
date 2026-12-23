import { beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({ sent: [] as unknown[], forgot: [] as string[], route: undefined as string | undefined, placed: 0, places: true, toasts: [] as string[] }));
vi.mock('./background-commands.svelte', () => ({ backgroundCommands: {} }));
vi.mock('./background-jobs.svelte', () => ({ backgroundJobs: {} }));
vi.mock('./late-delivery', () => ({ neverSent: () => false }));
vi.mock('./messages', () => ({ send: (type: string, payload: unknown) => h.sent.push({ type, payload }) }));
vi.mock('./show-terminal', () => ({ placeAndGo: () => { h.placed++; return h.places; }, routeToTerminal: () => h.route }));
vi.mock('./unplaced.svelte', () => ({ unplacedLabel: () => 'claude', unplacedStore: { forget: (id: string) => h.forgot.push(id) } }));

vi.mock('./notifications.svelte', () => ({ notificationStore: { showToast: (title: string) => h.toasts.push(title) } }));

import { showTerminal, stopWork } from './work-actions';

const entry = (over = {}) => ({
  source: 'terminal', host: { key: 'ssh:box', uri: 'workspace://u@box:22', label: 'box' },
  process: { processId: 'p1', sessionManagerId: 'sm1', command: 'claude', usePty: true, ...over }
}) as never;

beforeEach(() => {
  h.sent.length = h.forgot.length = h.toasts.length = 0;
  h.places = true;
  h.route = undefined;
  h.placed = 0;
  vi.stubGlobal('confirm', () => true);
});

describe('a terminal of another host, from the dock', () => {
  it('is ended through its host, never under an id the window does not know', () => {
    h.route = 'host:ssh:box';
    stopWork(entry());
    expect(h.sent).toEqual([{ type: 'process:kill', payload: { processId: 'p1', sessionManagerId: 'host:ssh:box' } }]);
    expect(h.forgot).toEqual(['p1']);
  });

  it('is not ended, and stays listed, when its host drops while the question is up', () => {
    h.route = 'host:ssh:box';
    vi.stubGlobal('confirm', () => { h.route = undefined; return true; });
    stopWork(entry());
    expect(h.sent).toEqual([]);
    expect(h.forgot).toEqual([]);
  });

  it('can be shown whether or not the window has a session there; one with no screen cannot', () => {
    showTerminal('d1', entry());
    showTerminal('d1', entry({ usePty: false }));
    expect(h.placed).toBe(1);
    expect(h.toasts).toEqual([]);
  });

  it('says so when it could not be shown', () => {
    h.places = false;
    showTerminal('d1', entry());
    expect(h.toasts).toEqual(['Could not show “claude”']);
  });
});
