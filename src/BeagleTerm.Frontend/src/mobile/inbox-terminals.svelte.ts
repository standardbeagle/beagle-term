import { flushSync } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { notSentAway } from '$lib/stores/given-list.svelte';
import { createPushedMeanwhile } from '$lib/utils/pushed-meanwhile';
import { questionInLines } from './screen-model';
import type { Asks } from './typing';
import { hostLabelOf } from '$lib/utils/host-name';
import { chosenName } from '$lib/utils/card-identity';
import { cardLooks, type CardLook } from './card-facts';
import { hostWorthShowing } from '$lib/utils/card-identity';
import type { RunProject } from './run-command.svelte';
import { parseActivity, hasPlaceFacts, THIS_COMPUTER, type RowHost, type TerminalActivity } from './inbox-model';
import type { InboxHosts, Stamped } from './inbox-hosts.svelte';

const PREVIEW_LINES = 4;

interface ActivityListReply {
  processes?: unknown[];
}

interface PreviewReply {
  result?: { previews?: Record<string, { lines?: unknown }> };
  previews?: Record<string, { lines?: unknown }>;
}

/** Where a terminal is shown: the name its desktop gives it, and that desktop's name. */
interface TerminalPlace {
  name: string | null;
  /** The name the user gave it (Rename), when they did: a name that is only its command is not one. */
  given?: string | null;
  desktop: string;
  /** It is that desktop's console (CardPlace.console). */
  console?: { target: string | null };
}

interface ListedDesktops {
  status?: string;
  desktops?: Array<{
    name?: unknown;
    detachedAt?: unknown;
    processes?: Array<{ id?: unknown; name?: unknown; nameSource?: unknown; command?: unknown; daemonProcessId?: unknown;
      role?: unknown; console?: { target?: unknown } | null }>;
    attachments?: Array<{ id?: unknown; kind?: unknown; command?: unknown }>;
  }>;
}

/** How soon a terminal nobody has named sends the desktops to be listed again (a burst is one listing). */
const PLACES_DEBOUNCE_MS = 2000;

const OLDER_SERVER = 'The session server it runs on is an older version that cannot clear or ignore this. Update it, then try again.';

export type InboxTerminals = ReturnType<typeof createInboxTerminals>;

interface TerminalsOptions {
  transport: MobileTransport;
  hosts: InboxHosts;
  clock: () => number;
  visible: () => boolean;
  stopped: () => boolean;
  /** Lists a host again: a push introduced a terminal no listing has described. */
  describe(routing: string | null): void;
}

