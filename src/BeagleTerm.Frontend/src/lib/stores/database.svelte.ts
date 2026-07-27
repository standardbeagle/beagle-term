import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import type { DatabaseFailure, DatabaseQueryResult, DatabaseSchema } from '$lib/types/database';

type Operation = 'connect' | 'query' | 'schema' | 'detach';

type DatabaseBridge = { send: typeof send; on: typeof on };

export function createDatabaseStore(sessionId: string, bridge: DatabaseBridge = { send, on }) {
  let handle = $state<string | null>(null);
  let result = $state<DatabaseQueryResult | null>(null);
  let schema = $state<DatabaseSchema | null>(null);
  let loading = $state<Operation | null>(null);
  let error = $state<DatabaseFailure | null>(null);
  const pending: Record<string, Operation> = Object.create(null);
  const unsubscribes: (() => void)[] = [];
  function updateState(update: () => void) {
    let applied = false;
    flushSync(() => { applied = true; update(); });
    // Svelte's server runtime intentionally ignores the callback; keep the store testable without DOM state.
    if (!applied) update();
  }

  unsubscribes.push(
    bridge.on('db:connected', (p) => { if (p.sessionId !== sessionId || !(p.correlationId in pending)) return; updateState(() => { delete pending[p.correlationId]; handle = p.handle; loading = null; error = null; }); }),
    bridge.on('db:result', (p) => { if (p.sessionId !== sessionId || !(p.correlationId in pending)) return; updateState(() => { delete pending[p.correlationId]; result = p.result; loading = null; error = null; }); }),
    bridge.on('db:schema:result', (p) => { if (p.sessionId !== sessionId || !(p.correlationId in pending)) return; updateState(() => { delete pending[p.correlationId]; schema = p.schema; loading = null; error = null; }); }),
    bridge.on('db:detached', (p) => { if (p.sessionId !== sessionId || !(p.correlationId in pending)) return; updateState(() => clearState(p.correlationId)); }),
    bridge.on('db:error', (p) => { if (p.sessionId !== sessionId || !(p.correlationId in pending)) return; updateState(() => { delete pending[p.correlationId]; loading = null; error = p.error; }); }),
  );

  function begin(operation: Operation): string {
    const correlationId = crypto.randomUUID();
    pending[correlationId] = operation;
    loading = operation;
    error = null;
    return correlationId;
  }
  function clearState(correlationId?: string) {
    if (correlationId) delete pending[correlationId]; else Object.keys(pending).forEach((key) => delete pending[key]);
    handle = null; result = null; schema = null; loading = null; error = null;
  }
  function connect(connection: string) {
    const correlationId = begin('connect');
    bridge.send('db:connect', { sessionId, correlationId, connection });
  }
  function query(sql: string) {
    if (!handle) return;
    const correlationId = begin('query');
    bridge.send('db:query', { sessionId, correlationId, handle, sql });
  }
  function loadSchema() {
    if (!handle) return;
    const correlationId = begin('schema');
    bridge.send('db:schema', { sessionId, correlationId, handle });
  }
  function detach() {
    if (!handle) { clearState(); return; }
    const correlationId = begin('detach');
    bridge.send('db:detach', { sessionId, correlationId, handle });
    clearState();
  }
  function dispose() { unsubscribes.splice(0).forEach((unsubscribe) => unsubscribe()); clearState(); }

  return {
    get handle() { return handle; }, get result() { return result; }, get schema() { return schema; },
    get loading() { return loading; }, get error() { return error; },
    connect, query, loadSchema, detach, dispose,
  };
}
