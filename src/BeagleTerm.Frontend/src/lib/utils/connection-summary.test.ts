import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';
import { hostNames } from '$lib/stores/host-names.svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SessionManagerState } from '$lib/types/session-models';
import type { ConnectionStateName } from '$lib/stores/connection.svelte';
import {
  createHostReconnect,
  hostLabelOf,
  hostNote,
  hostNoteAccessibleName,
  hostPhrases,
  lastSeenText,
  stripSummary,
  type HostReconnectDeps
} from './connection-summary';

describe('hostLabelOf', () => {
  it('names local, SSH and WSL keys the way a person would', () => {
    expect(hostLabelOf('local')).toBe('This PC');
    expect(hostLabelOf('testuser@beagle-test-ssh:2232')).toBe('beagle-test-ssh');
    expect(hostLabelOf('Ubuntu-24.04')).toBe('Ubuntu-24.04');
    expect(hostLabelOf('default')).toBe('WSL');
  });

  it('prefers a label that is a name over an address in the key', () => {
    expect(hostLabelOf('u@10.0.0.5:22', 'prod-db')).toBe('prod-db');
  });

  it('keeps the alias the user connected by over the address it resolved to', () => {
    expect(hostLabelOf('me@box:22', '100.64.0.10')).toBe('box');
  });

  it("puts the user's own name for a host before every other rule", () => {
    hostNames.rename('me@box:22', '  Build   Box ');
    hostNames.rename('local', 'Desk');
    expect(hostLabelOf('me@box:22', '100.64.0.10')).toBe('Build Box');
    expect(hostLabelOf('local')).toBe('Desk');
    hostNames.rename('me@box:22', '');
    expect(hostLabelOf('me@box:22')).toBe('box');
    hostNames.reset();
  });
});

describe('hostPhrases', () => {
  it('says nothing about a connected host', () => {
    expect(hostPhrases('devbox', { state: 'connected' })).toEqual([]);
  });

  it('says what a connect is doing', () => {
    expect(hostPhrases('devbox', { state: 'connecting', stageMessage: 'Uploading server...' }))
      .toEqual(['Connecting to devbox', 'uploading server']);
  });

  it('counts reconnect tries', () => {
    expect(hostPhrases('prod-db', { state: 'reconnecting', attempt: 3, maxAttempts: 5 }))
      .toEqual(['Reconnecting to prod-db', 'try 3 of 5']);
    expect(hostPhrases('prod-db', { state: 'reconnecting', attempt: 2, maxAttempts: null }))
      .toEqual(['Reconnecting to prod-db', 'try 2']);
  });

  it('says a down host is unreachable and its sessions are kept, or why when it knows', () => {
    expect(hostPhrases('prod-db', { state: 'disconnected' })).toEqual(['prod-db unreachable', 'sessions kept']);
    expect(hostPhrases('prod-db', { state: 'failed', failureReason: 'hostunreachable' }))
      .toEqual(['prod-db unreachable', 'sessions kept']);
    expect(hostPhrases('prod-db', { state: 'failed', failureReason: 'authfailed' }))
      .toEqual(['prod-db: Authentication failed', 'sessions kept']);
    expect(hostPhrases('prod-db', { state: 'failed', failureReason: 'cancelled' }))
      .toEqual(['Connecting to prod-db was cancelled', 'sessions kept']);
  });
});

