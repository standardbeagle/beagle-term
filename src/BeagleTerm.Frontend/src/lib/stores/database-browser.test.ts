import { beforeEach, describe, expect, it, vi } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));

import { DatabaseBrowserModel } from './database-browser.svelte';
import { createDatabaseClient, DatabaseError, selectAllSql } from './database-client';

type Call = { method: string; payload: Record<string, unknown>; options: Record<string, unknown> };

/**
 * A stand-in for the GUI + daemon behind rpc.ts: answers every db:* request in the real reply
 * envelope (`{ result, error, sessionId, correlationId }` on `${method}:result`), holding its
 * connections the way the daemon does so a "restart" can forget them.
 */
function fakeDaemon() {
  const calls: Call[] = [];
  const open = new Set<string>();
  let next = 1;
  let failNextQueriesWithLostConnection = 0;
  /** Session-manager ids the GUI no longer resolves (their session reconnected under a new id). */
  const staleSessions = new Set<string>();
  let onStaleHit: (() => void) | undefined;
  let tables: unknown[] = [{ name: 'parity', columns: [{ name: 'id', nullable: false, primaryKey: true }] }];

  const reply = (result: unknown, error: unknown = null) =>
    Promise.resolve({ ok: true, value: { result, error, sessionId: 'sm-1', correlationId: 'c' } });
  const lost = () => reply(null, { kind: 'connectionUnavailable', message: 'Database connection is unavailable.', rpcCode: -32020 });

  tryRequest.mockImplementation((method: string, payload: Record<string, unknown>, options: Record<string, unknown>) => {
    calls.push({ method, payload, options });
    const id = payload.connectionId as string | undefined;
    if (staleSessions.has(payload.sessionId as string)) {
      onStaleHit?.();
      return reply(null, { kind: 'invalidSession', message: 'The session is no longer available.' });
    }
    switch (method) {
      case 'db:connect': {
        const connectionId = `conn-${next++}`;
        open.add(connectionId);
        return reply({ connectionId });
      }
      case 'db:schema':
        if (!open.has(id!)) return lost();
        return reply({ tables, truncated: false });
      case 'db:query': {
        if (failNextQueriesWithLostConnection > 0) {
          failNextQueriesWithLostConnection--;
          return lost();
        }
        if (!open.has(id!)) return lost();
        if (/^\s*(insert|update|delete)/i.test(payload.sql as string)) {
          return reply(null, { kind: 'requestFailed', message: 'Exactly one read-only SELECT statement is required.', rpcCode: -32602 });
        }
        return reply({ columns: [{ name: 'id' }], rows: [{ values: [{ kind: 'Integer', integerValue: '7' }] }], truncated: false });
      }
      case 'db:close':
        return reply({ closed: open.delete(id!) });
      default:
        throw new Error(`unexpected ${method}`);
    }
  });

  return {
    calls,
    open,
    methods: () => calls.map((c) => c.method),
    restart: () => open.clear(),
    loseNextQueries: (count: number) => { failNextQueriesWithLostConnection = count; },
    /** `onHit` runs when a request names the stale id — e.g. the store re-pointing mid-flight. */
    staleSession: (sessionManagerId: string, onHit?: () => void) => {
      staleSessions.add(sessionManagerId);
      onStaleHit = onHit;
    },
    setTables: (next: unknown[]) => { tables = next; }
  };
}

