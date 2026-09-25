/**
 * Wire types for the `db:*` capability.
 *
 * These mirror `BeagleTerm.Capabilities/DbContracts.cs` field for field. The one caller is
 * `stores/database-client.ts`, which issues `db:connect` / `db:schema` / `db:query` / `db:close`
 * through `$lib/stores/rpc` and reads the `{ result, error, sessionId, correlationId }` reply; the
 * `DatabaseBrowser` overlay (`/db <path>`, or a directory listing's "Database" action) drives it.
 * `components/database/DatabaseResult` / `DatabaseSchema` only render what it returns. The message
 * type maps in `stores/messages.ts` key these payloads by type.
 *
 * There is deliberately no protocol-inventing store in between. The one that used to sit here
 * (`stores/database.svelte.ts`) described a protocol — `db:connected`, `db:result`,
 * `db:detached`, `db:error`, a `connection` string, a `handle`, `columns: string[]` — that no
 * backend has ever spoken, and nothing caught it because its only consumer was a unit test that
 * mocked the bus with the store's own vocabulary on both sides. Keep these types bound to the
 * C# contracts, not to a frontend-side idea of them.
 */

/** Mirrors `DbBlob`. `byteLength` is the real size; `base64` may be a truncated prefix. */
export interface DatabaseBlob {
  base64: string;
  byteLength: number;
  truncated: boolean;
}

/**
 * A single cell. Mirrors `DbScalar`, which is a flat record with a `kind` tag and one populated
 * typed field — not a discriminated union with per-kind field names.
 *
 * `kind` is typed as a plain string because `DbScalarKind` carries its own
 * `JsonStringEnumConverter` with no naming policy, so the exact casing on the wire depends on a
 * serializer detail rather than on this contract. Read it through {@link scalarKind}.
 */
export interface DatabaseScalar {
  kind: string;
  textValue?: string | null;
  /**
   * A REAL cell. JSON has no spelling for the non-finite doubles SQLite can hold, so the daemon
   * serializes them as the strings `"Infinity"`, `"-Infinity"` and `"NaN"`
   * (`JsonNumberHandling.AllowNamedFloatingPointLiterals`); every finite value is a JSON number.
   */
  realValue?: DatabaseRealValue | null;
  integerValue?: string | null;
  blobValue?: DatabaseBlob | null;
  /**
   * Present (true) only when `textValue` is a prefix of a longer TEXT value: the daemon returns at
   * most `DbContractLimits.MaxTextBytes` UTF-8 bytes of a cell, cut on a character boundary.
   */
  textTruncated?: boolean;
  /**
   * The full value's SOURCE byte length as SQLite stores it; present only with `textTruncated`.
   * When the stored bytes are not valid UTF-8 the decoded `textValue` prefix carries U+FFFD
   * replacements, so re-encoding it gives a length that is not comparable to this one.
   */
  textByteLength?: number | null;
}

/** A REAL cell's value: a JSON number, or the named literal for a non-finite double. */
export type DatabaseRealValue = number | 'Infinity' | '-Infinity' | 'NaN';

export type DatabaseScalarKind = 'null' | 'text' | 'real' | 'integer' | 'blob';

/** Case-insensitive read of a cell tag. Unknown tags fall back to `null` (rendered as NULL). */
export function scalarKind(value: DatabaseScalar): DatabaseScalarKind {
  switch (value.kind?.toLowerCase()) {
    case 'text':
      return 'text';
    case 'real':
      return 'real';
    case 'integer':
      return 'integer';
    case 'blob':
      return 'blob';
    default:
      return 'null';
  }
}

/** Mirrors `DbColumn`. */
export interface DatabaseColumn {
  name: string;
  declaredType?: string | null;
}

/** Mirrors `DbRow`. */
export interface DatabaseRow {
  values: DatabaseScalar[];
}

/** Mirrors `DbQueryResult`. */
export interface DatabaseQueryResult {
  columns: DatabaseColumn[];
  rows: DatabaseRow[];
  truncated: boolean;
}