describe('an absent host', () => {
  const now = new Date(2026, 11, 19, 8, 0);

  it('says when it was last seen as a time, with the day when that was another one', () => {
    const today = new Date(2026, 11, 19, 1, 30);
    const before = new Date(2026, 11, 18, 22, 14);
    useFormats(resolveFormats({ locale: 'en-US', hourCycle: 'h23' }));
    expect(lastSeenText(today.getTime(), now)).toBe('last seen 01:30');
    expect(lastSeenText(before.getTime(), now)).toBe('last seen Dec 18, 22:14');
    expect(lastSeenText(null, now)).toBeNull();
  });

  it('is away and tried again, with no count of tries', () => {
    useFormats(resolveFormats({ locale: 'en-US', hourCycle: 'h23' }));
    const seen = new Date();
    seen.setHours(1, 30);
    expect(hostPhrases('prod-db', { state: 'reconnecting', attempt: 44, away: true, lastSeen: seen.getTime() }))
      .toEqual(['prod-db is away', 'last seen 01:30', 'trying again']);
    expect(hostPhrases('prod-db', { state: 'reconnecting', away: true })).toEqual(['prod-db is away', 'trying again']);
  });

  it('says that the host is there without its session server, and what starts one', () => {
    expect(hostPhrases('prod-db', { state: 'reconnecting', away: true, failureReason: 'daemonnotrunning' }))
      .toEqual(['prod-db: no session server running', 'Reconnect now starts one']);
  });

  it('offers to try now and to stop, and the strip calls it away', () => {
    const note = hostNote('prod-db', { state: 'reconnecting', away: true });
    expect(note?.acts.map((a) => a.label)).toEqual(['Reconnect now', 'Stop trying']);
    expect(stripSummary([{ key: 'k', label: 'prod-db', state: 'reconnecting', away: true, recovering: 2 }]).phrases)
      .toEqual(['prod-db', 'away', '2 sessions waiting']);
  });
});

describe('a host that answers and cannot run the server', () => {
  const setup = {
    kind: 'missinglibrary',
    reason: 'libstdc++ is not installed',
    command: 'sudo apt-get update && sudo apt-get install -y libstdc++6'
  };
  const down = { state: 'failed' as const, failureReason: 'hostsetupneeded', setup };

  it('says what is missing, never that the host is unreachable', () => {
    expect(hostPhrases('devbox', down)).toEqual(['devbox needs setup', 'libstdc++ is not installed', 'sessions kept']);
    expect(stripSummary([{ key: 'k', label: 'devbox', ...down }]).phrases).toEqual(['devbox', 'needs setup']);
  });

  it('gives the exact command, a way to copy it, and Try again first', () => {
    const n = hostNote('devbox', down)!;
    expect(n.message).toContain(setup.command);
    expect(n.acts.map((a) => [a.act, a.label])).toEqual([
      ['reconnect', 'Try again'],
      ['copy-command', 'Copy command'],
      ['diagnose', 'Diagnose…']
    ]);
  });

  it('gives the advice and no Copy when no package fixes it', () => {
    const n = hostNote('devbox', {
      ...down,
      setup: { kind: 'musl', reason: 'it uses musl instead of glibc', command: null, advice: 'Use a glibc distribution.' }
    })!;
    expect(n.message).toBe('Use a glibc distribution.');
    expect(n.acts.map((a) => a.act)).toEqual(['reconnect', 'diagnose']);
  });

  it('asks how to connect to a host without the helper, and never calls it broken', () => {
    const asked = { state: 'failed' as const, failureReason: 'hostsetupneeded', setup: { kind: 'firstinstall', reason: 'r', advice: 'a' } };
    expect(hostPhrases('devbox', asked)).toEqual(['devbox: helper not installed']);
    const n = hostNote('devbox', asked)!;
    expect(n.tone).toBe('warn');
    expect(n.acts.map((a) => a.act)).toEqual(['send-helper', 'plain-ssh']);
  });

  it('offers SSH, and the install where there is one, when Mosh cannot be had', () => {
    const missing = { kind: 'moshservermissing', reason: 'mosh is not installed there', command: 'sudo apt-get install -y mosh',
      advice: null, terminal: ['ssh', '-t', 'devbox'], sshUri: 'workspace://devbox' };
    expect(hostNote('devbox', { ...down, setup: missing })!.acts.map((a) => a.act))
      .toEqual(['reconnect', 'open-ssh', 'copy-command', 'install', 'diagnose']);
    const blocked = { ...missing, kind: 'moshudpblocked', command: null, advice: 'Open UDP.' };
    expect(hostNote('devbox', { ...down, setup: blocked })!.acts.map((a) => a.act)).toEqual(['reconnect', 'open-ssh', 'diagnose']);
  });

  it('offers what works on a Windows computer, and no Try again', () => {
    const windows = { kind: 'windowshost', reason: 'it is a Windows computer', command: null, advice: 'Open a plain SSH terminal.',
      terminal: ['ssh', '-t', 'winbox'], psRemoteUri: 'psremote://winbox' };
    const n = hostNote('winbox', { ...down, setup: windows })!;
    expect(n.phrases).toContain('it is a Windows computer');
    expect(n.message).toBe('Open a plain SSH terminal.');
    expect(n.acts.map((a) => a.act)).toEqual(['open-ssh', 'open-psremote', 'diagnose']);
    expect(hostNote('winbox', { ...down, setup: { ...windows, terminal: null } })!.acts.map((a) => a.act)).toEqual(['open-psremote', 'diagnose']);
  });
});