// Block bodies: a hook that RETURNS the spy (mockReset returns it) is run by vitest as a cleanup.
describe('DatabaseBrowserModel', () => {
  beforeEach(() => { tryRequest.mockReset(); });

  it('connects to the named session, then loads the schema', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');

    await model.open();

    expect(daemon.methods()).toEqual(['db:connect', 'db:schema']);
    expect(daemon.calls[0].payload).toEqual({
      path: '/work/app.sqlite', driver: 'sqlite', accessMode: 'readOnly', sessionId: 'sm-1'
    });
    expect(daemon.calls[1].payload).toEqual({ connectionId: 'conn-1', sessionId: 'sm-1' });
    expect(model.connectionId).toBe('conn-1');
    expect(model.schema?.tables.map((t) => t.name)).toEqual(['parity']);
    expect(model.loading).toBe(false);
    expect(model.error).toBeNull();
  });

  it('routes a local browser without a session id', async () => {
    const daemon = fakeDaemon();
    await new DatabaseBrowserModel('C:\\data\\app.db', null).open();

    expect(daemon.calls[0].payload).not.toHaveProperty('sessionId');
  });

  it('runs a query on the open connection and reads the reply envelope itself', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();

    await model.run('SELECT id FROM parity');

    const query = daemon.calls.at(-1)!;
    expect(query.method).toBe('db:query');
    expect(query.payload).toMatchObject({ connectionId: 'conn-1', sql: 'SELECT id FROM parity' });
    // The error KIND decides reconnect-or-show, so rpc.ts must not flatten it into a rejection.
    expect(query.options).toMatchObject({ errorField: false });
    expect(model.result?.rows[0].values[0].integerValue).toBe('7');
    expect(model.queryError).toBeNull();
  });

  it('browses a table by selecting its first rows, quoting the name', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();

    await model.selectTable('odd"name');

    expect(daemon.calls.at(-1)!.payload.sql).toBe('SELECT * FROM "odd""name" LIMIT 100');
    expect(model.sql).toBe('SELECT * FROM "odd""name" LIMIT 100');
    expect(model.result).not.toBeNull();
  });

  it('shows a rejected write without reconnecting', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();

    await model.run('DELETE FROM parity');

    expect(model.queryError).toBe('Exactly one read-only SELECT statement is required.');
    expect(model.result).toBeNull();
    expect(daemon.methods().filter((m) => m === 'db:connect')).toHaveLength(1);
  });

  it('reconnects once, transparently, when the daemon lost the connection', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();
    daemon.restart();

    await model.run('SELECT 1');

    expect(daemon.methods()).toEqual(['db:connect', 'db:schema', 'db:query', 'db:connect', 'db:query']);
    expect(model.connectionId).toBe('conn-2');
    expect(model.queryError).toBeNull();
    expect(model.result).not.toBeNull();
  });

  it('reconnects only once: a second loss is shown, not retried forever', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();
    daemon.loseNextQueries(2);

    await model.run('SELECT 1');

    expect(daemon.methods().filter((m) => m === 'db:connect')).toHaveLength(2);
    expect(model.queryError).toBe('Database connection is unavailable.');
  });

  it('reads the session at every request, so a reconnect re-routes the browser', async () => {
    const daemon = fakeDaemon();
    let current = 'sm-1';
    const model = new DatabaseBrowserModel('/work/app.sqlite', () => current);
    await model.open();

    current = 'sm-2';   // the owner process's session reconnected under a new id
    await model.run('SELECT 1');
    model.dispose();
    await Promise.resolve();

    expect(daemon.calls.map((c) => [c.method, c.payload.sessionId])).toEqual([
      ['db:connect', 'sm-1'], ['db:schema', 'sm-1'], ['db:query', 'sm-2'], ['db:close', 'sm-2']
    ]);
    expect(model.sessionManagerId).toBe('sm-2');
    expect(model.queryError).toBeNull();
  });

  it('reconnects on invalidSession against the re-resolved session and retries once', async () => {
    const daemon = fakeDaemon();
    let current = 'sm-1';
    const model = new DatabaseBrowserModel('/work/app.sqlite', () => current);
    await model.open();
    // The GUI already dropped sm-1; the store re-points the owner while the query is in flight.
    daemon.staleSession('sm-1', () => { current = 'sm-2'; });

    await model.run('SELECT 1');

    expect(daemon.calls.slice(2).map((c) => [c.method, c.payload.sessionId])).toEqual([
      ['db:query', 'sm-1'], ['db:connect', 'sm-2'], ['db:query', 'sm-2']
    ]);
    expect(daemon.calls.at(-1)!.payload.connectionId).toBe('conn-2');
    expect(model.connectionId).toBe('conn-2');
    expect(model.queryError).toBeNull();
    expect(model.result).not.toBeNull();
  });

  it('shows a second consecutive invalidSession instead of retrying again', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', () => 'sm-1');
    await model.open();
    daemon.staleSession('sm-1');   // nothing re-points it: no owner to resolve through

    await model.run('SELECT 1');

    expect(daemon.methods().slice(2)).toEqual(['db:query', 'db:connect']);
    expect(model.queryError).toBe('The session is no longer available.');
    expect(model.result).toBeNull();
  });

  it('browses a table wider than the column cap by the columns the schema described', async () => {
    const daemon = fakeDaemon();
    daemon.setTables([{
      name: 'wi"de',
      columns: [{ name: 'a', nullable: true, primaryKey: false }, { name: 'b"c', nullable: true, primaryKey: false }],
      columnsTruncated: true
    }]);
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();

    await model.selectTable('wi"de');

    expect(daemon.calls.at(-1)!.payload.sql).toBe('SELECT "a", "b""c" FROM "wi""de" LIMIT 100');
  });

  it('hands back the connection to close on page unload, and forgets it', async () => {
    fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', () => 'sm-3');
    await model.open();

    expect(model.abandonConnection()).toEqual({ connectionId: 'conn-1', sessionManagerId: 'sm-3' });
    expect(model.connectionId).toBeNull();
    expect(model.abandonConnection()).toBeNull();
  });

  it('closes the daemon connection on dispose, once', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');
    await model.open();

    model.dispose();
    model.dispose();
    await Promise.resolve();

    const closes = daemon.calls.filter((c) => c.method === 'db:close');
    expect(closes).toHaveLength(1);
    expect(closes[0].payload).toEqual({ connectionId: 'conn-1', sessionId: 'sm-1' });
    expect(daemon.open.size).toBe(0);
  });

  it('closes a connection that arrives after the browser was disposed', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/work/app.sqlite', 'sm-1');

    const opening = model.open();
    model.dispose();
    await opening;
    await Promise.resolve();

    expect(daemon.methods()).toEqual(['db:connect', 'db:close']);
    expect(daemon.open.size).toBe(0);
    expect(model.schema).toBeNull();
  });

  it('surfaces a failed connect as the browser error, and retries on open()', async () => {
    fakeDaemon();
    const model = new DatabaseBrowserModel('/work/missing.sqlite', 'sm-1');
    tryRequest.mockResolvedValueOnce({
      ok: true,
      value: { result: null, error: { kind: 'requestFailed', message: 'An absolute path to an existing regular SQLite file and read-only mode are required.' } }
    });

    await model.open();
    expect(model.error).toMatch(/existing regular SQLite file/);
    expect(model.connectionId).toBeNull();

    await model.open();
    expect(model.error).toBeNull();
    expect(model.schema).not.toBeNull();
  });
});

