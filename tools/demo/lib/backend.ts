import { WebSocket } from 'ws';
import { backendPort } from './env';
import { backendWsOptions } from '../../../tests/playwright/fixtures/dev-token';

/**
 * One correlated request to the GUI backend over its own WebSocket, from Node — for scenario
 * SETUP and CLEANUP only (seed a row, remove what a failed run left behind). Anything a scenario
 * claims to demonstrate goes through the page, where the video can see it.
 *
 * Replies are matched on the correlationId this mints, never on type alone
 * (.claude/rules/correlation-ids.md): `resultTypes` settle it, `errorTypes` reject it.
 */
export function backendRequest<T = Record<string, unknown>>(
  type: string,
  payload: Record<string, unknown>,
  opts: { resultTypes: string[]; errorTypes?: string[]; timeoutMs?: number }
): Promise<T> {
  const { resultTypes, errorTypes = [], timeoutMs = 10_000 } = opts;
  const correlationId = `demo-${type}-${Date.now()}-${Math.random().toString(36).slice(2)}`;

  return new Promise<T>((resolve, reject) => {
    // 127.0.0.1, not localhost: Node resolves localhost to ::1 and the backend binds IPv4
    // (same reason as closeAllSessions in tests/playwright/fixtures/index.ts).
    // A direct client: it carries the backend's per-launch token itself (Vite signs only the page's requests).
    const socket = new WebSocket(`ws://127.0.0.1:${backendPort()}`, backendWsOptions(String(backendPort())));
    const finish = (fn: () => void) => {
      clearTimeout(timer);
      socket.close();
      fn();
    };
    const timer = setTimeout(
      () => finish(() => reject(new Error(`${type}: no reply within ${timeoutMs}ms`))),
      timeoutMs
    );

    socket.on('open', () => {
      socket.send(JSON.stringify({ type, payload: { ...payload, correlationId, requestId: correlationId } }));
    });
    socket.on('message', (data) => {
      let msg: { type?: string; payload?: Record<string, unknown> };
      try {
        msg = JSON.parse(data.toString());
      } catch {
        return;
      }
      const id = msg.payload?.correlationId ?? msg.payload?.requestId;
      if (id !== correlationId || !msg.type) return;
      if (resultTypes.includes(msg.type)) {
        finish(() => resolve(msg.payload as T));
      } else if (errorTypes.includes(msg.type)) {
        const text = msg.payload?.error ?? msg.payload?.message ?? 'request failed';
        finish(() => reject(new Error(`${type}: ${String(text)}`)));
      }
    });
    socket.on('error', (err) => finish(() => reject(new Error(`${type}: ${err.message}`))));
  });
}

export interface ProfileRow {
  id: string;
  name: string;
  sshConfigHost?: string | null;
}

export async function listProfiles(): Promise<ProfileRow[]> {
  const reply = await backendRequest<{ profiles?: ProfileRow[] }>(
    'profile:list', {}, { resultTypes: ['profile:list:result'], errorTypes: ['profile:error'] });
  return reply.profiles ?? [];
}

export async function createProfile(profile: Record<string, unknown>): Promise<void> {
  await backendRequest('profile:create', { profile },
    { resultTypes: ['profile:created'], errorTypes: ['profile:error'] });
}

/** Deletes every user-created profile whose name satisfies `match`. Returns how many. */
export async function deleteProfilesNamed(match: (name: string) => boolean): Promise<number> {
  const doomed = (await listProfiles()).filter((p) => !p.sshConfigHost && match(p.name));
  for (const p of doomed) {
    await backendRequest('profile:delete', { id: p.id },
      { resultTypes: ['profile:deleted'], errorTypes: ['profile:error'] }).catch(() => {});
  }
  return doomed.length;
}
