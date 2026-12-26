/**
 * The services of every host this window is connected to (docs/features/services.md), for the dock's one quiet line and
 * the list it opens. A mirror: each host's daemon owns its list and decides every state (`service:list`).
 *
 * Asked when a host connects or goes, when a daemon says a terminal started or ended, and on a poll while the window is
 * used: a stop or a crash loop may change nothing else. A host that cannot answer keeps its last answer; one that is no
 * longer connected is dropped, since nothing here could be done with its services.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { on } from './messages';
import { hostLinks } from './host-links.svelte';
import { whileInUse } from './page-use';
import { hostLabelOf } from '$lib/utils/host-name';
import { parseServices, sortServices, type ServiceRow } from '$lib/utils/services';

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
  let reading: Promise<void> | null = null;
  let again = false;

  const via = (host: string) => {
    const id = hostLinks.routeTo(host);
    return id ? { sessionManagerId: id } : {};
  };

  async function readHost(host: string, label: string | null): Promise<void> {
    const r = await tryRequest<{ services?: unknown }>('service:list', via(host));
    // A daemon from before services has none; any other failure says nothing about them.
    if (!r.ok && (r.error.payload as { code?: unknown } | undefined)?.code !== 'unsupported') return;
    const rows = r.ok ? parseServices(r.value.services) : [];
    byHost = { ...byHost, [host]: rows.map((s) => ({ ...s, key: `${host}/${s.name}`, host, hostLabel: label })) };
    flushSync();
  }

  async function read(): Promise<void> {
    const asking = hostLinks.all.map((l) => ({ key: l.connectionKey, label: l.hostLabel ?? null }));
    if (!asking.some((h) => h.key === LOCAL_HOST)) asking.unshift({ key: LOCAL_HOST, label: null });
    const keep = new Set(asking.map((h) => h.key));
    if (Object.keys(byHost).some((k) => !keep.has(k))) {
      byHost = Object.fromEntries(Object.entries(byHost).filter(([k]) => keep.has(k)));
      flushSync();
    }
    await Promise.all(asking.map((h) => readHost(h.key, h.label)));
  }

  /** Reads every host again; a call during a read makes one more, so what it asked about is always in the answer. */
  function refresh(): Promise<void> {
    if (reading) {
      again = true;
      return reading;
    }
    reading = (async () => {
      do {
        again = false;
        await read();
      } while (again);
    })().finally(() => (reading = null));
    return reading;
  }

  /** Null when done; else why not, in the daemon's words. The list is read again either way. */
  async function act(service: PlacedService, action: ServiceAction): Promise<string | null> {
    if (service.host !== LOCAL_HOST && !hostLinks.routeTo(service.host)) return `${hostLabelOf(service.host, service.hostLabel)} is not connected.`;
    const r = await tryRequest(`service:${action}`, { name: service.name, ...via(service.host) });
    await refresh();
    return r.ok ? null : r.error.message;
  }

  /** Starts reading; the returned function ends this caller's share of it. */
  function start(): () => void {
    if (users++ === 0) {
      const changed = () => void refresh();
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
    reset() { byHost = {}; },
  };
}

export const services = createServices();
