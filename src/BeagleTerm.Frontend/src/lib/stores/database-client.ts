/**
 * The typed `db:*` client: four methods over `$lib/stores/rpc`, nothing else.
 *
 * `rpc.ts` owns the correlation id, the silence deadline (restarted by `rpc:progress`), the
 * disconnect sweep and the abort. What this adds is the reply envelope: every `db:*` answer is
 * `{ result, error: { kind, message, rpcCode } | null }` on `${method}:result`, and the caller
 * needs the error's KIND, not just its text — `connectionUnavailable` / `invalidSession` mean
 * "reconnect with the path you still have", anything else means "show the message". So the requests run with
 * `errorField: false` and the envelope is unpacked here.
 */

import { tryRequest } from '$lib/stores/rpc';
import {
  DATABASE_ACCESS_READ_ONLY,
  DATABASE_CONNECTION_UNAVAILABLE,
  DATABASE_DRIVER_SQLITE,
  DATABASE_INVALID_SESSION,
  type DatabaseCloseResult,
  type DatabaseConnectResult,
  type DatabaseQueryResult,
  type DatabaseReply,
  type DatabaseSchema
} from '$lib/types/database';

export class DatabaseError extends Error {
  /** A `DbProxyErrorKinds` value from the backend, or the rpc layer's failure code. */
  readonly kind: string;
  readonly rpcCode: number | null;

  constructor(kind: string, message: string, rpcCode: number | null = null) {
    super(message);
    this.name = 'DatabaseError';
    this.kind = kind;
    this.rpcCode = rpcCode;
  }

  /** The connection is gone (closed, idle-swept, or lost with a daemon restart); reconnect. */
  get connectionLost(): boolean {
    return this.kind === DATABASE_CONNECTION_UNAVAILABLE;
  }

  /** The session-manager id no longer resolves (its session reconnected under a new id). */
  get sessionLost(): boolean {
    return this.kind === DATABASE_INVALID_SESSION;
  }

  /** Worth one reconnect + retry against the path and the CURRENT session. */
  get retryable(): boolean {
    return this.connectionLost || this.sessionLost;
  }
}

/**
 * Where a client's requests route: a session-manager id, null for the GUI's local session, or a
 * function read at every call. A session-manager id is minted per connect, so a long-lived client
 * resolves it from its durable owner rather than keeping the one it started with.
 */
export type DatabaseSessionSource = string | null | (() => string | null);

export function resolveDatabaseSession(source: DatabaseSessionSource): string | null {
  return typeof source === 'function' ? source() : source;
}

export interface DatabaseClient {
  connect(path: string): Promise<string>;
  schema(connectionId: string): Promise<DatabaseSchema>;
  query(connectionId: string, sql: string, maxRows?: number): Promise<DatabaseQueryResult>;
  close(connectionId: string): Promise<boolean>;
}

export interface DatabaseClientOptions {
  /** Aborts every in-flight request of this client (rpc code `aborted`). */
  signal?: AbortSignal;
}

/**
 * A client bound to one session. `sessionManagerId` is the owning session-manager id — the one
 * `RequestIds.RoutingSessionId` resolves, sent as `sessionId` like every `db:*` caller does; null
 * routes to the GUI's local session. Given a function, it is re-read on every request.
 */
export function createDatabaseClient(
  session: DatabaseSessionSource,
  options: DatabaseClientOptions = {}
): DatabaseClient {
  async function call<T>(method: string, payload: Record<string, unknown>): Promise<T> {
    const sessionManagerId = resolveDatabaseSession(session);
    const outcome = await tryRequest<DatabaseReply<T>>(
      method,
      sessionManagerId ? { ...payload, sessionId: sessionManagerId } : payload,
      { errorField: false, signal: options.signal }
    );
    if (!outcome.ok) {
      // timeout / disconnected / aborted / backend — the rpc layer's own failure codes.
      throw new DatabaseError(outcome.error.code, outcome.error.message);
    }
    const reply = outcome.value;
    if (reply?.error) {
      throw new DatabaseError(reply.error.kind ?? 'requestFailed',
        reply.error.message || `${method} failed`, reply.error.rpcCode ?? null);
    }
    if (reply?.result == null) throw new DatabaseError('malformedResponse', `${method} returned no result`);
    return reply.result;
  }

  return {
    async connect(path) {
      const result = await call<DatabaseConnectResult>('db:connect', {
        path,
        driver: DATABASE_DRIVER_SQLITE,
        accessMode: DATABASE_ACCESS_READ_ONLY
      });
      return result.connectionId;
    },
    schema: (connectionId) => call<DatabaseSchema>('db:schema', { connectionId }),
    query: (connectionId, sql, maxRows) =>
      call<DatabaseQueryResult>('db:query', maxRows ? { connectionId, sql, maxRows } : { connectionId, sql }),
    async close(connectionId) {
      const result = await call<DatabaseCloseResult>('db:close', { connectionId });
      return result.closed;
    }
  };
}

/**
 * `SELECT * FROM "<table>" LIMIT 100`, the name quoted as an SQL identifier (`"` doubled).
 *
 * With `columns`, the projection is that explicit list (each quoted the same way) instead of `*`.
 * The daemon refuses a query returning more than `DATABASE_MAX_COLUMNS` columns, so browsing a
 * table whose schema came back `columnsTruncated` names the columns it was given.
 */
export function selectAllSql(table: string, limit = 100, columns?: readonly string[]): string {
  const projection = columns && columns.length > 0 ? columns.map(quoteIdentifier).join(', ') : '*';
  return `SELECT ${projection} FROM ${quoteIdentifier(table)} LIMIT ${limit}`;
}

function quoteIdentifier(name: string): string {
  return `"${name.split('"').join('""')}"`;
}
