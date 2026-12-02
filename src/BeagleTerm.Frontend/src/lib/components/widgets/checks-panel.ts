/**
 * The `checks` panel kind (docs/features/checks.md): one repository's build/test/lint runs on one host.
 * Bound and restored exactly as a git panel is — (sessionManagerId, repoPath, kind), the owner process
 * the durable half — and its contents re-derived on restore from the daemon (`check:list`), never kept.
 */
import { RpcError, tryRequest, type RpcOutcome } from '$lib/stores/rpc';
import type { PanelClient, PanelTarget, RefillRequest } from '$lib/stores/widget-panel-kinds.svelte';

export const CHECKS_DISCONNECTED = 'Checks panel is disconnected';

/** A panel client that also says what it is bound to: the widget reads the store by that binding. */
export interface ChecksClient extends PanelClient {
  readonly target: PanelTarget;
}

export function createChecksClient(target: PanelTarget): ChecksClient {
  let connected = true;
  let disposed = false;
  let lifetime = new AbortController();
  return {
    target,
    get connected() { return connected && !disposed; },
    connect() { if (!disposed) connected = true; },
    disconnect() {
      connected = false;
      lifetime.abort();
      lifetime = new AbortController();
    },
    dispose() {
      disposed = true;
      connected = false;
      lifetime.abort();
    },
    call<TResult = Record<string, unknown>>(method: string, params: Record<string, unknown> = {}): Promise<RpcOutcome<TResult>> {
      if (!connected || disposed)
        return Promise.resolve({ ok: false, error: new RpcError('aborted', method, '', CHECKS_DISCONNECTED) });
      // The binding goes last: a caller's params cannot re-point the request at another host or repo.
      return tryRequest<TResult>(method,
        { ...params, sessionManagerId: target.sessionManagerId, repoRoot: target.repoPath },
        { signal: lifetime.signal });
    }
  };
}

/** Every checks panel re-derives from the binding alone. */
export function checksRefill(): RefillRequest {
  return { method: 'check:list', params: {} };
}

/** A `check:list` reply is already the panel's data shape: `{runs}`. */
export function normalizeChecksData(value: Record<string, unknown>): Record<string, unknown> {
  return { runs: Array.isArray(value.runs) ? value.runs : [] };
}
