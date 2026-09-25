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

  const reply = (result: unknown, error: unknown = null) =>
    Promise.resolve({ ok: true, value: { result, error, sessionId: 'sm-1', correlationId: 'c' } });
  const lost = () => reply(null, { kind: 'connectionUnavailable', message: 'Database connection is unavailable.', rpcCode: -32020 });

  tryRequest.mockImplementation((method: string, payload: Record<string, unknown>, options: Record<string, unknown>) => {
    calls.push({ method, payload, options });
    const id = payload.connectionId as string | undefined;
    switch (method) {
      case 'db:connect': {
        const connectionId = `conn-${next++}`;
        open.add(connectionId);
        return reply({ connectionId });
      }
      case 'db:schema':
        if (!open.has(id!)) return lost();
        return reply({ tables: [{ name: 'parity', columns: [{ name: 'id', nullable: false, primaryKey: true }] }], truncated: false });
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
    loseNextQueries: (count: number) => { failNextQueriesWithLostConnection = count; }
  };
}

// Block bodies: a hook that RETURNS the spy (mockReset returns it) is run by vitest as a cleanup.
describe('DatabaseBrowserModel', () => {
  beforeEach(() => { tryRequest.mockReset(); });

  it('connects to the named session, then loads the schema', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');

    await model.open();

    expect(daemon.methods()).toEqual(['db:connect', 'db:schema']);
    expect(daemon.calls[0].payload).toEqual({
      path: '/tmp/app.sqlite', driver: 'sqlite', accessMode: 'readOnly', sessionId: 'sm-1'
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
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');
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
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');
    await model.open();

    await model.selectTable('odd"name');

    expect(daemon.calls.at(-1)!.payload.sql).toBe('SELECT * FROM "odd""name" LIMIT 100');
    expect(model.sql).toBe('SELECT * FROM "odd""name" LIMIT 100');
    expect(model.result).not.toBeNull();
  });

  it('shows a rejected write without reconnecting', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');
    await model.open();

    await model.run('DELETE FROM parity');

    expect(model.queryError).toBe('Exactly one read-only SELECT statement is required.');
    expect(model.result).toBeNull();
    expect(daemon.methods().filter((m) => m === 'db:connect')).toHaveLength(1);
  });

  it('reconnects once, transparently, when the daemon lost the connection', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');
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
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');
    await model.open();
    daemon.loseNextQueries(2);

    await model.run('SELECT 1');

    expect(daemon.methods().filter((m) => m === 'db:connect')).toHaveLength(2);
    expect(model.queryError).toBe('Database connection is unavailable.');
  });

  it('closes the daemon connection on dispose, once', async () => {
    const daemon = fakeDaemon();
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');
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
    const model = new DatabaseBrowserModel('/tmp/app.sqlite', 'sm-1');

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
    const model = new DatabaseBrowserModel('/tmp/missing.sqlite', 'sm-1');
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
});