/** Mirrors `DbSchemaColumn`. */
export interface DatabaseColumnSchema {
  name: string;
  declaredType?: string | null;
  nullable: boolean;
  primaryKey: boolean;
  /** Explicitly nullable: the contract distinguishes "no default" from a defaulted column. */
  defaultValue?: string | null;
}

/**
 * `DbContractLimits.MaxColumns`: the most columns the daemon describes for one table, and the most
 * a query may return (a wider query is refused, not truncated).
 */
export const DATABASE_MAX_COLUMNS = 256;

/** Mirrors `DbTable`. */
export interface DatabaseTableSchema {
  name: string;
  /** At most {@link DATABASE_MAX_COLUMNS}; see `columnsTruncated`. */
  columns: DatabaseColumnSchema[];
  /**
   * Present (true) only when the table has more than {@link DATABASE_MAX_COLUMNS} columns and
   * `columns` holds just the first of them.
   */
  columnsTruncated?: boolean;
}

/** Mirrors `DbSchemaResult`. */
export interface DatabaseSchema {
  tables: DatabaseTableSchema[];
  truncated: boolean;
}

/** Mirrors `DbConnectResult`. The server names it a connectionId, so we do too. */
export interface DatabaseConnectResult {
  connectionId: string;
}

/** Mirrors `DbCloseResult`. False for an id this client does not hold (closing twice is harmless). */
export interface DatabaseCloseResult {
  closed: boolean;
}

/**
 * `DbProxyErrorKinds.ConnectionUnavailable`: the connection id is closed, idle-swept (10 min), or
 * was lost with a daemon restart. A caller that still has the path reconnects.
 */
export const DATABASE_CONNECTION_UNAVAILABLE = 'connectionUnavailable';

/**
 * `DbProxyErrorKinds.InvalidSession`: the GUI could not resolve the request's session-manager id,
 * typically a stale one after that session reconnected under a new id. A caller that can
 * re-resolve its session reconnects against the current id.
 */
export const DATABASE_INVALID_SESSION = 'invalidSession';

/**
 * Mirrors `DbProxyError`. `kind` is one of the `DbProxyErrorKinds` constants; it is deliberately
 * typed as a string rather than a union so a new server-side kind degrades to "some failure"
 * instead of a type error at the boundary.
 */
export interface DatabaseFailure {
  kind: string;
  message: string;
  rpcCode?: number | null;
}

/** Only read-only sqlite is supported server-side; both are validated in `DbConnectRequest`. */
export const DATABASE_DRIVER_SQLITE = 'sqlite';
export const DATABASE_ACCESS_READ_ONLY = 'readOnly';

/**
 * `sessionId` is a SESSION-MANAGER id (the `db:*` / `git:*` / `file:*` naming quirk —
 * `RequestIds.RoutingSessionId`). Omitted, the GUI routes to its local session.
 */
export interface DatabaseRequestMap {
  'db:connect': {
    sessionId?: string;
    /** Absolute host path. `DbConnectRequest` rejects a relative one. */
    path: string;
    driver?: string;
    accessMode?: string;
  };
  'db:query': { sessionId?: string; connectionId: string; sql: string; maxRows?: number };
  'db:schema': { sessionId?: string; connectionId: string };
  'db:close': { sessionId?: string; connectionId: string };
}

/** Every reply shares this envelope; `result` is null exactly when `error` is set. */
export interface DatabaseReply<TResult> {
  sessionId: string;
  correlationId: string;
  result: TResult | null;
  error: DatabaseFailure | null;
}

export interface DatabaseResponseMap {
  'db:connect:result': DatabaseReply<DatabaseConnectResult>;
  'db:query:result': DatabaseReply<DatabaseQueryResult>;
  'db:schema:result': DatabaseReply<DatabaseSchema>;
  'db:close:result': DatabaseReply<DatabaseCloseResult>;
}

export type DatabaseRequestType = keyof DatabaseRequestMap;
export type DatabaseResponseType = keyof DatabaseResponseMap;
