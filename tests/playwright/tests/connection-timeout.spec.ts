// e2e: linux
import { test, expect } from '../fixtures/shared';

/**
 * DESIGN-2: Connection state machine — Connecting / Failed(reason) / cancel.
 *
 * The parent task (GdkjVmErEnFP) added a hard 15s deadline to workspace / WSL
 * bootstrap and a Connecting→Failed(reason) state machine; this follow-up (
 * dfEfnZKlonSB) wires the UI and a `workspace:cancel` handler that interrupts
 * an in-progress bootstrap.
 *
 * These specs talk directly to the backend WebSocket (no UI) against a
 * deliberately unreachable RFC5737 TEST-NET-2 host (198.51.100.0/24), so we
 * don't need any SSH / WSL fixture at all. What they verify:
 *
 *   1. The backend must emit a `connection:stateChanged` with `state=failed`
 *      within a bounded deadline — no indefinite spinner, ever.
 *   2. `workspace:cancel` mid-connect must produce Failed(cancelled) — not
 *      a zombie spinner and not a successful reconnect.
 *
 * Skip policy: the tests SkippableFact-style bail out only if the backend
 * WebSocket is unreachable on :5280 (dev server not running). They NEVER
 * silently pass.
 */

import type { WebSocket as WsType } from 'ws';
import { backendWsOptions, unauthorized } from '../fixtures/dev-token';

// The runner's backend port (the Linux runner picks a free one), else the dev default.
const BACKEND_PORT = process.env.BACKEND_PORT || '5280';
const BACKEND_WS = `ws://127.0.0.1:${BACKEND_PORT}`;
// 15s backend default + 10s slack for socket retries + GC jitter. Override via
// BEAGLE_CONNECT_TIMEOUT_SECONDS on the backend to shorten the test run.
const FAILED_STATE_BUDGET_MS = 30_000;
// Cancel must take effect near-instantly; give 8s for round-trip + backend
// CTS observation through RunWithDeadlineAsync.
const CANCEL_BUDGET_MS = 8_000;

// TEST-NET-2 RFC5737 — must not be routed on any real network. Any TCP connect
// to this host blocks until our timeout, which is exactly what we want.
const UNREACHABLE_HOST = '198.51.100.42';

async function openBackendWs(): Promise<WsType | null> {
  const wsModule = await import('ws');
  const WS = wsModule.WebSocket || wsModule.default;
  return new Promise<WsType | null>((resolve, reject) => {
    const ws = new WS(BACKEND_WS, backendWsOptions(BACKEND_PORT)) as unknown as WsType;
    const timer = setTimeout(() => {
      try { ws.close(); } catch { /* ignore */ }
      resolve(null);
    }, 3000);
    ws.on('open', () => {
      clearTimeout(timer);
      resolve(ws);
    });
    ws.on('error', (err: Error) => {
      clearTimeout(timer);
      const refused = unauthorized(err, BACKEND_PORT);
      if (refused) reject(refused);
      else resolve(null);
    });
  });
}

interface StateChangedPayload {
  connectionKey?: string;
  state?: string;
  failureReason?: string;
  error?: string;
}

function collectStateChangesUntilFailed(
  ws: WsType,
  connectionKey: string,
  budgetMs: number
): Promise<StateChangedPayload[]> {
  return new Promise((resolve) => {
    const collected: StateChangedPayload[] = [];
    const onMessage = (data: unknown) => {
      try {
        const text =
          typeof data === 'string' ? data : (data as Buffer).toString('utf8');
        const msg = JSON.parse(text);
        if (msg?.type !== 'connection:stateChanged') return;
        const payload = msg.payload as StateChangedPayload;
        if (payload?.connectionKey !== connectionKey) return;
        collected.push(payload);
        if (payload.state === 'failed') {
          ws.off('message', onMessage);
          clearTimeout(timer);
          resolve(collected);
        }
      } catch { /* ignore */ }
    };
    const timer = setTimeout(() => {
      ws.off('message', onMessage);
      resolve(collected);
    }, budgetMs);
    ws.on('message', onMessage);
  });
}