/** Every host's terminals: what each does now, where a desktop shows it, and the prompt lines of one that waits. */
export function createInboxTerminals({ transport, hosts: { fromHiddenHost, rowHostOf, isOffline }, clock, visible, stopped, describe }: TerminalsOptions) {
  let activity = $state<Record<string, TerminalActivity>>({});
  let previews = $state<Record<string, string[]>>({});
  /** Daemon process id → where it is shown (`desktop:list`: a read; no row is written). */
  let places = $state<Record<string, TerminalPlace>>({});
  let placesTimer: ReturnType<typeof setTimeout> | null = null;
  let previewInFlight = false;
  /** How often the link was lost: what was heard before is not what is so now (`sameMoment`). */
  let drops = 0;
  /** What was announced while a listing was out, by process id. */
  const meanwhile = createPushedMeanwhile();

  /** Every terminal's card identity, disambiguated across all of them (one rule, `card-identity.ts`). */
  const looks = $derived(cardLooks(Object.values(activity), (id) => places[id], (key) => hostLabelOf(key)));
  /** Whether a card names its host: the one rule (`hostWorthShowing`) over every terminal the phone holds. */
  const showsHost = $derived(hostWorthShowing(Object.values(activity).map((a) => a.hostKey)));

  async function listDesktops(): Promise<void> {
    const outcome = await transport.request<ListedDesktops>('desktop:list', {}, {
      resultTypes: ['desktop:listed'],
      errorTypes: ['desktop:list:error']
    });
    if (stopped() || !outcome.ok || outcome.value.status !== 'ok') return;
    const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
    const next: Record<string, TerminalPlace> = {};
    for (const d of outcome.value.desktops ?? []) {
      const desktop = str(d.name) ?? 'Desktop';
      for (const p of d.processes ?? []) {
        // With no command to compare against, only a name the layout says the user chose counts as one.
        const place = { name: str(p.name), given: chosenName(str(p.name), str(p.command) ?? str(p.name), str(p.nameSource)), desktop,
          ...(p.role === 'cli' ? { console: { target: str(p.console?.target) } } : {}) };
        for (const id of [str(p.daemonProcessId), str(p.id)]) if (id) next[id] = place;
      }
      // Terminals and chats a tab shows inline: named by what they run.
      for (const a of d.attachments ?? []) {
        const id = str(a.id);
        // `/x claude --continue` is claude: a slash command names how it was started, not what runs.
        const words = str(a.command)?.trim().split(/\s+/) ?? [];
        const command = (words[0]?.startsWith('/') && words.length > 1 ? words[1] : words[0]?.replace(/^\//, '')) || null;
        if (id && !next[id]) next[id] = { name: command ?? str(a.kind), desktop };
      }
    }
    places = next;
    flushSync();
  }

  /** Terminals a re-listing has been asked for, so one in no folder at all does not ask again and again. */
  const describedAsked: Record<string, true> = {};
  const describeTimers = new Map<string | null, ReturnType<typeof setTimeout>>();

  /** A terminal a push introduced: list its host again (debounced per host) so its row carries its project. */
  function describeSoon(id: string, routing: string | null): void {
    describedAsked[id] = true;
    if (describeTimers.has(routing) || stopped()) return;
    describeTimers.set(routing, setTimeout(() => {
      describeTimers.delete(routing);
      if (!stopped()) describe(routing);
    }, PLACES_DEBOUNCE_MS));
  }

  /** Terminals a listing has been asked for: one no desktop shows (unplaced) does not ask again and again. */
  const placeAsked = new Set<string>();

  /** A terminal the last listing did not name: list again, once a burst is over. */
  function placeSoon(id: string): void {
    if (placeAsked.has(id)) return;
    placeAsked.add(id);
    if (placesTimer || stopped()) return;
    placesTimer = setTimeout(() => {
      placesTimer = null;
      void listDesktops();
    }, PLACES_DEBOUNCE_MS);
  }

  /**
   * What is true now (W3-contract.md §3.4): every terminal's activity, so one already waiting on the user shows at
   * once rather than at its next change. A terminal the listing no longer has is gone.
   */
  async function list(via: Record<string, unknown>, host: RowHost): Promise<void> {
    const asked = activity;
    const answered = meanwhile.asking();
    const outcome = await transport.request<ActivityListReply>('process:listActivity', via);
    const pushed = answered();
    if (stopped() || !outcome.ok) return;
    const at = clock();
    const listedRows: Record<string, TerminalActivity> = {};
    for (const raw of outcome.value.processes ?? []) {
      const id = raw && typeof raw === 'object' ? (raw as { processId?: unknown }).processId : undefined;
      if (typeof id !== 'string') continue;
      const row = parseActivity(raw, at, activity[id], host);
      // Every live terminal, whatever its state: one the classifier has no word for yet (a shell that has drawn
      // nothing) is still a terminal the user can open.
      if (row) listedRows[id] = row;
    }
    const next: Record<string, TerminalActivity> = {};
    for (const [id, current] of Object.entries(activity)) {
      // Another host's rows are not this listing's to replace.
      if (current.hostKey !== host.key) next[id] = current;
      // A push that landed while the listing was out is newer than it; one from before the listing yields to it.
      else if (current !== asked[id]) next[id] = current;
    }
    for (const [id, row] of Object.entries(listedRows)) {
      // One that ended meanwhile is in a listing from before it did.
      if (id in next || pushed.has(id)) continue;
      // The listing says how the turn stands, no outcome included: one kept from before would outlive its turn.
      // Its title, agent and project may be missing, and what a push already said of those is kept.
      const prior = activity[id];
      next[id] = prior ? { ...row, title: row.title ?? prior.title, agent: row.agent ?? prior.agent, project: row.project ?? prior.project } : row;
    }
    activity = next;
    if (Object.keys(previews).some((id) => !(id in next))) {
      const kept: Record<string, string[]> = {};
      for (const [id, lines] of Object.entries(previews)) if (id in next) kept[id] = lines;
      previews = kept;
    }
    flushSync();
    for (const id of Object.keys(next)) if (!(id in places)) placeSoon(id);
    void pollPreviews();
  }

  function apply(raw: unknown): void {
    const id = raw && typeof raw === 'object' ? (raw as { processId?: unknown }).processId : undefined;
    if (typeof id !== 'string') return;
    if (fromHiddenHost(raw as Stamped)) return;
    const host = rowHostOf(raw as Stamped);
    const prev = activity[id];
    const next = parseActivity(raw, clock(), prev, host);
    if (!next) {
      forget(id);
      return;
    }
    activity = { ...activity, [id]: next };
    flushSync();
    // A push names the project but not its branch or folder (the listing does): a terminal no listing has described yet
    // — one started since — has its host listed again, once a burst is over, so its card leads with where it works.
    if (!(prev && hasPlaceFacts(prev)) && !(id in describedAsked)) describeSoon(id, host.via);
    // Desktops are this computer's (a remote host's places are not listed yet), so only a local terminal asks.
    if (host.via === null && !(id in places)) placeSoon(id);
    if (next.state === 'needs-input') void pollPreviews();
  }

  function forget(id: string): void {
    meanwhile.heard(id);
    if (!(id in activity) && !(id in previews)) return;
    const { [id]: _a, ...restA } = activity;
    const { [id]: _p, ...restP } = previews;
    activity = restA;
    previews = restP;
    flushSync();
  }

  /** The terminals whose rows show a prompt: waiting on the user, or ended their turn on a question. */
  function previewTargets(): Map<string, string[]> {
    const bySm = new Map<string, string[]>();
    for (const a of Object.values(activity)) {
      if (a.state !== 'needs-input' && a.outcome?.kind !== 'asked') continue;
      // Asked of the host it runs on: a remote host's route id, else this computer's session manager.
      const sm = a.via ?? a.sessionManagerId ?? '';
      bySm.set(sm, [...(bySm.get(sm) ?? []), a.processId]);
    }
    return bySm;
  }

  /** The prompts of these terminals of one host, as they are now. None (an older daemon, a refusal) is not a broken terminal: the row shows its evidence. */
  async function readPreviews(sm: string, ids: string[]): Promise<Record<string, string[]>> {
    const outcome: RpcOutcome<PreviewReply> = await transport.request<PreviewReply>(
      'process:preview',
      { processIds: ids, ...(sm ? { sessionManagerId: sm } : {}) },
      { timeoutMs: 5000 }
    );
    const read: Record<string, string[]> = {};
    if (!outcome.ok) return read;
    for (const [id, p] of Object.entries(outcome.value.result?.previews ?? outcome.value.previews ?? {})) {
      if (Array.isArray(p?.lines)) read[id] = (p.lines as unknown[]).filter((l): l is string => typeof l === 'string').slice(-PREVIEW_LINES);
    }
    return read;
  }

  async function pollPreviews(): Promise<void> {
    if (previewInFlight || stopped() || !visible()) return;
    const targets = previewTargets();
    if (targets.size === 0) return;
    previewInFlight = true;
    try {
      const fresh: Record<string, string[]> = {};
      await Promise.all(
        [...targets].map(async ([sm, ids]) => {
          Object.assign(fresh, await readPreviews(sm, ids));
        })
      );
      if (stopped()) return;
      const live = new Set([...targets.values()].flat());
      const next: Record<string, string[]> = {};
      let changed = false;
      for (const id of live) {
        const v = fresh[id] ?? previews[id];
        if (v) next[id] = v;
        if (v !== previews[id] && JSON.stringify(v) !== JSON.stringify(previews[id])) changed = true;
      }
      if (changed || Object.keys(next).length !== Object.keys(previews).length) {
        previews = next;
        flushSync();
      }
    } finally {
      previewInFlight = false;
    }
  }

  /**
   * What a terminal waits for: an answer given to it must not go to the next thing it asks. Its prompt is read again
   * when that is asked; where it cannot be, what this phone last heard counts, unless the link was lost since.
   * A terminal no longer listed is the session server's to refuse.
   */
  function sameMoment(at: TerminalActivity): () => Promise<Asks> {
    const { processId } = at;
    const waitsFor = (lines: string[] | undefined) => {
      const a = activity[processId];
      return a ? JSON.stringify([a.state, a.since, a.outcome?.at, a.state === 'needs-input' ? a.evidence : null, questionInLines(lines)]) : null;
    };
    const asked = waitsFor(previews[processId]);
    const seen = drops;
    return async () => {
      const lines = (await readPreviews(at.via ?? at.sessionManagerId ?? '', [processId]))[processId];
      if (!lines && drops !== seen) return 'unknown';
      const now = waitsFor(lines ?? previews[processId]);
      return now === null || now === asked ? 'same' : 'changed';
    };
  }

  /** An agent's ended turn was read: its row leaves (the daemon's next `process:activity` carries no outcome). */
  function dropOutcome(processId: string): void {
    const a = activity[processId];
    if (a?.outcome) activity = { ...activity, [processId]: { ...a, outcome: null } };
  }

  /** The route a terminal's daemon is reached by: a remote host's route id, else this computer's session manager. */
  const terminalRoute = (a: TerminalActivity): string | null => a.via ?? a.sessionManagerId ?? null;

  /**
   * Clears a terminal's ask, or ignores it, on its daemon. The row changes with the daemon's own report, never here:
   * every window and phone then says the same. Resolves to the refusal in words, or null.
   */
  async function setAttention(a: TerminalActivity, what: { clear: number } | { ignored: boolean }): Promise<string | null> {
    if (isOffline(a.hostKey)) return notSentAway(hostLabelOf(a.hostKey));
    const route = terminalRoute(a);
    const outcome = await transport.request('process:set-attention', { processId: a.processId, ...what, ...(route ? { sessionManagerId: route } : {}) });
    if (outcome.ok) return null;
    return (outcome.error.payload as { code?: string } | undefined)?.code === 'unsupported' ? OLDER_SERVER : outcome.error.message;
  }

  /** Starts a shell in the project's folder and lists it; nothing opens. Null when this page is going away. */
  async function start(project: RunProject, shell?: string): Promise<{ processId: string } | { refused: string } | null> {
    const outcome = await transport.request<{ processId?: string; sessionManagerId?: string | null }>('process:spawnInProject', {
      project: project.key,
      ...(shell ? { shell } : {}),
      ...(project.via ? { sessionManagerId: project.via } : {})
    });
    if (stopped()) return null;
    if (!outcome.ok) return { refused: outcome.error.message };
    const processId = outcome.value.processId;
    if (!processId) return { refused: 'Your computer did not start the terminal.' };
    if (!activity[processId]) {
      const host: RowHost = project.via ? { key: project.hostKey, via: project.via } : THIS_COMPUTER;
      const row = parseActivity(
        { processId, sessionManagerId: outcome.value.sessionManagerId ?? null, state: 'idle', project: { key: project.key, name: project.name } },
        clock(),
        undefined,
        host
      );
      if (row) activity = { ...activity, [processId]: row };
    }
    return { processId };
  }

  /** A console pointed at another machine: its card names the new one. */
  function desktopChanged(p: Pick<ListedDesktops, 'desktops'>): void {
    const moved = (p.desktops ?? []).some((d) => (d.processes ?? []).some((row) => row.role === 'cli' && typeof row.id === 'string'
      && places[row.id]?.console && (row.console?.target ?? null) !== places[row.id].console!.target));
    if (moved) void listDesktops();
  }

  function dropHost(key: string): void {
    const keptActivity: Record<string, TerminalActivity> = {};
    for (const [id, a] of Object.entries(activity)) if (a.hostKey !== key) keptActivity[id] = a;
    const keptPreviews: Record<string, string[]> = {};
    for (const [id, lines] of Object.entries(previews)) if (id in keptActivity) keptPreviews[id] = lines;
    activity = keptActivity;
    previews = keptPreviews;
  }

  return {
    /** Each terminal as last heard, by process id. */
    get activity(): Readonly<Record<string, TerminalActivity>> { return activity; },
    get previews(): Readonly<Record<string, string[]>> { return previews; },
    place: (processId: string): TerminalPlace | undefined => places[processId],
    look: (processId: string): CardLook | undefined => looks.get(processId),
    showsHost: (hostKey: string | null | undefined): boolean => showsHost(hostKey),
    linkLost(): void { drops++; },
    listDesktops, desktopChanged, list, apply, forget, dropHost, pollPreviews, sameMoment, dropOutcome, terminalRoute, setAttention, start,
    stop(): void {
      if (placesTimer) clearTimeout(placesTimer);
      for (const t of describeTimers.values()) clearTimeout(t);
      describeTimers.clear();
      placesTimer = null;
    }
  };
}