describe('hostNote', () => {
  it('is null for a connected host with nothing pending', () => {
    expect(hostNote('devbox', { state: 'connected' })).toBeNull();
    expect(hostNote('devbox', undefined)).toBeNull();
  });

  it('offers the acts of each state, the first being what Enter does', () => {
    expect(hostNote('d', { state: 'connecting' })!.acts.map((a) => a.act)).toEqual(['cancel']);
    expect(hostNote('d', { state: 'reconnecting' })!.acts.map((a) => a.act)).toEqual(['reconnect-now', 'cancel']);
    expect(hostNote('d', { state: 'failed' })!.acts.map((a) => a.act)).toEqual(['reconnect', 'diagnose']);
  });

  it('disables Reconnect while one is in flight, on every surface', () => {
    const n = hostNote('d', { state: 'disconnected' }, { phase: 'reconnecting', startedAt: 0 })!;
    expect(n.acts[0]).toEqual({ act: 'reconnect', label: 'Reconnecting…', disabled: true });
    // Still pending once the connection is back: the sessions are not usable yet.
    const back = hostNote('d', { state: 'connected' }, { phase: 'reconnecting', startedAt: 0 })!;
    expect(back.phrases).toEqual(['Reconnecting to d', 'restoring sessions']);
  });

  it('turns Reconnect into New desktop when there is nothing to reconnect, and says why', () => {
    const n = hostNote('staging', { state: 'disconnected' }, { phase: 'nothing-to-reconnect' })!;
    expect(n.phrases).toEqual(['Nothing to reconnect: no session is open on staging.']);
    expect(n.acts).toEqual([{ act: 'new-desktop', label: 'New desktop on staging' }]);
  });

  it('keeps Reconnect and shows the refusal', () => {
    const n = hostNote('d', { state: 'failed' }, { phase: 'refused', message: 'Unknown session manager; nothing to reconnect' })!;
    expect(n.message).toBe('Unknown session manager; nothing to reconnect');
    expect(n.acts[0].act).toBe('reconnect');
  });

  it('names what Enter does', () => {
    const n = hostNote('prod-db', { state: 'reconnecting', attempt: 3, maxAttempts: 5 })!;
    expect(hostNoteAccessibleName(n)).toBe('Reconnecting to prod-db, try 3 of 5. Enter to reconnect now; menu for more.');
  });
});

describe('stripSummary', () => {
  it('is one phrase with nothing wrong', () => {
    expect(stripSummary([
      { key: 'local', label: 'This PC', state: undefined },
      { key: 'a', label: 'devbox', state: 'connected' }
    ]).phrases).toEqual(['2 hosts connected']);
    expect(stripSummary([{ key: 'local', label: 'This PC', state: undefined }]).phrases).toEqual(['1 host connected']);
  });

  it('claims nothing about the hosts while the window has no link to its backend', () => {
    const hosts = [{ key: 'local', label: 'This PC', state: undefined }, { key: 'a', label: 'devbox', state: 'connected' as const }];
    const s = stripSummary(hosts, true);
    expect(s.phrases).toEqual(['2 hosts', 'reconnecting']);
    expect(s.phrases.join(' ')).not.toContain('connected');
  });

  it('names the worst host otherwise', () => {
    const s = stripSummary([
      { key: 'a', label: 'devbox', state: 'connecting' },
      { key: 'b', label: 'prod-db', state: 'reconnecting' },
      { key: 'c', label: 'Ubuntu', state: 'connected' }
    ]);
    expect(s.phrases).toEqual(['prod-db', 'reconnecting']);
    expect(stripSummary([
      { key: 'b', label: 'prod-db', state: 'reconnecting' },
      { key: 'd', label: 'staging', state: 'failed' }
    ]).phrases).toEqual(['staging', 'unreachable']);
  });
});