test.describe('DESIGN-2 connection state — WebSocket surface', () => {
  test.describe.configure({ mode: 'serial' });

  test('unreachable host emits Failed(timeout|hostunreachable) within deadline — no indefinite spinner', async () => {
    const ws = await openBackendWs();
    if (!ws) {
      test.skip(
        true,
        `Backend WebSocket at ${BACKEND_WS} not reachable — start the dev server ` +
          '(PSHOME=... dotnet run --project src/BeagleTerm ... -- --dev-server --port 5280) ' +
          'or run with the full e2e fixture set.'
      );
      return;
    }

    try {
      // Match the backend's BuildKey rules:
      //   user@hostname:port  (Environment.UserName default if username absent)
      const user = process.env.USER || process.env.USERNAME || 'beagle';
      const connectionKey = `${user}@${UNREACHABLE_HOST}:22`;

      const waitForFailed = collectStateChangesUntilFailed(
        ws,
        connectionKey,
        FAILED_STATE_BUDGET_MS
      );

      // Nudge the backend into an initial bootstrap. workspace:openTab is the
      // least side-effecting trigger — it only creates a session record on
      // success, and on failure simply emits workspace:error + the state
      // machine's Failed event.
      ws.send(
        JSON.stringify({
          type: 'workspace:openTab',
          payload: {
            host: `workspace://${user}@${UNREACHABLE_HOST}:22`,
            processId: 'e2e-design2-timeout'
          }
        })
      );

      const started = Date.now();
      const events = await waitForFailed;
      const elapsed = Date.now() - started;

      const failed = events.find((e) => e.state === 'failed');
      expect(
        failed,
        `connection:stateChanged(failed) did not arrive within ${FAILED_STATE_BUDGET_MS}ms ` +
          `for ${connectionKey} — indefinite-spinner guard is broken. Got events: ` +
          JSON.stringify(events)
      ).toBeDefined();

      // The failure reason must be a specific enum value, NOT the generic fallback
      // 'unknown' — that would mean the backend couldn't classify the failure.
      expect(failed!.failureReason).toMatch(
        /^(timeout|hostunreachable|bridgefailed|bootstrapfailed)$/
      );

      // Sanity: we also see Connecting first. The backend is free to batch or
      // skip this if the connection is taken from cache, but for an
      // unreachable host it must always emit Connecting.
      expect(events.some((e) => e.state === 'connecting')).toBe(true);

      // Guard: the failure must come in well under the budget so any future
      // regression (e.g. removing the deadline) trips this test.
      expect(elapsed).toBeLessThan(FAILED_STATE_BUDGET_MS);
    } finally {
      ws.close();
    }
  });

  test('workspace:cancel mid-connect yields Failed(cancelled)', async () => {
    const ws = await openBackendWs();
    if (!ws) {
      test.skip(true, `Backend WebSocket at ${BACKEND_WS} not reachable`);
      return;
    }

    try {
      const user = process.env.USER || process.env.USERNAME || 'beagle';
      const connectionKey = `${user}@${UNREACHABLE_HOST}:22`;

      // Start observing BEFORE sending the connect; cancel arrives a short
      // moment later so the in-progress CTS is registered when we cancel.
      const waitForFailed = collectStateChangesUntilFailed(
        ws,
        connectionKey,
        CANCEL_BUDGET_MS
      );

      ws.send(
        JSON.stringify({
          type: 'workspace:openTab',
          payload: {
            host: `workspace://${user}@${UNREACHABLE_HOST}:22`,
            processId: 'e2e-design2-cancel'
          }
        })
      );

      await new Promise((r) => setTimeout(r, 500));

      ws.send(
        JSON.stringify({
          type: 'workspace:cancel',
          payload: { connectionKey }
        })
      );

      const events = await waitForFailed;
      const failed = events.find((e) => e.state === 'failed');
      expect(
        failed,
        `cancel did not yield a Failed state within ${CANCEL_BUDGET_MS}ms — ` +
          `got events: ${JSON.stringify(events)}`
      ).toBeDefined();

      // Cancel path produces a specific reason so the UI can say "Cancelled"
      // instead of "Timed out" or a generic error.
      expect(failed!.failureReason).toBe('cancelled');
    } finally {
      ws.close();
    }
  });
});
