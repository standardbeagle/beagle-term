import { flushSync } from 'svelte';
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';
import type {
  DatabaseConnectResult,
  DatabaseQueryResult,
  DatabaseReply,
  DatabaseSchema
} from '$lib/types/database';
import { DATABASE_ACCESS_READ_ONLY, DATABASE_DRIVER_SQLITE } from '$lib/types/database';

type Operation = 'connect' | 'query' | 'schema';

/**
 * Read-only SQLite browsing for one session.
 *
 * Correlation, the silence deadline, and the disconnect fail-fast all come from `rpc.ts`; this
 * store only owns the view state. The hand-rolled `pending` map it used to keep had **no deadline
 * at all**, so a lost reply left the widget spinning forever — and it was matching replies the
 * backend has never sent (see the note in `$lib/types/database`).
 */
export function createDatabaseStore(sessionId: string) {
  let connectionId = $state<string | null>(null);
  let result = $state<DatabaseQueryResult | null>(null);
  let schema = $state<DatabaseSchema | null>(null);
  let loading = $state<Operation | null>(null);
  let error = $state<string | null>(null);
  let disposed = false;

  function updateState(update: () => void) {
    let applied = false;
    // Svelte server runtime intentionally ignores the callback; keep the store testable
    // without DOM state.
    flushSync(() => {
      applied = true;
      update();
    });
    if (!applied) update();
  }

  /**
   * Runs one operation and folds both failure channels — the transport-level `RpcOutcome` and the
   * capability-level `error` field the server puts inside a successful reply — into one place, so
   * no caller can accidentally treat a structured failure as data.
   */
  async function run<TResult>(
    operation: Operation,
    method: string,
    payload: Record<string, unknown>,
    apply: (value: TResult) => void
  ): Promise<void> {
    updateState(() => {
      loading = operation;
      error = null;
    });

    const outcome: RpcOutcome<DatabaseReply<TResult>> = await tryRequest<DatabaseReply<TResult>>(
      method,
      { sessionId, ...payload },
      { resultTypes: [`${method}:result`] }
    );

    // A store disposed mid-flight must not resurrect its own state.
    if (disposed) return;

    if (!outcome.ok) {
      updateState(() => {
        loading = null;
        error = outcome.error.message;
      });
      return;
    }

    const value = outcome.value.result;
    if (value === null || value === undefined) {
      updateState(() => {
        loading = null;
        error = `${method} returned no result`;
      });
      return;
    }

    updateState(() => {
      apply(value);
      loading = null;
      error = null;
    });
  }

  /** `path` must be absolute — `DbConnectRequest` rejects a relative one on the host. */
  function connect(path: string): Promise<void> {
    return run<DatabaseConnectResult>(
      'connect',
      'db:connect',
      { path, driver: DATABASE_DRIVER_SQLITE, accessMode: DATABASE_ACCESS_READ_ONLY },
      (value) => {
        connectionId = value.connectionId;
        result = null;
        schema = null;
      }
    );
  }

  function query(sql: string): Promise<void> {
    if (!connectionId) return Promise.resolve();
    const id = connectionId;
    return run<DatabaseQueryResult>('query', 'db:query', { connectionId: id, sql }, (value) => {
      result = value;
    });
  }

  function loadSchema(): Promise<void> {
    if (!connectionId) return Promise.resolve();
    const id = connectionId;
    return run<DatabaseSchema>('schema', 'db:schema', { connectionId: id }, (value) => {
      schema = value;
    });
  }

  /**
   * Local only, deliberately. There is no `db.detach` capability: the server owns the connection
   * lifetime and reaps it with the session. The store used to send a `db:detach` message that no
   * handler was registered for, so it produced a generic `error` reply and nothing else.
   */
  function detach(): void {
    updateState(() => {
      connectionId = null;
      result = null;
      schema = null;
      loading = null;
      error = null;
    });
  }

  function dispose(): void {
    disposed = true;
    detach();
  }

  return {
    get connectionId() {
      return connectionId;
    },
    get result() {
      return result;
    },
    get schema() {
      return schema;
    },
    get loading() {
      return loading;
    },
    get error() {
      return error;
    },
    connect,
    query,
    loadSchema,
    detach,
    dispose
  };
}