describe('createDatabaseClient', () => {
  beforeEach(() => { tryRequest.mockReset(); });

  it('turns an rpc-layer failure into a DatabaseError carrying its code', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'timeout', message: 'db:query: no reply' } });

    const failure = await createDatabaseClient('sm-1').query('conn-1', 'SELECT 1').catch((e) => e);

    expect(failure).toBeInstanceOf(DatabaseError);
    expect(failure.kind).toBe('timeout');
    expect(failure.connectionLost).toBe(false);
  });

  it('builds the table query with an escaped identifier', () => {
    expect(selectAllSql('plain')).toBe('SELECT * FROM "plain" LIMIT 100');
    expect(selectAllSql('a"b', 5)).toBe('SELECT * FROM "a""b" LIMIT 5');
  });

  it('builds an explicit, quoted column list when given columns', () => {
    expect(selectAllSql('t', 100, ['x', 'y"z'])).toBe('SELECT "x", "y""z" FROM "t" LIMIT 100');
    expect(selectAllSql('t', 100, [])).toBe('SELECT * FROM "t" LIMIT 100');
  });

  it('classifies invalidSession as retryable, like a lost connection', () => {
    const stale = new DatabaseError('invalidSession', 'gone');
    expect(stale.sessionLost).toBe(true);
    expect(stale.retryable).toBe(true);
    expect(new DatabaseError('connectionUnavailable', 'gone').retryable).toBe(true);
    expect(new DatabaseError('requestFailed', 'no').retryable).toBe(false);
  });
});
