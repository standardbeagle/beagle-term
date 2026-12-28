/**
 * "Start agent" on a phone's project sheet: a project's agent backlog on the host it lives on, and the one act that
 * adds to it (docs/design/web-client/DESIGN.md, "Start agents").
 *
 * The phone never starts a program itself. It asks the project's host to queue an agent session —
 * `backlog:add {project, agent, prompt?, priority}` routed with the host's route id (`host:<connection key>`) as
 * `sessionManagerId`, or no id for this computer — and that host's session server starts it in a terminal of its own
 * when it has room, by the same slot and priority rules every other backlog item waits on. "Start now if there's
 * room" is the front of the project's queue (`urgent`); "Add to queue" is its back (`normal`). The device names only a
 * project KEY, an agent and its words; the web host refuses anything else, and the session server picks the checkout
 * and the argv. Sending it needs the device's Start agents scope (`agents`), which the user turns on in Settings ›
 * Remote access; reading the queue is an observe read.
 *
 * `backlog:list` also subscribes the web host to that host's `backlog:changed` / `backlog:removed`, which reach every
 * device stamped with the host's route id. This store keeps the items of its one project on its one host, so the
 * sheet shows each start as it goes from queued to running, and the terminal it got once it has one. Nothing is pushed
 * to a phone whose link is down, so it lists again when the link is back.
 */
import { flushSync } from 'svelte';
import {
  displayOrder,
  isWaiting,
  MAX_PROMPT_CHARS,
  parseBacklogItem,
  type BacklogAgent,
  type BacklogItem,
  type BacklogPriority
} from '$lib/utils/backlog';
import { createPushedMeanwhile } from '$lib/utils/pushed-meanwhile';
import type { MobileTransport } from './transport';
import { isRemoteRoute } from './inbox-model';

/** The device scope that sends `backlog:add` (the web host's `DeviceGate.Agents`). */
export const START_AGENTS_SCOPE = 'agents';

/** What the sheet says when the device does not have the scope, or the web host refused it for that reason. */
export const START_AGENTS_OFF =
  'Starting agents from this phone is off. Turn on “Start agents” for it in Settings › Remote access on your computer.';

/** Bounds what one sheet holds from one project's queue. */
export const MAX_ITEMS = 200;

export interface AgentProject {
  /** The daemon's project key, as `project:list` gave it. */
  key: string;
  name: string;
  hostKey: string;
  /** The host's route id (`host:…`), or null for this computer. */
  via: string | null;
}

/** "Start now if there's room" or "Add to queue". */
export type StartWhen = 'now' | 'queue';

export interface StartAgentInput {
  agent: BacklogAgent;
  /** The first prompt; empty or absent opens the agent at its own prompt. */
  prompt?: string;
  when: StartWhen;
}

/** The priority each choice asks the backlog for. The backlog's own slot rule still decides when it starts. */
export const PRIORITY_FOR: Record<StartWhen, BacklogPriority> = { now: 'urgent', queue: 'normal' };

/** What the sheet says after a start was accepted, from the item the host answered with. */
export function startedText(item: Pick<BacklogItem, 'state' | 'waitingText'>): string {
  switch (item.state) {
    case 'starting':
    case 'running':
      return 'Starting now.';
    case 'entered':
      return 'Entered. An agent plans it, and it can start once the plan fits the code and everything else that is ready.';
    case 'ready':
    case 'queued':
      return item.waitingText ? `Queued — ${item.waitingText}.` : 'Queued. It starts when the host has room.';
    case 'failed':
      return 'It could not start.';
    case 'finished':
      return 'It has already finished.';
  }
}

/** The rows the sheet lists: everything still to come or live, and what failed; a finished item is left to the window. */
export function shownItems(items: readonly BacklogItem[]): BacklogItem[] {
  return displayOrder(items.filter((i) => i.state !== 'finished'));
}

interface Stamped {
  sessionId?: unknown;
  sessionManagerId?: unknown;
}

/** The remote host a push came from (its route id), or null for this computer. */
function routeOf(p: Stamped): string | null {
  for (const id of [p.sessionId, p.sessionManagerId]) if (isRemoteRoute(id)) return id;
  return null;
}

/** A refusal in the words the sheet shows. */
function refusalOf(error: { message: string; payload?: unknown }): string {
  const p = error.payload && typeof error.payload === 'object' ? (error.payload as Record<string, unknown>) : null;
  switch (typeof p?.code === 'string' ? p.code : null) {
    case 'forbidden':
      return START_AGENTS_OFF;
    case 'unsupported':
      return 'BeagleTerm on that host is too old to keep a backlog. Update it to start agents from here.';
    case 'unknown-project':
      return 'That host no longer knows this project.';
    case 'too-many':
      return 'That host’s backlog is full.';
    default:
      return error.message || 'It could not be started.';
  }
}

