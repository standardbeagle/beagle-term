/**
 * The services of every host this window is connected to (docs/features/services.md), for the dock's one quiet line and
 * the list it opens. A mirror: each host's daemon owns its list and decides every state (`service:list`).
 *
 * Asked when a host connects or goes, when a daemon says a terminal started or ended, and on a poll while the window is
 * used: a stop or a crash loop may change nothing else. A host that cannot answer keeps its last answer; one that is no
 * longer connected is dropped, since nothing here could be done with its services.
 */
import { flushSync, untrack } from 'svelte';
import { tryRequest } from './rpc';
import { on } from './messages';
import { hostLinks } from './host-links.svelte';
import { whileInUse } from './page-use';
import { hostLabelOf } from '$lib/utils/host-name';
import { parseServices, serviceId, sortServices, type ServiceRow } from '$lib/utils/services';

export const SERVICES_POLL_MS = 15_000;
const LOCAL_HOST = 'local';

/** A service and the host that lists it. */
export interface PlacedService extends ServiceRow {
  key: string;
  host: string;
  hostLabel: string | null;
}

export type ServiceAction = 'start' | 'restart' | 'stop';

function createServices() {
  let byHost = $state.raw<Record<string, PlacedService[]>>({});
  let users = 0;
  let stops: (() => void)[] = [];
  /** The read under way at each host, and whether something changed there meanwhile. A slow host holds up no other. */
  const reading = new Map<string, { done: Promise<void>; again: boolean }>();

  const via = (host: string) => {
    const id = hostLinks.routeTo(host);
    return id ? { sessionManagerId: id } : {};
  };

  async function askHost(host: string): Promise<void> {
    const r = await tryRequest<{ services?: unknown }>('service:list', via(host));
    // A daemon from before services has none; any other failure says nothing about them.
    if (!r.ok && (r.error.payload as { code?: unknown } | undefined)?.code !== 'unsupported') return;
    const label = hostLinks.all.find((l) => l.connectionKey === host)?.hostLabel ?? null;
    // It went while it was asked.
    if (host !== LOCAL_HOST && !hostLinks.all.some((l) => l.connectionKey === host)) return;
    const rows = r.ok ? parseServices(r.value.services) : [];
    byHost = { ...byHost, [host]: rows.map((s) => ({ ...s, key: `${host}/${serviceId(s)}`, host, hostLabel: label })) };
    flushSync();
  }

  /** Reads one host again; a call during its read makes one more, so what it asked about is always in the answer. */
  function readHost(host: string): Promise<void> {
    const now = reading.get(host);
    if (now) {
      now.again = true;
      return now.done;
    }
    const mine = { done: Promise.resolve(), again: false };
    reading.set(host, mine);
    mine.done = (async () => {
      do {
        mine.again = false;
        await askHost(host);
      } while (mine.again);
    })().finally(() => reading.delete(host));
    return mine.done;
  }

  /** Reads every host again. */
  async function refresh(): Promise<void> {
    const keep = new Set([LOCAL_HOST, ...hostLinks.all.map((l) => l.connectionKey)]);
    if (Object.keys(byHost).some((k) => !keep.has(k))) {
      byHost = Object.fromEntries(Object.entries(byHost).filter(([k]) => keep.has(k)));
      flushSync();
    }
    await Promise.all([...keep].map(readHost));
  }

  /** Null when done; else why not, in the daemon's words. Its host's list is read again either way. */
  async function act(service: PlacedService, action: ServiceAction): Promise<string | null> {
    if (service.host !== LOCAL_HOST && !hostLinks.routeTo(service.host)) return `${hostLabelOf(service.host, service.hostLabel)} is not connected.`;
    if (!service.declared) {
      // Nothing starts it again, so it ends as any terminal does: asked first.
      if (!service.processId || !confirm(`End "${service.name}"? This stops what it is running, and nothing starts it again.`)) return null;
      const ended = await tryRequest('process:kill', { processId: service.processId, ...via(service.host) },
        { resultTypes: ['process:killed'], errorTypes: ['process:error'] });
      await readHost(service.host);
      return ended.ok ? null : ended.error.message;
    }
    const r = await tryRequest(`service:${action}`, { name: service.name, ...via(service.host) });
    await readHost(service.host);
    return r.ok ? null : r.error.message;
  }

  /** Starts reading; the returned function ends this caller's share of it. */
  function start(): () => void {
    if (users++ === 0) {
      // Started from an effect, which must not follow what a read looks at: each answer would start the next read.
      const changed = () => void untrack(refresh);
      changed();
      stops = [
        whileInUse(changed, SERVICES_POLL_MS),
        on('process:unplacedChanged', changed),
        hostLinks.onLinked(changed),
        hostLinks.onGone(changed),
      ];
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      if (--users > 0) return;
      for (const stop of stops) stop();
      stops = [];
    };
  }

  const list = $derived(sortServices(Object.values(byHost).flat()));

  return {
    /** Every host's services, those in trouble first. */
    get list(): PlacedService[] { return list; },
    refresh,
    act,
    start,
    /** Test reset. */
    reset() { byHost = {}; reading.clear(); },
  };
}

export const services = createServices();
