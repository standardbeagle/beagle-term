import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';

/**
 * One advertised capability for a session. Mirrors the server-side
 * `BeagleTerm.Capabilities.CapabilityDescriptor` wire contract.
 */
export interface CapabilityDescriptor {
  id: string;
  version: number;
  available: boolean;
}

interface CapabilitiesListedPayload {
  sessionManagerId: string;
  capabilities: CapabilityDescriptor[];
}

/**
 * Caches each session's negotiated capability set. The backend negotiates on sm:connect
 * success (and on reconnect) and emits `capabilities:listed`; the UI binds feature
 * enable/disable to {@link isAvailable}. Unsupported features are greyed, never errored
 * with fabricated data (fail-fast rule). State is per-sessionManagerId and survives
 * reconnect, matching the tmux detach/reattach model.
 */
function createCapabilityRegistry() {
  let bySession = $state<Map<string, Map<string, CapabilityDescriptor>>>(new Map());
  let unsubscribes: (() => void)[] = [];

  function initialize(): void {
    cleanup();

    unsubscribes.push(
      on<CapabilitiesListedPayload>('capabilities:listed', (payload) => {
        const caps = new Map<string, CapabilityDescriptor>();
        for (const cap of payload.capabilities ?? []) {
          caps.set(cap.id, cap);
        }
        flushSync(() => {
          const next = new Map(bySession);
          next.set(payload.sessionManagerId, caps);
          bySession = next;
        });
      })
    );

    unsubscribes.push(
      on<{ sessionManagerId?: string; retained?: boolean }>('sm:disconnected', (payload) => {
        // Retained: the daemon kept the manager (SessionManagerStopRule) — it is not gone.
        if (!payload.sessionManagerId || payload.retained) return;
        flushSync(() => {
          const next = new Map(bySession);
          next.delete(payload.sessionManagerId!);
          bySession = next;
        });
      })
    );
  }

  /**
   * Whether a capability is advertised AND available for a session. Defaults to false for
   * unknown sessions/capabilities so the UI greys the feature until negotiation proves it.
   */
  function isAvailable(sessionManagerId: string, capabilityId: string): boolean {
    return bySession.get(sessionManagerId)?.get(capabilityId)?.available ?? false;
  }

  /** All advertised capabilities for a session (empty if none negotiated yet). */
  function getCapabilities(sessionManagerId: string): CapabilityDescriptor[] {
    const caps = bySession.get(sessionManagerId);
    return caps ? [...caps.values()] : [];
  }

  function cleanup(): void {
    for (const unsub of unsubscribes) unsub();
    unsubscribes = [];
    bySession = new Map();
  }

  return {
    get sessions() {
      return bySession;
    },
    initialize,
    isAvailable,
    getCapabilities,
    cleanup
  };
}

export const capabilityRegistry = createCapabilityRegistry();
