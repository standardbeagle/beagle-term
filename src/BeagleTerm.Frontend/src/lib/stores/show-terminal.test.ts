import { describe, it, expect, vi, beforeEach } from 'vitest';

const { d, u, sms, h } = vi.hoisted(() => ({
  d: {
    activeDesktopId: 'd1' as string | null, desktops: [{ id: 'd1', name: 'Desktop 1' }],
    panes: new Map<string, { desktopId: string; processId: string; executionId?: string }>(),
    detached: new Map<string, { desktopId: string; name: string }>(),
    calls: [] as string[], adopts: true,
    adopted: [] as Array<{ pane: Record<string, unknown>; source?: unknown }>
  },
  u: { hosts: [] as unknown[], afterRefresh: null as unknown[] | null, answered: Promise.resolve() as Promise<void>, onHost: new Map<string, string>(), routes: new Map<string, string>() },
  sms: new Map<string, unknown>(),
  // Another host's desktops that are no tab here: which terminal each holds, and what opening one answers.
  h: { away: new Map<string, { key: string; id: string; name: string }>(), listedLater: null as null | [string, { key: string; id: string; name: string }], refuses: null as string | null }
}));

vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    get activeDesktopId() { return d.activeDesktopId; },
    get desktops() { return d.desktops; },
    locateDaemonProcessPane: (id: string) => d.panes.get(id),
    locateDaemonProcess: (id: string) => (d.panes.has(id) ? { desktopName: 'Desktop 1' } : undefined),
    detachedDesktopShowing: (id: string) => d.detached.get(id),
    goToTerminal: (id: string, p: string) => d.calls.push(`terminal ${id}/${p}`),
    reattachDesktop: (id: string, onShown?: () => void, o: { keepKeyboard?: boolean } = {}) => {
      d.calls.push(`reattach ${id}${o.keepKeyboard ? ', keyboard kept' : ''}`);
      for (const [pid, away] of d.detached) if (away.desktopId === id) d.panes.set(pid, { desktopId: id, processId: `pane-${pid}` });
      onShown?.();
    },
    createDesktop: () => { d.calls.push('new desktop'); d.activeDesktopId = 'd-new'; return 'd-new'; },
    showTerminalInline: () => false,
    adoptTerminal: (id: string, t: { processId: string }, source?: unknown) => {
      if (!d.adopts) return false;
      d.adopted.push({ pane: t, source });
      d.calls.push(`adopt ${id}/${t.processId}`);
      d.panes.set(t.processId, { desktopId: id, processId: `pane-${t.processId}` });
      return true;
    }
  }
}));
vi.mock('./unplaced.svelte', () => ({
  unplacedStore: {
    get hosts() { return u.hosts; },
    forget: (id: string) => d.calls.push(`forget ${id}`),
    refresh: async () => { d.calls.push('ask'); await u.answered; if (u.afterRefresh) u.hosts = u.afterRefresh; }
  }
}));
vi.mock('./center-focus.svelte', () => ({ centerFocus: {
  request: (id: string, o: { executionId?: string } = {}) => d.calls.push(`focus ${id}${o.executionId ? `/${o.executionId}` : ''}`)
} }));
vi.mock('$lib/utils/reveal-latest', () => ({
  requestRevealLatest: (id: string, pid: string, ex?: string) => d.calls.push(`reveal ${id}/${pid}/${ex}`)
}));
vi.mock('./readonly-terminals.svelte', () => ({ readonlyTerminals: { note: vi.fn() } }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: (id: string) => sms.get(id) } }));

vi.mock('./host-desktops.svelte', () => ({ hostDesktopsStore: {
  notOpenWith: (pid: string) => h.away.get(pid),
  refreshConnected: async () => { if (h.listedLater) h.away.set(...h.listedLater); },
  listingFor: () => ({ attachError: h.refuses ? { message: h.refuses } : null }),
  attach: async (key: string, id: string) => {
    d.calls.push(`open ${key}/${id}`);
    if (h.refuses) return false;
    for (const [pid, at] of h.away) if (at.id === id) { d.panes.set(pid, { desktopId: id, processId: `pane-${pid}` }); h.away.delete(pid); }
    return true;
  }
} }));
vi.mock('./host-links.svelte', () => ({ hostLinks: { managerOn: (k: string) => u.onHost.get(k), routeTo: (k: string) => u.routes.get(k) } }));

import { canShowTerminal, placeAndGo, pressShowTerminal, routeToTerminal, shownOn, showTerminal, wouldPlaceOn } from './show-terminal';

