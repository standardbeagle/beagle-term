/**
 * "Allow this phone?" (docs/design/web-client/W3-contract.md §2.2): the new-device questions a session server holds
 * while a device pairs through its web host — this computer's, or another computer's this window is attached to (a
 * server with no desktop window, reached over SSH: DESIGN.md, "Pairing from another computer"). Only this window — a
 * LOCAL window on every host it is attached to — can answer them; the daemon refuses the same request from the web
 * host's router. Each request names its host, and its answer goes back to that host.
 *
 * `webdevice:pending` reads what is open (on mount, and after a reconnect); `webdevice:changed` pushes every
 * change; `webdevice:answer {id, allow, fullTerminal?}` answers. "Not now" only hides the card here: the question stays open
 * on the daemon until it times out, which declines the pairing. Silence is never recorded as Allow.
 */

import { flushSync } from 'svelte';
import { on, onConnectionChange } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';

export interface WebDeviceRequest {
  id: string;
  label: string;
  /** `XXXX-XXXX`, shown on the phone too, so the user can match the two. */
  fingerprint: string;
  /** When the daemon stops waiting (ms since epoch), or null when it did not say. */
  deadline: number | null;
  /** The host whose web host the device is pairing with; null or `local` for this computer. */
  connectionKey: string | null;
  /** That host as a person names it; null for this computer. */
  hostLabel: string | null;
}

export function normalizeRequests(payload: unknown): WebDeviceRequest[] {
  const list = payload && typeof payload === 'object' ? (payload as Record<string, unknown>).requests : null;
  if (!Array.isArray(list)) return [];
  const out: WebDeviceRequest[] = [];
  for (const item of list.slice(0, 16)) {
    if (!item || typeof item !== 'object') continue;
    const r = item as Record<string, unknown>;
    if (typeof r.id !== 'string' || r.id === '') continue;
    const at = typeof r.expiresAt === 'string' ? Date.parse(r.expiresAt) : NaN;
    out.push({
      id: r.id,
      label: typeof r.label === 'string' && r.label.trim() !== '' ? r.label : 'A device',
      fingerprint: typeof r.fingerprint === 'string' ? r.fingerprint : '',
      deadline: Number.isFinite(at) ? at : null,
      connectionKey: typeof r.connectionKey === 'string' && r.connectionKey !== '' ? r.connectionKey : null,
      hostLabel: typeof r.hostLabel === 'string' && r.hostLabel.trim() !== '' ? r.hostLabel : null
    });
  }
  return out;
}

function createWebDeviceApprovals() {
  let requests = $state<WebDeviceRequest[]>([]);
  let hidden = $state<string[]>([]);
  let subscribers = 0;
  let unsubscribe: (() => void) | null = null;

  function apply(next: WebDeviceRequest[]) {
    flushSync(() => {
      requests = next;
      hidden = hidden.filter((id) => next.some((r) => r.id === id));
    });
  }

  async function refresh() {
    const outcome = await tryRequest('webdevice:pending', {});
    if (outcome.ok) apply(normalizeRequests(outcome.value));
  }

  return {
    get pending(): WebDeviceRequest[] {
      return requests.filter((r) => !hidden.includes(r.id));
    },
    get current(): WebDeviceRequest | null {
      return requests.find((r) => !hidden.includes(r.id)) ?? null;
    },

    /** Subscribe while the card is mounted; returns the unsubscribe (an `$effect` teardown). */
    subscribe(): () => void {
      if (subscribers++ === 0) {
        const offChanged = on('webdevice:changed', (payload: unknown) => apply(normalizeRequests(payload)));
        const offLink = onConnectionChange((change) => {
          if (change.status === 'connected') void refresh();
        });
        unsubscribe = () => {
          offChanged();
          offLink();
        };
        void refresh();
      }
      return () => {
        if (--subscribers === 0) {
          unsubscribe?.();
          unsubscribe = null;
        }
      };
    },

    /**
     * Allow or deny. `fullTerminal` (allowed only) gives the device the Full terminal scope: it may type into plain
     * shells, not only agents' terminals. `approve` (allowed only) gives it the approve scope: it may answer consent
     * cards, each answer verified on the phone with Face ID or a fingerprint. Both off unless the user ticks them;
     * Settings › Remote access turns either off again.
     */
    async answer(id: string, allow: boolean, fullTerminal = false, approve = false): Promise<boolean> {
      const connectionKey = requests.find((r) => r.id === id)?.connectionKey ?? null;
      apply(requests.filter((r) => r.id !== id));
      const outcome = await tryRequest('webdevice:answer', {
        id,
        connectionKey,
        allow,
        fullTerminal: allow && fullTerminal,
        approve: allow && approve
      });
      if (!outcome.ok) void refresh();
      return outcome.ok;
    },

    /** "Not now": hide it here; the daemon's question times out and the pairing is declined. */
    hide(id: string) {
      flushSync(() => {
        if (!hidden.includes(id)) hidden = [...hidden, id];
      });
    },

    /** Test seam. */
    reset() {
      requests = [];
      hidden = [];
    }
  };
}

export const webDeviceApprovals = createWebDeviceApprovals();
