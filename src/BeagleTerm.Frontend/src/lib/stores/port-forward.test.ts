import { describe, it, expect, vi, beforeEach } from 'vitest';

const handlers = new Map<string, (payload: any) => void>();
const sent: { type: string; payload: any }[] = [];

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push({ type, payload }); },
  on: (type: string, handler: (payload: any) => void) => {
    handlers.set(type, handler);
    return () => { handlers.delete(type); };
  },
}));

// The store wraps its mutations in flushSync(fn), which the server build vitest resolves to does
// not call (flush-sync rule). Run the callback so the store's state actually changes here.
vi.mock('svelte', async (original) => ({
  ...(await original<typeof import('svelte')>()),
  flushSync: (fn?: () => void) => { fn?.(); },
}));

const { showToast } = vi.hoisted(() => ({ showToast: vi.fn() }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast } }));

const { portForwardStore } = await import('./port-forward.svelte');

function emit(type: string, payload: unknown) {
  handlers.get(type)!(payload);
}

describe('portForwardStore watch lifetime', () => {
  beforeEach(() => {
    portForwardStore.initialize();
    sent.length = 0;
  });

  it('a disconnected session stops being watched and its ports are forgotten', () => {
    emit('sm:connected', { sessionManagerId: 'sm-a' });
    emit('sm:connected', { sessionManagerId: 'sm-b' });
    emit('forward:detected', {
      sessionManagerId: 'sm-a', host: 'box', remotePort: 3000, protocol: 'tcp', policy: 'ask', active: false,
    });
    emit('forward:detected', {
      sessionManagerId: 'sm-b', host: 'box', remotePort: 8080, protocol: 'tcp', policy: 'ask', active: false,
    });
    expect(portForwardStore.forwards).toHaveLength(2);
    expect(portForwardStore.prompts).toHaveLength(2);
    sent.length = 0;

    emit('sm:disconnected', { sessionManagerId: 'sm-a' });

    expect(sent).toEqual([{ type: 'forward:unwatch', payload: { sessionManagerId: 'sm-a' } }]);
    expect(portForwardStore.forwards.map((f) => f.sessionManagerId)).toEqual(['sm-b']);
    expect(portForwardStore.prompts.map((p) => p.sessionManagerId)).toEqual(['sm-b']);
  });

  it('a session that reconnects under the same id is watched again', () => {
    emit('sm:connected', { sessionManagerId: 'sm-a' });
    emit('sm:disconnected', { sessionManagerId: 'sm-a' });
    sent.length = 0;

    portForwardStore.ensureWatching('sm-a');

    expect(sent).toEqual([{ type: 'forward:watch', payload: { sessionManagerId: 'sm-a' } }]);
  });

  it('a retained disconnect keeps watching: the daemon kept the manager', () => {
    emit('sm:connected', { sessionManagerId: 'sm-a' });
    sent.length = 0;
    emit('sm:disconnected', { sessionManagerId: 'sm-a', retained: true });
    expect(sent).toEqual([]);
  });

  it('a session retired with its replaced daemon stops being watched and its ports are forgotten', () => {
    emit('sm:connected', { sessionManagerId: 'sm-a' });
    emit('forward:detected', {
      sessionManagerId: 'sm-a', host: 'box', remotePort: 3000, protocol: 'tcp', policy: 'ask', active: false,
    });
    sent.length = 0;
    emit('sm:retired', { sessionManagerId: 'sm-a', reason: 'daemon-restarted' });
    expect(sent).toEqual([{ type: 'forward:unwatch', payload: { sessionManagerId: 'sm-a' } }]);
    expect(portForwardStore.forwards).toEqual([]);
    expect(portForwardStore.prompts).toEqual([]);
  });

  it('a disconnect for a session never watched sends nothing', () => {
    emit('sm:disconnected', { sessionManagerId: 'sm-unknown' });
    expect(sent).toEqual([]);
  });
});

describe('portForwardStore refused forwards', () => {
  beforeEach(() => {
    portForwardStore.initialize();
    showToast.mockClear();
  });

  it('tells the user when a forward is refused, instead of only the console', () => {
    emit('forward:error', { sessionManagerId: 'sm-a', remotePort: 3000, error: 'address already in use' });

    expect(showToast).toHaveBeenCalledWith(
      'Port forward refused',
      'Port 3000 could not be forwarded: address already in use',
      'warning',
      // The origin is what lets the toast go to the tab that holds this connection.
      { groupKey: 'forward:error:sm-a:3000', origin: { sessionManagerId: 'sm-a' } }
    );
  });

  it('names the connection when forwarding is unavailable altogether', () => {
    emit('forward:error', { sessionManagerId: 'sm-a', error: 'connection not ready for port forwarding' });

    expect(showToast).toHaveBeenCalledWith(
      'Port forward refused',
      'Port forwarding is unavailable: connection not ready for port forwarding',
      'warning',
      { groupKey: 'forward:error:sm-a:', origin: { sessionManagerId: 'sm-a' } }
    );
  });
});

describe('portForwardStore open in browser', () => {
  beforeEach(() => {
    portForwardStore.initialize();
  });

  it.each([
    [5173, undefined, true],
    [8080, 'HTTP-Alt', true],
    [5432, 'PostgreSQL', false],
  ])('port %i with service %s is offered to the browser: %s', (remotePort, serviceName, offered) => {
    emit('sm:connected', { sessionManagerId: 'sm-a' });
    emit('forward:detected', {
      sessionManagerId: 'sm-a', host: 'box', remotePort, protocol: 'tcp', processName: 'node', serviceName, policy: 'ask', active: false,
    });
    const entry = portForwardStore.forwards.find((f) => f.remotePort === remotePort)!;
    expect(portForwardStore.isWeb(entry)).toBe(offered);
  });
});
