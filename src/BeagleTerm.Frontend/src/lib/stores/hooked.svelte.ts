/**
 * Everything hooked up to BeagleTerm, on every host this window is connected to and in the window itself, for Settings →
 * Add-ons (docs/features/addons.md, "One page"). A mirror: each host's daemon owns its list (`addon:hooked`) and decides
 * every state; the window adds only what is its own — the MCP servers it gives agent chats, its plugins, and the
 * status-bar commands of a host that is not connected. Read while the page is open, never kept.
 */
import { tryRequest } from './rpc';
import { hostLinks } from './host-links.svelte';
import { statusCommands } from './status-commands.svelte';
import { statusItemsStore } from './status-items.svelte';
import { acpBeagletermTools, acpMcpServers } from './acp-mcp-preferences.svelte';
import { pluginRegistry } from './plugins.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { NOTHING_TO_DO, parseHooked, sortHooked, type AddonOffer, type HookedItem } from '$lib/utils/hooked-items';

/** An item and where it is. `host` null: the window's own, for every host. */
export interface PlacedItem extends HookedItem {
  key: string;
  host: string | null;
  /** The host's own label, for `hostLabelOf`. */
  label: string | null;
  /** The host is not connected: shown as last seen, nothing can be done with it. */
  away: boolean;
  /** A plugin's own version, and the widgets it brings. */
  version?: string | null;
  widgets?: { kind: string; title: string; description: string }[];
}

export interface HookedHost {
  key: string;
  name: string;
  label: string | null;
  problems: string[];
  path: string | null;
  error: string | null;
  items: HookedItem[];
  away: boolean;
}

export const LOCAL_HOST = 'local';

/** How long the window's backend may say nothing about a plugin request before the page says so. */
const PLUGIN_SILENCE_MS = 20_000;