export function createProjectAgents(transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'>, project: AgentProject) {
  let items = $state<Record<string, BacklogItem>>({});
  let loaded = $state(false);
  let listError = $state<string | null>(null);
  let busy = $state(false);
  let unsubs: Array<() => void> = [];
  let stopped = false;
  let listSeq = 0;
  /** The newest question the list on screen answers. */
  let shownSeq = 0;
  /** The project's remote host was last said not to be online: what it announced since reached nobody. */
  let hostAway = false;
  const meanwhile = createPushedMeanwhile();

  const route = (): Record<string, unknown> => (project.via ? { sessionManagerId: project.via } : {});
  const ours = (p: Stamped) => routeOf(p) === project.via;

  function put(item: BacklogItem): void {
    if (item.project !== project.key) return;
    meanwhile.heard(item.id);
    if (!(item.id in items) && Object.keys(items).length >= MAX_ITEMS) return;
    items = { ...items, [item.id]: item };
  }

  /** The host's queue is what it answers, except for what it announced about an item since it was asked (model `listing-older-than-a-change`). */
  async function list(): Promise<void> {
    const seq = ++listSeq;
    const heardSince = meanwhile.asking();
    const outcome = await transport.request<{ items?: unknown[] }>('backlog:list', { project: project.key, ...route() });
    const newer = heardSince();
    if (stopped || seq < shownSeq) return;
    if (!outcome.ok) {
      if (seq !== listSeq) return;
      listError = refusalOf(outcome.error);
    } else {
      shownSeq = seq;
      listError = null;
      const next: Record<string, BacklogItem> = {};
      for (const raw of outcome.value.items ?? []) {
        const item = parseBacklogItem(raw);
        if (item && item.project === project.key && !newer.has(item.id) && Object.keys(next).length < MAX_ITEMS) next[item.id] = item;
      }
      // A push that landed while the list was in flight is newer than the list.
      items = { ...next, ...Object.fromEntries(Object.entries(items).filter(([id]) => newer.has(id))) };
    }
    loaded = true;
    flushSync();
  }

  return {
    get items(): BacklogItem[] {
      return shownItems(Object.values(items));
    },
    get loaded() {
      return loaded;
    },
    get listError() {
      return listError;
    },
    get busy() {
      return busy;
    },
    /** The item with this id, as the host last said. */
    item(id: string): BacklogItem | null {
      return items[id] ?? null;
    },
    start(): void {
      if (unsubs.length) return;
      stopped = false;
      unsubs = [
        transport.on<Stamped & { item?: unknown }>('backlog:changed', (p) => {
          if (!ours(p)) return;
          const item = parseBacklogItem(p.item);
          if (!item) return;
          put(item);
          flushSync();
        }),
        transport.on<Stamped & { id?: unknown }>('backlog:removed', (p) => {
          if (!ours(p) || typeof p.id !== 'string') return;
          meanwhile.heard(p.id);
          if (!(p.id in items)) return;
          const { [p.id]: _gone, ...rest } = items;
          items = rest;
          flushSync();
        }),
        // The page's own link says nothing about the project's host behind it.
        transport.on<{ hosts?: unknown }>('hosts:changed', (p) => {
          if (!project.via || !Array.isArray(p?.hosts)) return;
          const host = p.hosts.find((h: { sessionManagerId?: unknown } | null) => h?.sessionManagerId === project.via) as { state?: unknown } | undefined;
          const back = hostAway && host?.state === 'online';
          hostAway = host?.state !== 'online';
          if (back) void list();
        }),
        transport.onLink((link, reconnected) => {
          if (link === 'connected' && reconnected) void list();
        })
      ];
      void list();
    },
    stop(): void {
      stopped = true;
      for (const u of unsubs) u();
      unsubs = [];
    },
    /**
     * Queues the agent on the project's host. Resolves to what to say: `{ ok: true, text, id }` with the item the
     * host answered (queued, or already starting), or `{ ok: false, text }` with the refusal in words.
     */
    async startAgent(input: StartAgentInput): Promise<{ ok: true; text: string; id: string } | { ok: false; text: string }> {
      if (busy) return { ok: false, text: 'Already starting one.' };
      const prompt = (input.prompt ?? '').trim();
      if (prompt.length > MAX_PROMPT_CHARS) return { ok: false, text: `The task is at most ${MAX_PROMPT_CHARS} characters.` };
      busy = true;
      flushSync();
      const outcome = await transport.request<{ item?: unknown }>('backlog:add', {
        project: project.key,
        agent: input.agent,
        priority: PRIORITY_FOR[input.when],
        ...(prompt ? { prompt } : {}),
        ...route()
      });
      busy = false;
      if (stopped) return { ok: false, text: '' };
      if (!outcome.ok) {
        flushSync();
        return { ok: false, text: refusalOf(outcome.error) };
      }
      const item = parseBacklogItem(outcome.value.item);
      if (!item) {
        flushSync();
        return { ok: false, text: 'The host did not say what became of it.' };
      }
      // A push may already have brought it further along (started); keep the newer word.
      const known = items[item.id];
      if (!known || isWaiting(known)) put(item);
      flushSync();
      return { ok: true, text: startedText(items[item.id] ?? item), id: item.id };
    }
  };
}

export type ProjectAgents = ReturnType<typeof createProjectAgents>;