const press = () => pressShowTerminal('p1', () => showTerminal('p1'));
const listed = (uri: string | null, processId = 'p1') => [{
  key: uri ? 'ssh:box' : 'local', label: uri ? 'box' : 'This computer', uri,
  processes: [{ processId, sessionManagerId: 'sm1', command: 'claude' }]
}];

beforeEach(() => {
  d.panes.clear();
  d.detached.clear();
  d.calls.length = 0;
  d.adopts = true;
  d.adopted.length = 0;
  u.hosts = [];
  u.afterRefresh = null;
  u.answered = Promise.resolve();
  d.activeDesktopId = 'd1';
  h.away.clear();
  h.listedLater = null;
  h.refuses = null;
  sms.clear();
  u.onHost.clear();
  u.routes.clear();
});

describe('showing a terminal', () => {
  it('goes to the pane that already shows it', () => {
    d.panes.set('p1', { desktopId: 'd2', processId: 'x' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['terminal d2/x', 'focus d2']);
    expect(shownOn('p1')).toBe('Desktop 1');
    expect(wouldPlaceOn('p1')).toBeNull();
  });

  it('names the block of a console that shows several, so the answer cannot reach another terminal', () => {
    d.panes.set('p1', { desktopId: 'd2', processId: 'x', executionId: 'ex1' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['terminal d2/x', 'reveal d2/x/ex1', 'focus d2/ex1']);
  });

  it('puts one that is on no desktop on the desktop in front', () => {
    u.hosts = listed(null);
    expect(wouldPlaceOn('p1')).toBe('Desktop 1');
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['adopt d1/p1', 'forget p1', 'terminal d1/pane-p1', 'focus d1']);
  });

  it('brings a closed desktop back, then its pane to the front', () => {
    d.detached.set('p1', { desktopId: 'd9', name: 'Old' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['reattach d9', 'terminal d9/pane-p1', 'focus d9']);
  });

  it('leaves the keyboard where it is when asked to stay, whichever way the terminal comes', () => {
    d.panes.set('p1', { desktopId: 'd2', processId: 'x' });
    expect(showTerminal('p1', { stay: true })).toBe(true);
    d.panes.clear();
    u.hosts = listed(null);
    expect(showTerminal('p1', { stay: true })).toBe(true);
    d.panes.clear();
    d.detached.set('p1', { desktopId: 'd9', name: 'Old' });
    expect(showTerminal('p1', { stay: true })).toBe(true);
    expect(d.calls.filter((c) => c.startsWith('terminal'))).toEqual(['terminal d2/x', 'terminal d1/pane-p1', 'terminal d9/pane-p1']);
    expect(d.calls).toContain('reattach d9, keyboard kept');
    expect(d.calls.filter((c) => c.startsWith('focus'))).toEqual([]);
  });

  it('asks the hosts once more for a terminal it has not heard of', async () => {
    u.afterRefresh = listed(null);
    expect(await pressShowTerminal('p1', () => showTerminal('p1'))).toBeNull();
    expect(d.calls).toContain('adopt d1/p1');
  });

  it('opens another host\'s terminal whose own session this window does not know, on that host', async () => {
    // A terminal started from the backlog has a session of its own, which no window ever connected to.
    u.hosts = listed('workspace://u@box:22');
    expect(await pressShowTerminal('p1', () => showTerminal('p1'))).toBeNull();
    expect(d.calls).toEqual(['adopt d1/p1', 'forget p1', 'terminal d1/pane-p1', 'focus d1']);
    // Named by its host, and by no session: an id this window does not know is asked of this computer's daemon.
    expect(d.adopted[0].source).toEqual({ kind: 'ssh', uri: 'workspace://u@box:22' });
    expect(d.adopted[0].pane.sessionManagerId).toBeUndefined();
  });

  it('says which daemon runs it, by another session on that host, so an end meanwhile is told from a restart', () => {
    u.hosts = listed('workspace://u@box:22');
    u.onHost.set('ssh:box', 'tab');
    sms.set('tab', { id: 'tab', daemonInstanceId: 'daemon-1' });
    showTerminal('p1');
    expect(d.adopted[0].pane.daemonInstanceId).toBe('daemon-1');
  });

  it('takes the daemon from the host\'s own answer when no session is there to ask', () => {
    // Without it a terminal that ended just before the press was left as a "could not verify" tile.
    const [host] = listed('workspace://u@box:22');
    u.hosts = [{ ...host, daemonInstanceId: 'daemon-2' }];
    showTerminal('p1');
    expect(d.adopted[0].pane.daemonInstanceId).toBe('daemon-2');
  });

  it('attaches through the terminal\'s own session when this window has it', () => {
    u.hosts = listed('workspace://u@box:22');
    sms.set('sm1', { id: 'sm1', connectionKind: 'ssh', connectionUri: 'workspace://u@box:22' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.adopted[0]).toMatchObject({ pane: { sessionManagerId: 'sm1' }, source: { kind: 'ssh', uri: 'workspace://u@box:22' } });
  });

  it('a terminal of this computer whose session the window does not know gets a session of its own too', () => {
    u.hosts = listed(null);
    expect(showTerminal('p1')).toBe(true);
    expect(d.adopted[0].pane.sessionManagerId).toBeUndefined();
    expect(d.adopted[0].source).toBeUndefined();
  });

  it('from the dock: puts it on that desktop with the keyboard in it, or says why it could not', () => {
    const [{ processes: [p], ...host }] = listed('workspace://u@box:22');
    expect(placeAndGo('d1', p as never, host)).toBe(true);
    expect(d.calls).toEqual(['adopt d1/p1', 'forget p1', 'terminal d1/pane-p1', 'focus d1']);
    d.adopts = false;
    d.panes.clear();
    expect(placeAndGo('d1', p as never, host)).toBe(false);
  });

  it('says so when it is nowhere to be found, or could not be drawn', async () => {
    expect(await press()).toBe('It is on no desktop, and no connected host lists it as running. It has probably just ended.');
    u.hosts = listed(null);
    d.adopts = false;
    d.calls.length = 0;
    expect(showTerminal('p1')).toBe(false);
    expect(d.calls).toEqual([]);
    expect(await press()).toBe('It could not be put on this desktop. Open a new tab, then press again.');
  });

  it('pressed twice while the hosts are asked: asks once, opens once, and tells both', async () => {
    let answer!: () => void;
    u.answered = new Promise((r) => { answer = r; });
    u.afterRefresh = listed(null);
    const presses = [press(), press()];
    answer();
    expect(await Promise.all(presses)).toEqual([null, null]);
    expect(d.calls).toEqual(['ask', 'adopt d1/p1', 'forget p1', 'terminal d1/pane-p1', 'focus d1']);
  });

  it('looks again on the next press after one that found nothing', async () => {
    expect(await press()).not.toBeNull();
    u.afterRefresh = listed(null);
    expect(await press()).toBeNull();
  });

  it('opens another host\'s desktop that is no tab here, and brings the terminal to the front', async () => {
    h.away.set('p1', { key: 'ssh:box', id: 'd7', name: 'Build' });
    expect(canShowTerminal('p1')).toBe(true);
    expect(await press()).toBeNull();
    expect(d.calls).toEqual(['ask', 'open ssh:box/d7', 'terminal d7/pane-p1', 'focus d7']);
  });

  it('reads the hosts\' desktops again for one made since', async () => {
    h.listedLater = ['p1', { key: 'ssh:box', id: 'd7', name: 'Build' }];
    expect(await press()).toBeNull();
    expect(d.calls).toContain('terminal d7/pane-p1');
  });

  it('names the desktop that could not be opened, and why', async () => {
    h.away.set('p1', { key: 'ssh:box', id: 'd7', name: 'Build' });
    h.refuses = 'The host did not answer.';
    expect(await press()).toBe('It is on “Build”, which could not be opened: The host did not answer. Press again, or open it from the sidebar.');
  });

  it('makes a desktop when none is open', async () => {
    d.activeDesktopId = null;
    u.hosts = listed(null);
    expect(await press()).toBeNull();
    expect(d.calls).toEqual(['ask', 'new desktop', 'adopt d-new/p1', 'forget p1', 'terminal d-new/pane-p1', 'focus d-new']);
  });
});

describe('the id a terminal is asked through', () => {
  const p = { processId: 'p1', command: 'claude', sessionManagerId: 'sm1' };
  const box = { key: 'ssh:box', uri: 'workspace://u@box:22' };

  it('is its own session, else its host, and never this computer for another host\'s terminal', () => {
    expect(routeToTerminal(p, box)).toBeUndefined();
    u.routes.set('ssh:box', 'host:ssh:box');
    expect(routeToTerminal(p, box)).toBe('host:ssh:box');
    sms.set('sm1', { id: 'sm1' });
    expect(routeToTerminal(p, box)).toBe('sm1');
  });

  it('for a terminal here that this window has no session for, is the terminal\'s own id', () => {
    expect(routeToTerminal(p, { key: 'local', uri: null })).toBe('sm1');
  });
});