describe('stripSummary while sessions come back', () => {
  it('names a connected host still restoring its sessions', () => {
    const s = stripSummary([
      { key: 'local', label: 'This PC', state: undefined },
      { key: 'b', label: 'buildhost2', state: 'connected', recovering: 6 }
    ]);
    expect(s.phrases).toEqual(['buildhost2', 'restoring 6 sessions']);
    expect(s.restoring?.key).toBe('b');
    expect(s.worst).toBeNull();
  });

  it('says how many sessions wait on a host that is down', () => {
    expect(stripSummary([
      { key: 'b', label: 'buildhost2', state: 'reconnecting', recovering: 1 }
    ]).phrases).toEqual(['buildhost2', 'reconnecting', '1 session waiting']);
  });

  it('a host that is down outranks one that is restoring', () => {
    const s = stripSummary([
      { key: 'a', label: 'buildhost2', state: 'connected', recovering: 6 },
      { key: 'b', label: 'prod-db', state: 'reconnecting' }
    ]);
    expect(s.phrases).toEqual(['prod-db', 'reconnecting']);
    expect(s.restoring).toBeNull();
  });
});

// --- The act -------------------------------------------------------------------------------------

interface World {
  managers: Map<string, { key: string; state: SessionManagerState }>;
  held: string[];
  connection: Map<string, ConnectionStateName>;
  sent: string[];
  byKey: string[];
  cancels: { key: string; manager?: string }[];
  detached: string[];
  refuse?: Set<string>;
  triggered: boolean;
}

function world(): World {
  return {
    managers: new Map(),
    held: [],
    connection: new Map(),
    sent: [],
    byKey: [],
    cancels: [],
    detached: [],
    triggered: false
  };
}

function deps(w: World, onSend?: (id: string) => void): HostReconnectDeps {
  return {
    managersOn: (key) => [
      ...w.held.filter((id) => w.managers.get(id)?.key === key),
      ...[...w.managers.entries()].filter(([id, m]) => m.key === key && !w.held.includes(id)).map(([id]) => id)
    ],
    heldManagersOn: (key) => w.held.filter((id) => w.managers.get(id)?.key === key),
    managerState: (id) => w.managers.get(id)?.state,
    connectionState: (key) => w.connection.get(key),
    async smReconnect(id) {
      w.sent.push(id);
      if (w.refuse?.has(id)) return { ok: false, message: 'A local session does not reconnect' };
      const m = w.managers.get(id);
      if (m) m.state = 'reconnecting';
      onSend?.(id);
      return { ok: true };
    },
    async connectionReconnect(key) {
      w.byKey.push(key);
      return w.triggered;
    },
    cancelBackend(key, manager) {
      w.cancels.push({ key, manager });
    },
    async disconnectBackend(key) {
      w.detached.push(key);
      return true;
    },
    pollMs: 50,
    graceMs: 5_000,
    stragglerMs: 10_000,
    boundMs: 60_000
  };
}

