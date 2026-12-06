/**
 * Drain → Replace → Continue, as the window holds it (docs/features/shutdown-alerts.md, "Drain, replace, continue").
 *
 * The flows and the held requests are the BACKEND's (`ReplaceFlows`): a daemon draining for an until-idle replace refuses
 * new work, and the backend holds each refused spawn and sends it again when the flow moves on. This store only mirrors
 * them for the window:
 *
 * - `connection:replaceFlow` — one host's flow: its phase and counts (working, needs-input, held);
 * - `process:drainHeld` — one spawn held, keyed by its correlation id like `process:slotWaiting`, so the block waiting
 *   on it shows "Waiting for the server update on <host> — starts when N working terminals finish";
 * - `process:drainReleased`, `process:spawned`, `process:error` — the hold is over, either way.
 *
 * A page that (re)loads mid-flow reads both whole (`connection:replaceFlows`), so a reload loses no phase and no held
 * count; and a drain or replace it finds is handed to the connection store as a replace it is showing, so the header,
 * the Inbox and the automatic restart of what a replace stopped all carry on as if the page had never gone.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';
import { connectionStore } from './connection.svelte';
import { interruptions } from './interruptions.svelte';
import { parseHeldWork, parseReplaceFlow, type HeldWork, type ReplaceFlow } from '$lib/utils/replace-flow';

/** Held requests remembered at most (the backend bounds its own; this bounds what a page keeps of other windows'). */
export const MAX_HELD_SHOWN = 128;

function createReplaceFlowStore() {
  let flows = $state<Map<string, ReplaceFlow>>(new Map());
  let held = $state<Map<string, HeldWork>>(new Map());
  let unsubs: Array<() => void> = [];

  function setFlow(flow: ReplaceFlow) {
    const prior = flows.get(flow.connectionKey);
    const next = new Map(flows);
    next.set(flow.connectionKey, flow);
    flows = next;
    // The window's own view of the replace follows the flow, wherever the flow started (this page, another window, a
    // page from before a reload, beaglectl shutdown announce --until-idle).
    if (flow.phase === 'drain' && !connectionStore.replacements.has(flow.connectionKey)) {
      connectionStore.noteReplaceChosen(flow.connectionKey, 'idle');
    }
    // The flow ended without this page's replace going in flight (continued on a daemon that came up some other way,
    // cancelled, failed): the window's "will be replaced once its terminals are idle" ends with it.
    if (flow.phase === 'continue' || flow.phase === 'cancelled' || flow.phase === 'failed') {
      connectionStore.endWaitingReplace(flow.connectionKey);
    }
    if (flow.phase === 'replace' && prior?.phase !== 'replace') {
      // What the replace stops is expected: it continues (restarts in place) instead of being toasted.
      interruptions.expectReplacement([flow.connectionKey]);
    }
  }

  function setHeld(h: HeldWork) {
    const key = h.correlationId ?? h.heldId;
    const next = new Map(held);
    while (!next.has(key) && next.size >= MAX_HELD_SHOWN) {
      const oldest = next.keys().next().value;
      if (oldest === undefined) break;
      next.delete(oldest);
    }
    next.set(key, h);
    held = next;
  }

  function forget(correlationId: string | null | undefined, heldId?: string | null) {
    let changed = false;
    const next = new Map(held);
    if (correlationId && next.delete(correlationId)) changed = true;
    if (heldId) for (const [k, v] of next) if (v.heldId === heldId) { next.delete(k); changed = true; }
    if (!changed) return;
    held = next;
    flushSync();
  }

  async function load() {
    const r = await tryRequest<{ flows?: unknown[]; held?: unknown[] }>('connection:replaceFlows', {});
    if (!r.ok) return;
    const nextFlows = new Map<string, ReplaceFlow>();
    for (const raw of r.value?.flows ?? []) {
      const f = parseReplaceFlow(raw);
      if (f) nextFlows.set(f.connectionKey, f);
    }
    const nextHeld = new Map<string, HeldWork>();
    for (const raw of r.value?.held ?? []) {
      const h = parseHeldWork(raw);
      if (h) nextHeld.set(h.correlationId ?? h.heldId, h);
    }
    flows = new Map();
    for (const f of nextFlows.values()) setFlow(f);
    held = nextHeld;
    flushSync();
  }

  return {
    initialize(): () => void {
      for (const u of unsubs) u();
      unsubs = [
        on<unknown>('connection:replaceFlow', (p) => {
          const f = parseReplaceFlow(p);
          if (!f) return;
          setFlow(f);
          // A held request's words follow its host's phase.
          let next: Map<string, HeldWork> | null = null;
          for (const [k, h] of held) {
            if (h.connectionKey !== f.connectionKey) continue;
            next ??= new Map(held);
            next.set(k, { ...h, phase: f.phase, working: f.working, needsInput: f.needsInput });
          }
          if (next) held = next;
          flushSync();
        }),
        on<unknown>('process:drainHeld', (p) => {
          const h = parseHeldWork(p);
          if (!h) return;
          setHeld(h);
          flushSync();
        }),
        on<{ correlationId?: string; heldId?: string }>('process:drainReleased', (p) => forget(p?.correlationId, p?.heldId)),
        // The spawn's answer, either way, ends the hold.
        on<{ correlationId?: string }>('process:spawned', (p) => forget(p?.correlationId)),
        on<{ correlationId?: string }>('process:error', (p) => forget(p?.correlationId)),
        // A link that came back may have missed changes: read the backend's state whole again.
        onConnectionChange((change) => { if (change.status === 'connected' && change.reconnected) void load(); })
      ];
      void load();
      return () => {
        for (const u of unsubs) u();
        unsubs = [];
      };
    },

    /** The host's flow, if a replace is under way (or just ended) there. */
    flowFor(connectionKey: string | null | undefined): ReplaceFlow | undefined {
      return connectionKey ? flows.get(connectionKey) : undefined;
    },

    get flows(): ReadonlyMap<string, ReplaceFlow> {
      return flows;
    },

    /** The hold of the spawn with this correlation id, if it is held. */
    heldFor(correlationId: string | null | undefined): HeldWork | undefined {
      return correlationId ? held.get(correlationId) : undefined;
    },

    get held(): ReadonlyMap<string, HeldWork> {
      return held;
    },

    /**
     * "Start now on the current server", for this one request: the backend sends it with the plan's override, and the
     * daemon starts it although it drains. Returns the refusal, or null.
     */
    async startNow(correlationId: string): Promise<string | null> {
      const h = held.get(correlationId);
      if (!h) return null;
      const r = await tryRequest<{ started?: boolean }>('connection:drainStartNow', {
        heldId: h.heldId,
        heldCorrelationId: h.correlationId ?? undefined
      });
      if (!r.ok) return r.error.message;
      return r.value?.started === false ? 'It is no longer waiting.' : null;
    },

    /** Test reset. */
    reset() {
      for (const u of unsubs) u();
      unsubs = [];
      flows = new Map();
      held = new Map();
    }
  };
}

export const replaceFlows = createReplaceFlowStore();