function createHooked() {
  let hosts = $state.raw<HookedHost[]>([]);
  let loaded = $state(false);
  let reading: Promise<void> | null = null;
  let again = false;

  const routeOf = (host: string) => hostLinks.routeTo(host);
  const via = (host: string) => { const id = routeOf(host); return id ? { sessionManagerId: id } : {}; };

  async function read(): Promise<void> {
    const links = hostLinks.all.map((l) => ({ key: l.connectionKey, label: l.hostLabel }));
    if (!links.some((l) => l.key === LOCAL_HOST)) links.unshift({ key: LOCAL_HOST, label: null });
    const now = await Promise.all(links.map(async ({ key, label }): Promise<HookedHost> => {
      const r = await tryRequest<{ items?: unknown; problems?: string[]; path?: string }>('addon:hooked', via(key));
      const base = { key, name: hostLabelOf(key, label), label: label ?? null, away: false };
      return r.ok
        ? { ...base, items: parseHooked(r.value.items), problems: Array.isArray(r.value.problems) ? r.value.problems : [], path: r.value.path ?? null, error: null }
        : { ...base, items: hosts.find((h) => h.key === key)?.items ?? [], problems: [], path: null, error: r.error.message };
    }));
    // A host that was here and is gone keeps its list, as last seen: its add-ons still run there.
    const gone = hosts.filter((h) => !now.some((n) => n.key === h.key)).map((h) => ({ ...h, away: true, error: null }));
    hosts = [...now, ...gone];
    loaded = true;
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

  const items = $derived.by((): PlacedItem[] => {
    const out: PlacedItem[] = hosts.flatMap((h) => h.items.map((i): PlacedItem => ({
      ...i, key: `${h.key}/${i.id}`, host: h.key, label: h.label, away: h.away,
      ...(h.away ? { state: 'away', trouble: false, can: NOTHING_TO_DO } : {}),
    })));
    // The window's list says what is configured; the daemon says how it is doing. The two are joined by the command's id.
    for (const c of statusCommands.list) {
      const at = out.findIndex((i) => i.host === c.host && i.id === `status:${c.id}`);
      if (at >= 0) out[at] = { ...out[at], can: { ...out[at].can, edit: true, remove: true }, addedBy: 'you, in Settings' };
      else out.push({
        id: `status:${c.id}`, key: `${c.host}/status:${c.id}`, host: c.host, label: null, away: !hostLinks.get(c.host),
        kind: 'status', name: c.label || c.command.split(' ')[0], shows: ['Status bar'], command: null, on: null,
        state: hostLinks.get(c.host) ? 'pending' : 'away', trouble: false, addedBy: 'you, in Settings',
        about: 'Runs while its host is connected', can: { ...NOTHING_TO_DO, edit: true, remove: true },
      });
    }
    const own = (over: Partial<PlacedItem> & Pick<PlacedItem, 'id' | 'kind' | 'name'>): PlacedItem => ({
      key: over.id, host: null, label: null, away: false, shows: [], on: true, state: 'ready', trouble: false, can: NOTHING_TO_DO, ...over,
    });
    out.push(own({
      id: 'mcp:beagleterm', kind: 'mcp', name: "BeagleTerm's tools", shows: ['Agent chats'], addedBy: 'BeagleTerm',
      about: 'Lets every /acp agent post notices, ask you questions, read and drive terminals and message other agents',
      on: acpBeagletermTools.value, state: acpBeagletermTools.value ? 'ready' : 'disabled', can: { ...NOTHING_TO_DO, switch: true },
    }));
    for (const s of acpMcpServers.list) out.push(own({
      id: `mcp:user:${s.name}`, kind: 'mcp', name: s.name, shows: ['Agent chats'], addedBy: 'you, in Settings',
      about: 'An MCP server given to every /acp agent chat you start',
      command: s.type === 'stdio' ? s.command ?? null : s.url ?? null,
      secrets: [...(s.secrets ?? []), ...(s.headers ?? []).map((h) => h.secret)],
      on: !s.off, state: s.off ? 'disabled' : 'ready', can: { ...NOTHING_TO_DO, switch: true, edit: true, remove: true },
    }));
    for (const p of pluginRegistry.plugins.values()) out.push(own({
      id: `plugin:${p.name}`, kind: 'plugin', name: p.name, about: p.description || null, addedBy: p.author || null,
      shows: Object.keys(p.widgets).length ? ['Widgets'] : [], on: p.enabled, state: p.enabled ? 'ready' : 'disabled',
      version: p.version || null, widgets: Object.entries(p.widgets).map(([kind, w]) => ({ kind, title: w.title, description: w.description })),
      can: { ...NOTHING_TO_DO, switch: true },
    }));
    return sortHooked(out);
  });

  /** Turns an item on or off where it is owned. Null when done; else why not. */
  async function setOn(item: PlacedItem, on: boolean): Promise<string | null> {
    if (item.id === 'mcp:beagleterm') {
      acpBeagletermTools.set(on);
      return null;
    }
    if (item.kind === 'mcp') {
      const list = acpMcpServers.list.map((s) => (`mcp:user:${s.name}` === item.id ? { ...s, off: !on } : s));
      return acpMcpServers.save(list);
    }
    if (item.kind === 'plugin') {
      return askWindow(on ? 'plugins:enable' : 'plugins:disable', { name: item.name });
    }
    return ask(item.host!, 'addon:switch', { id: item.id, on });
  }

  /** A plugin request to the window's own backend. The registry follows the answer, and the page follows the registry. */
  async function askWindow(type: string, args: Record<string, unknown>): Promise<string | null> {
    const r = await tryRequest(type, args, { timeoutMs: PLUGIN_SILENCE_MS });
    return r.ok ? null : r.error.message;
  }

  /** A request to a host's daemon, and the list read again whatever it answered: another window may have changed it. */
  async function ask(host: string, type: string, args: object): Promise<string | null> {
    if (host !== LOCAL_HOST && !routeOf(host)) return `${hostLabelOf(host)} is not connected.`;
    const r = await tryRequest(type, { ...args, ...via(host) });
    await refresh();
    return r.ok ? null : r.error.message;
  }

  return {
    get hosts() { return hosts; },
    get items() { return items; },
    get loaded() { return loaded; },
    refresh,
    setOn,
    /** Looks in the plugin folder again. Null when done; else why not. */
    rescanPlugins: () => askWindow('plugins:refresh', {}),
    restart: (item: PlacedItem) => ask(item.host!, 'addon:switch', { id: item.id, restart: true }),
    /** Adds, or replaces, an add-on. */
    addProgram: (host: string, request: Record<string, unknown>) => ask(host, 'addon:add', request),
    async remove(item: PlacedItem): Promise<string | null> {
      if (item.kind === 'program') return ask(item.host!, 'addon:remove', { name: item.name });
      if (item.kind === 'action') return ask(item.host!, 'action:remove', { id: item.id.slice('action:'.length) });
      if (item.kind === 'mcp') return acpMcpServers.save(acpMcpServers.list.filter((s) => `mcp:user:${s.name}` !== item.id));
      if (item.kind === 'status') {
        const refused = statusCommands.save(statusCommands.list.filter((c) => c.host !== item.host || `status:${c.id}` !== item.id));
        if (refused) return refused;
        statusItemsStore.configureAll();
        await refresh();
        return null;
      }
      return 'It is not removed here.';
    },
    /** What a host offers to add, and the names of the secrets it holds. */
    async offers(host: string): Promise<{ offers: AddonOffer[]; secrets: string[]; error: string | null }> {
      const r = await tryRequest<{ offers?: AddonOffer[]; secrets?: string[] }>('addon:offers', via(host));
      return r.ok ? { offers: r.value.offers ?? [], secrets: r.value.secrets ?? [], error: null } : { offers: [], secrets: [], error: r.error.message };
    },
    resetForTests() {
      hosts = [];
      loaded = false;
    },
  };
}

export const hooked = createHooked();
