import { describe, it, expect, beforeEach, vi } from 'vitest';

// The listing is asked over rpc.ts; the connect that triggers it arrives on the bus.
const handlers = new Map<string, (payload: unknown) => void>();
vi.mock('./messages', () => ({
  on: (type: string, handler: (payload: unknown) => void) => {
    handlers.set(type, handler);
    return () => handlers.delete(type);
  },
  send: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  discardQueued: vi.fn()
}));

const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...args: unknown[]) => tryRequest(...args) }));

const { processActivity } = await import('./process-activity.svelte');
const { hostLinks } = await import('./host-links.svelte');

/** A reply the test settles when it chooses, so a push can land while the listing is in flight. */
function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}

const claudeRow = (processId: string, extra: Record<string, unknown> = {}) => ({
  processId, sessionManagerId: 'sm-buildhost2', state: 'idle', agent: 'claude',
  title: 'Fix the label bug', project: { key: 'origin:x/track', name: 'track' }, ...extra
});

describe('processActivity seeding from process:listActivity', () => {
  beforeEach(() => {
    processActivity.reset();
    tryRequest.mockReset();
  });

  it('a page that heard no push learns each terminal\'s agent and title when its host connects', async () => {
    // The daemon pushes once per state per client, and the client (the GUI backend's bridge) outlives
    // a page: a reloaded page is never pushed an idle agent's state again, and its row lost the label.
    tryRequest.mockResolvedValue({ ok: true, value: { processes: [claudeRow('p-track'), claudeRow('p-agnt')] } });
    hostLinks.start();
    handlers.get('host:linked')?.({ sessionManagerId: 'host:buildhost2', connectionKey: 'buildhost2', epoch: 1 });
    await vi.waitFor(() => expect(processActivity.get('p-agnt')).toBeDefined());

    expect(tryRequest).toHaveBeenCalledWith('process:listActivity', { sessionManagerId: 'host:buildhost2' });
    expect(processActivity.get('p-track')).toMatchObject({ state: 'idle', agent: 'claude', title: 'Fix the label bug' });
    expect(processActivity.statusCell('p-agnt')?.state).toBe('idle');
  });

  it('a reloaded page ages a terminal from the daemon\'s time, not from the load', async () => {
    const hourAgo = Date.now() - 3_600_000;
    tryRequest.mockResolvedValue({ ok: true, value: { processes: [claudeRow('p1', { state: 'needs-input', stateSince: hourAgo })] } });
    await processActivity.seed('sm-buildhost2');
    expect(processActivity.statusCell('p1')).toEqual({ state: 'needs-input', since: hourAgo, agent: 'claude' });
  });

  it('never replaces what a push already said', async () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input', agent: 'claude', evidence: 'Allow?' });
    tryRequest.mockResolvedValue({ ok: true, value: { processes: [claudeRow('p1', { state: 'working' })] } });
    await processActivity.seed('sm-buildhost2');
    expect(processActivity.get('p1')).toMatchObject({ state: 'needs-input', evidence: 'Allow?' });
  });

  it('a page that was away for a clear, or for the ask after it, learns it from the listing; a newer push still wins', async () => {
    const asks = (ask: number, cleared: boolean) => ({ state: 'needs-input', attention: { ask, cleared, ignored: false } });
    const list = (ask: number, cleared: boolean) =>
      tryRequest.mockResolvedValue({ ok: true, value: { processes: [claudeRow('p1', asks(ask, cleared))] } });
    processActivity.apply({ processId: 'p1', agent: 'claude', ...asks(1, false) });

    list(1, true);
    await processActivity.seed('sm-buildhost2');
    expect(processActivity.get('p1')?.state).toBe('idle');

    list(2, false);
    await processActivity.seed('sm-buildhost2');
    expect(processActivity.get('p1')?.state).toBe('needs-input');

    const reply = deferred<unknown>();
    tryRequest.mockReturnValue(reply.promise);
    const seeding = processActivity.seed('sm-buildhost2');
    processActivity.apply({ processId: 'p1', agent: 'claude', ...asks(2, true) });
    reply.resolve({ ok: true, value: { processes: [claudeRow('p1', asks(2, false))] } });
    await seeding;
    expect(processActivity.get('p1')?.state).toBe('idle');
  });

  it('a push or an exit that lands while the listing is in flight wins over the older listing', async () => {
    const reply = deferred<unknown>();
    tryRequest.mockReturnValue(reply.promise);
    const seeding = processActivity.seed('sm-buildhost2');

    processActivity.apply({ processId: 'p-pushed', state: 'working', agent: 'claude' });
    // Told it is gone (state unknown) after the request went out: a stale row must not bring it back.
    processActivity.apply({ processId: 'p-gone', state: 'idle', agent: 'claude' });
    processActivity.apply({ processId: 'p-gone', state: 'unknown' });

    reply.resolve({ ok: true, value: { processes: [claudeRow('p-pushed'), claudeRow('p-gone'), claudeRow('p-new')] } });
    await seeding;

    expect(processActivity.get('p-pushed')?.state).toBe('working');
    expect(processActivity.get('p-gone')).toBeUndefined();
    expect(processActivity.get('p-new')?.agent).toBe('claude');
  });

  it('a host whose daemon has no listing changes nothing', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'unknown method' } });
    await processActivity.seed('sm-old');
    expect(processActivity.get('p-track')).toBeUndefined();
  });

  it('asks a host once at a time, however many of its tabs connect together', async () => {
    const reply = deferred<unknown>();
    tryRequest.mockReturnValue(reply.promise);
    const first = processActivity.seed('sm-buildhost2');
    void processActivity.seed('sm-buildhost2');
    void processActivity.seed('sm-buildhost2');
    expect(tryRequest).toHaveBeenCalledTimes(1);
    reply.resolve({ ok: true, value: { processes: [] } });
    await first;
  });
});