describe('createHostReconnect', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  function twoDesktopsOneHost(): World {
    const w = world();
    w.managers.set('smA', { key: 'u@h:22', state: 'disconnected' });
    w.managers.set('smB', { key: 'u@h:22', state: 'disconnected' });
    w.held = ['smA', 'smB'];
    w.connection.set('u@h:22', 'disconnected');
    return w;
  }

  it('sends the preferred manager first, and only it', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    const done = acts.reconnectHost('u@h:22', 'smB');
    await vi.advanceTimersByTimeAsync(0);
    expect(w.sent).toEqual(['smB']);
    // The connection comes back and the page re-binds both sessions.
    w.connection.set('u@h:22', 'connected');
    w.managers.get('smA')!.state = 'connected';
    w.managers.get('smB')!.state = 'connected';
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('connected');
    expect(w.sent).toEqual(['smB']);
  });

  it('a host with nothing open on it is connected by its key, and its desktops are read again', async () => {
    const w = world();
    w.connection.set('u@h:22', 'disconnected');
    w.triggered = true;
    const relist = vi.fn();
    const done = createHostReconnect({ ...deps(w), relist }).reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(0);
    expect(w.byKey).toEqual(['u@h:22']);
    expect(relist).not.toHaveBeenCalled();
    w.connection.set('u@h:22', 'connected');
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('connected');
    expect(relist).toHaveBeenCalledExactlyOnceWith('u@h:22');
  });

  it('falls back to the first manager in desktop order when none is preferred', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    void acts.reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(0);
    expect(w.sent).toEqual(['smA']);
    acts.cancelHost('u@h:22');
  });

  it('stays pending past the acknowledgement until the session is usable', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    let settled = false;
    const done = acts.reconnectHost('u@h:22', 'smB').then((o) => {
      settled = true;
      return o;
    });
    await vi.advanceTimersByTimeAsync(1_000);
    // Acknowledged (the backend started an attempt), not usable.
    expect(w.sent).toEqual(['smB']);
    expect(settled).toBe(false);
    expect(acts.isReconnecting('u@h:22')).toBe(true);

    w.connection.set('u@h:22', 'connected');
    w.managers.get('smB')!.state = 'connected';
    await vi.advanceTimersByTimeAsync(1_000);
    // The link is back but smA is not yet: still pending.
    expect(settled).toBe(false);
    w.managers.get('smA')!.state = 'connected';
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('connected');
    expect(acts.isReconnecting('u@h:22')).toBe(false);
    expect(acts.view('u@h:22')).toBeUndefined();
  });

  it('a second press while one is in flight sends nothing', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    void acts.reconnectHost('u@h:22', 'smA');
    await vi.advanceTimersByTimeAsync(0);
    await expect(acts.reconnectHost('u@h:22', 'smB')).resolves.toBe('already-reconnecting');
    expect(w.sent).toEqual(['smA']);
    acts.cancelHost('u@h:22');
  });

  it('sends a straggler its own reconnect after the grace period, one at a time', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w, (id) => {
      if (id === 'smB') {
        w.connection.set('u@h:22', 'connected');
        w.managers.get('smB')!.state = 'connected';
      }
    }));
    const done = acts.reconnectHost('u@h:22', 'smB');
    await vi.advanceTimersByTimeAsync(4_000);
    expect(w.sent).toEqual(['smB']);
    await vi.advanceTimersByTimeAsync(1_200);
    expect(w.sent).toEqual(['smB', 'smA']);
    w.managers.get('smA')!.state = 'connected';
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('connected');
  });

  it('settles failed when the attempt ends without a link', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    const done = acts.reconnectHost('u@h:22', 'smA');
    await vi.advanceTimersByTimeAsync(500);
    w.managers.get('smA')!.state = 'failed';
    w.connection.set('u@h:22', 'failed');
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('failed');
    expect(acts.isReconnecting('u@h:22')).toBe(false);
  });

  it('reports a refusal and keeps its message', async () => {
    const w = twoDesktopsOneHost();
    w.refuse = new Set(['smA']);
    const acts = createHostReconnect(deps(w));
    await expect(acts.reconnectHost('u@h:22')).resolves.toBe('refused');
    expect(acts.view('u@h:22')).toEqual({ phase: 'refused', message: 'A local session does not reconnect' });
  });

  it('asks by key when no manager is on the host, and says when there is nothing to reconnect', async () => {
    const w = world();
    w.connection.set('staging', 'disconnected');
    const acts = createHostReconnect(deps(w));
    await expect(acts.reconnectHost('staging')).resolves.toBe('nothing-to-reconnect');
    expect(w.byKey).toEqual(['staging']);
    expect(w.sent).toEqual([]);
    expect(acts.view('staging')).toEqual({ phase: 'nothing-to-reconnect' });
    acts.clearOutcome('staging');
    expect(acts.view('staging')).toBeUndefined();
  });

  it('retries the failed pane connects of a host that was down at startup, and settles on their sessions', async () => {
    // A host unreachable at restore: its panes never got a session, so there is no manager to
    // reconnect and the backend has no loop to restart. Reconnect re-runs the panes' connects.
    const w = world();
    w.connection.set('u@h:22', 'failed');
    const retried: string[] = [];
    const d = deps(w);
    d.retryFailedConnectsOn = (key) => {
      retried.push(key);
      return 2;
    };
    const acts = createHostReconnect(d);
    const done = acts.reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(100);
    expect(retried).toEqual(['u@h:22']);
    expect(w.byKey).toEqual([]);
    w.connection.set('u@h:22', 'connecting');
    await vi.advanceTimersByTimeAsync(100);
    w.managers.set('smA', { key: 'u@h:22', state: 'connected' });
    w.held.push('smA');
    w.connection.set('u@h:22', 'connected');
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('connected');
  });

  it('says the host is asked for again before it sends anything, whichever way it is sent', async () => {
    // A Cancel still waiting to be confirmed would end the reconnect that starts now.
    const w = world();
    w.managers.set('smA', { key: 'u@h:22', state: 'failed' });
    const order: string[] = [];
    const d = deps(w, () => order.push('sm'));
    d.askedAgain = (key) => order.push(`again ${key}`);
    d.connectionReconnect = async () => { order.push('key'); return false; };
    const acts = createHostReconnect(d);
    const first = acts.reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(100);
    w.managers.set('smA', { key: 'u@h:22', state: 'connected' });
    await vi.advanceTimersByTimeAsync(100);
    await first;
    await acts.reconnectHost('other@h:22');
    expect(order).toEqual(['again u@h:22', 'sm', 'again other@h:22', 'key']);
  });

  it('lifts a disconnect before it retries the panes of that host', async () => {
    // The backend refuses every connect to a host the user disconnected until Reconnect reaches it.
    const w = world();
    w.connection.set('u@h:22', 'disconnected');
    const order: string[] = [];
    const d = deps(w);
    d.connectionReconnect = async () => { order.push('lift'); return false; };
    d.retryFailedConnectsOn = () => { order.push('retry'); return 1; };
    const acts = createHostReconnect(d);
    const done = acts.reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(100);
    expect(order).toEqual(['lift', 'retry']);
    w.connection.set('u@h:22', 'connected');
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.not.toBe('nothing-to-reconnect');
  });

  it('a retried pane connect that fails again settles failed', async () => {
    const w = world();
    w.connection.set('u@h:22', 'failed');
    const d = deps(w);
    d.retryFailedConnectsOn = () => 1;
    const acts = createHostReconnect(d);
    const done = acts.reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(100);
    w.connection.set('u@h:22', 'connecting');
    await vi.advanceTimersByTimeAsync(100);
    w.connection.set('u@h:22', 'failed');
    await vi.advanceTimersByTimeAsync(100);
    await expect(done).resolves.toBe('failed');
  });

  it('cancel ends the act and asks the backend to stop, for the preferred manager', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    const done = acts.reconnectHost('u@h:22', 'smB');
    await vi.advanceTimersByTimeAsync(200);
    acts.cancelHost('u@h:22', 'smB');
    await expect(done).resolves.toBe('cancelled');
    expect(w.cancels).toEqual([{ key: 'u@h:22', manager: 'smB' }]);
    expect(acts.isReconnecting('u@h:22')).toBe(false);
  });

  it('disconnect detaches the host and ends a running act without a Cancel beside it', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    const done = acts.reconnectHost('u@h:22', 'smB');
    await vi.advanceTimersByTimeAsync(200);
    await expect(acts.disconnectHost('u@h:22')).resolves.toBe(true);
    await expect(done).resolves.toBe('cancelled');
    expect(w.detached).toEqual(['u@h:22']);
    expect(w.cancels).toEqual([]);
    expect(acts.view('u@h:22')).toBeUndefined();
  });

  it('disconnect forgets a concluded outcome', async () => {
    const w = world();
    const acts = createHostReconnect(deps(w));
    await acts.reconnectHost('staging');
    expect(acts.view('staging')).toEqual({ phase: 'nothing-to-reconnect' });
    await acts.disconnectHost('staging');
    expect(acts.view('staging')).toBeUndefined();
  });

  it('gives up inside its bound', async () => {
    const w = twoDesktopsOneHost();
    const acts = createHostReconnect(deps(w));
    const done = acts.reconnectHost('u@h:22');
    await vi.advanceTimersByTimeAsync(61_000);
    await expect(done).resolves.toBe('timed-out');
  });
});
