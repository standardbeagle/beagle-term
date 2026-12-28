/**
 * The Inbox's store (spec v11 §3, phase 2a): its items, in order, built from what the rail graph
 * and the prompt stores already hold, plus the one piece of state the Inbox owns in 2a — the
 * cursor `Ctrl+Alt+J` and the pulse walk from. Kept here, not in a component, so it survives the
 * rail being collapsed or on another lens (§2.4).
 *
 * What needs the user is the window's ONE list (`needs-you.svelte.ts`, `utils/inbox-needs.ts`): the badge, the rows under Needs
 * you and Ctrl+Alt+J all go by it, as the bar and the planning pages do. That list is made from what is `seen` here, never from
 * what is shown.
 *
 * What the user snoozed is not in it (`posts.snoozed`). To review holds interruptions, notices and ended agent turns
 * (`turn-outcomes.svelte.ts`), which opening settles.
 */
import { clearedAsks } from './cleared-asks.svelte';
import { readAttention } from '$lib/utils/ask-attention';
import { isInterview } from './interview-popup.svelte';
import type { SurfaceKind } from './surfaces.svelte';
import { untrack } from 'svelte';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { hostKeyOfRoute } from './host-links.svelte';
import { connectionStore } from './connection.svelte';
import { interruptions, type Interruption } from './interruptions.svelte';
import { processStore } from './process.svelte';
import { authPromptStore } from './auth-prompts.svelte';
import { serverReplacePromptStore } from './server-replace-prompt.svelte';
import { secretConsentStore } from './secret-consent.svelte';
import { replaceFlows } from './replace-flows.svelte';
import { shutdownAlerts } from './shutdown-alerts.svelte';
import { railClock, railGraph } from './rail.svelte';
import { withEffectRoot } from '$lib/utils/effect-root.svelte';
import { turnOutcomes } from './turn-outcomes.svelte';
import { processActivity } from './process-activity.svelte';
import { noStatusWord } from '$lib/utils/activity-why';
import { withLocalTimes } from '$lib/utils/time-link';
import type { ProgramStatusRecord } from '$lib/terminal/program-status';
import { reviews } from './reviews.svelte';
import { unplacedStore } from './unplaced.svelte';
import { unplacedLabel } from '$lib/utils/unplaced';
import { readWhy } from '$lib/utils/activity-why';
import { notices } from './posts.svelte';
import { needsYou } from './needs-you.svelte';
import { inboxNeeds } from '$lib/utils/inbox-needs';
import { processRef } from '$lib/utils/needs-you';
import { asksUser, errandWaits, postSection, waitedForAs } from './post-model';
import { surfaceRoute } from '$lib/utils/post-open';
import { waitKey } from '$lib/utils/needs-you-list';
import { reviewPlaceName } from '$lib/utils/review-list';
import { titleWorthShowing } from '$lib/utils/terminal-context';
import {
  buildInbox,
  type DescribedTerminal,
  nextEligible,
  type InboxDaemonStop,
  type InboxEntry,
  type InboxHost,
  type InboxLists,
  type InboxPendingReplace,
  type InboxReview,
  type InboxSources,
  type InboxUnplaced,
  type InboxUnowned
} from '$lib/utils/inbox-items';

/**
 * Replaces waiting for their host's terminals to go idle: the daemon's until-idle replace plans (which survive a reload
 * and are seen from every window), and the ones this page started that the daemon has not reported yet.
 */
export function pendingReplaces(): InboxPendingReplace[] {
  const out = new Map<string, InboxPendingReplace>();
  for (const a of shutdownAlerts.alerts) {
    if (a.action !== 'replace' || !a.untilIdle || a.state !== 'pending') continue;
    out.set(a.hostKey, { hostKey: a.hostKey, working: a.working, needsInput: a.needsInput });
  }
  for (const i of connectionStore.replacements.values()) {
    if (i.phase === 'waiting' && !out.has(i.key)) out.set(i.key, { hostKey: i.key, working: null, needsInput: null });
  }
  // The backend's Drain → Replace → Continue flow: its phase and held count (it survives a reload; this page's own
  // view of the replace may not).
  for (const f of replaceFlows.flows.values()) {
    if (f.phase !== 'drain' && f.phase !== 'replace' && f.phase !== 'continue') continue;
    const prior = out.get(f.connectionKey);
    out.set(f.connectionKey, {
      hostKey: f.connectionKey,
      working: prior?.working ?? f.working,
      needsInput: prior?.needsInput ?? f.needsInput,
      phase: f.phase,
      held: f.held
    });
  }
  return [...out.values()];
}

/**
 * Terminals on no desktop that wait on the user. The live activity decides where the window has it (the list is only
 * asked for when a terminal or desktop changes, and on a poll); the list's own verdict stands in until then.
 */
export function waitingUnplaced(): InboxUnplaced[] {
  const out: InboxUnplaced[] = [];
  for (const host of unplacedStore.hosts) {
    for (const p of host.processes) {
      const live = processActivity.get(p.processId);
      if ((live?.state ?? p.state) !== 'needs-input') continue;
      // Shown since the list was read: its desktop's own row says it.
      if (desktopStore.locateDaemonProcessPane(p.processId)) continue;
      const why = live ? live.why : readWhy(p.why);
      out.push({
        daemonProcessId: p.processId,
        title: unplacedLabel(p),
        hostKey: host.key,
        hostLabel: host.label,
        ask: why?.detail ?? (live ? live.evidence : p.evidence) ?? null,
        since: why?.ageFrom,
        askId: (live ? processActivity.attentionOf(p.processId) : readAttention(p.attention))?.ask ?? null
      });
    }
  }
  return out;
}

/**
 * The panels a program waits on the user to answer. On a host that keeps posts each is a post, and the post says whether it still
 * needs the user; only a host from before posts is read by its surfaces.
 */
function reviewsNow(desktops: readonly { id: string; name: string }[]): InboxReview[] {
  const placed = (ownerProcessId: string) => {
    const pane = desktopStore.locateDaemonProcessPane(ownerProcessId);
    return {
      desktopName: pane ? desktops.find((d) => d.id === pane.desktopId)?.name ?? null : null,
      ref: pane ? processRef(pane) : null
    };
  };
  const asPosts = notices.all.flatMap((p): InboxReview[] => (p.surface && p.from.processId && asksUser(p) && !p.cleared ? [{
    ownerProcessId: p.from.processId,
    surfaceId: p.surface.id,
    title: waitedForAs(p),
    asker: p.from.name ?? p.from.agent,
    project: p.projectName || null,
    ...placed(p.from.processId),
    since: Date.parse(p.createdAt) || railClock.now,
    interview: isInterview({ kind: p.surface.kind as SurfaceKind, data: p.surface.data ?? {} }),
    notice: { windowKey: p.windowKey, noticeId: p.id }
  }] : []));
  const fromBefore = reviews.pending.filter((r) => surfaceRoute(r.surface) !== 'post').map((r): InboxReview => {
    const s = r.surface;
    return {
      ownerProcessId: s.ownerProcessId,
      surfaceId: s.id,
      title: s.title ?? s.id,
      asker: s.emitter?.name ?? null,
      project: reviewPlaceName(r.repo, r.cwd),
      ...placed(s.ownerProcessId),
      since: Date.parse(r.since) || railClock.now,
      interview: isInterview(s)
    };
  });
  return [...asPosts, ...fromBefore];
}

/** The app's stores, as the Inbox reads them. */
export function appInboxSources(returnedAt: InboxSources['returnedAt']): InboxSources {
  const graph = railGraph();
  const desktops = desktopStore.desktops.map((d) => ({ id: d.id, name: d.name }));

  // Hosts an open desktop runs on, with the label the rail already resolved.
  const inUse = new Map<string, string | null>();
  for (const d of desktops) for (const h of graph.hostsOf(d.id)) if (!inUse.has(h.key)) inUse.set(h.key, h.label);

  const hosts: InboxHost[] = [];
  for (const key of connectionStore.connectionStates.keys()) {
    if (key === 'local') continue;
    const cell = graph.hostCell(key);
    if (!cell) continue;
    hosts.push({ key, label: inUse.get(key) ?? labelFromManagers(key), cell, inUse: inUse.has(key) });
  }

  const byId = new Map(interruptions.interruptions.map((i) => [i.id, i]));
  const unowned: InboxUnowned[] = [];
  for (const u of graph.unownedInterruptions()?.items ?? []) {
    if (u.reason === 'daemon-stopped') continue;
    const full = byId.get(u.id);
    if (u.reason === 'held-elsewhere') {
      unowned.push(heldElsewhereSource(u.id, u.sessionIds[0] ?? full?.sessionIds[0], full));
      continue;
    }
    unowned.push({ id: u.id, reason: u.reason, what: full?.what, at: full?.at?.getTime() });
  }

  const daemonStops: InboxDaemonStop[] = interruptions.interruptions
    .filter((i) => i.reason === 'daemon-stopped')
    .map((i) => {
      const sm = sessionManagerStore.getSessionManager(i.sessionManagerId);
      return { id: i.id, hostKey: hostKeyOfRoute(i.sessionManagerId) ?? null, hostLabel: sm?.hostLabel ?? null, at: i.at?.getTime() };
    });

  return {
    desktops,
    nodesOf: (id) => graph.nodesOf(id),
    unplaced: waitingUnplaced(),
    askOf: (id) => processActivity.attentionOf(id)?.ask ?? null,
    whyWaits: (id) => processActivity.telemetryCell(id)?.evidence,
    isIgnored: (id) => processActivity.attentionOf(id)?.ignored ?? false,
    isCleared: (key) => clearedAsks.has(key),
    credentials: authPromptStore.credentials,
    credentialDialogOpen: !!authPromptStore.credential,
    replaces: serverReplacePromptStore.pending,
    replaceDialogOpen: serverReplacePromptStore.dialogOpen && !authPromptStore.credential,
    secrets: secretConsentStore.waiting,
    secretDialogs: secretConsentStore.pending.filter((q) => q.kind === 'lend').map((q) => q.connectionKey),
    hosts,
    unowned,
    daemonStops,
    pendingReplaces: pendingReplaces(),
    outcomes: turnOutcomes.all.flatMap((o) => {
      const where = desktopStore.locateDaemonProcess(o.daemonProcessId);
      if (!where) return [];
      const about = titleWorthShowing(processActivity.telemetryCell(o.daemonProcessId)?.title, where.label);
      return [{ daemonProcessId: o.daemonProcessId, desktopId: where.desktopId, kind: o.kind, about, said: o.said, at: o.at }];
    }),
    reviews: reviewsNow(desktops),
    // A post that is a panel its terminal waits on is a review above.
    projectNotices: notices.inInbox.filter((n) => n.surface === null).map((n) => ({
      id: n.id,
      windowKey: n.windowKey,
      projectName: n.projectName,
      kind: n.kind,
      asks: asksUser(n),
      stands: errandWaits(n),
      section: postSection(n),
      severity: n.severity,
      title: n.title ?? (n.body && withLocalTimes(n.body))?.replace(/\s+/g, ' ').trim().slice(0, 80) ?? (n.hasHtml ? 'Page' : 'Notice'),
      from: n.from.name ?? n.from.agent,
      since: Date.parse(n.updatedAt) || railClock.now
    })),
    describe: describeTerminal,
    backgroundOf: (id) => processActivity.telemetryCell(id)?.background,
    inBackground: (id) => processActivity.telemetryCell(id)?.phase === 'background',
    noStatusOf: (id) => {
      const cell = processActivity.telemetryCell(id);
      return noStatusWord(cell?.agent, processActivity.statusCell(id)?.state, cell?.why);
    },
    returnedAt,
    now: railClock.now
  };
}

/**
 * What the daemon has said about a terminal, as the Inbox card reads it (docs/design/terminal-names.md): its name,
 * agent, project, own words and turn start. Undefined until the daemon has named it — the row keeps the rail's title.
 */
export function describeTerminal(id: string): DescribedTerminal | undefined {
  const named = processActivity.nameOf(id);
  if (!named) return undefined;
  const cell = processActivity.telemetryCell(id);
  return {
    name: named.name,
    nameSource: named.nameSource,
    commandLine: named.commandLine ?? null,
    agent: cell?.agent ?? null,
    title: cell?.title ?? null,
    // The activity record's project, else where the daemon last placed it: a plain shell keeps no activity record.
    project: cell?.project ? { name: cell.project.name }
      : processActivity.placeOf(id)?.project ? { name: processActivity.placeOf(id)!.project!.name } : null,
    status: cell?.status ?? null,
    programStatus: programStatusLine(cell?.programStatus),
    evidence: cell?.evidence ?? null,
    turnStartedAt: cell?.turnStartedAt ?? null
  };
}

/** The program's own words from its status records: the root's message, else the first working record's title. */
export function programStatusLine(records: readonly ProgramStatusRecord[] | undefined): string | null {
  if (!records?.length) return null;
  const root = records.find((r) => r.id === null);
  const said = root?.msg?.trim() || records.find((r) => r.state === 'working' && (r.msg || r.title))?.msg?.trim()
    || records.find((r) => r.state === 'working' && r.title)?.title?.trim();
  return said || null;
}

/**
 * What a "held in another window" card is named and placed by: the terminal's daemon id (the shared descriptor
 * reads the daemon's facts about it), its host, the client holding it, and the pane this page shows it in.
 */
function heldElsewhereSource(id: string, sessionId: string | undefined, full: Interruption | undefined): InboxUnowned {
  const smId = (sessionId && processStore.getProcess(sessionId)?.sessionManagerId) || full?.sessionManagerId || '';
  const hostKey = smId ? sessionManagerStore.getSessionManager(smId)?.connectionKey ?? null : null;
  const pane = sessionId ? desktopStore.locateDaemonProcessPane(sessionId) : undefined;
  const where = sessionId ? desktopStore.locateDaemonProcess(sessionId) : undefined;
  return {
    id,
    reason: 'held-elsewhere',
    what: full?.what,
    at: full?.at?.getTime(),
    sessionId,
    hostKey,
    holderClientId: full?.holderClientId,
    ref: pane ? processRef(pane) : null,
    desktopName: where?.desktopName ?? null,
    label: where?.label ?? null
  };
}

function labelFromManagers(key: string): string | null {
  return sessionManagerStore.managersOn(key)[0]?.hostLabel ?? null;
}

function createInboxStore() {
  /**
   * When each To-review row first appeared: its order key, set once (§3.2, §3.9 — the list changes
   * by insert and remove only). Plain, not reactive: it is read by the derivation that writes it.
   */
  const firstSeen = new Map<string, number>();
  const returnedAt = (key: string, fallback: number) => {
    const at = firstSeen.get(key);
    if (at !== undefined) return at;
    firstSeen.set(key, fallback);
    return fallback;
  };

  /** The thread key `Ctrl+Alt+J` last went to. */
  let cursor = $state<string | null>(null);

  const seen = $derived.by<InboxLists>(() => {
    const built = buildInbox(appInboxSources(returnedAt));
    // A row that left lets its key go, so it comes back new rather than at its old place.
    untrack(() => {
      const live = new Set(built.review.map((e) => e.key));
      for (const k of firstSeen.keys()) if (!live.has(k)) firstSeen.delete(k);
    });
    return built;
  });

  const shown = $derived(inboxNeeds(seen, needsYou.list));

  return {
    /** What the window itself sees, which the one list is made from. */
    get seen(): InboxLists {
      return seen;
    },
    get lists(): InboxLists {
      return shown.lists;
    },
    /** Needs-you items that count: what Ctrl+Alt+J and the pulse walk. */
    get eligible(): InboxEntry[] {
      return shown.counted;
    },
    /** How many need the user: the lens badge and the heading. */
    get count(): number {
      return shown.total;
    },
    /** How many of them have no row, because their host lists only its longest waiting. */
    get notListed(): number {
      return shown.total - shown.counted.length;
    },
    /** How many were put away here and still wait. */
    get hidden(): number {
      return needsYou.list?.hidden.length ?? 0;
    },
    showHidden(): void {
      clearedAsks.restore((needsYou.list?.hidden ?? []).map(waitKey));
    },
    get cursor(): string | null {
      return cursor;
    },
    /** The next eligible item after the cursor; moves the cursor to it. */
    advance(): InboxEntry | undefined {
      const next = nextEligible(shown.counted, cursor);
      if (next) cursor = next.key;
      return next;
    },
    /** Test seam. */
    reset() {
      cursor = null;
      firstSeen.clear();
    }
  };
}

let store: ReturnType<typeof createInboxStore> | null = null;

/**
 * The app's Inbox, created on first use from a component's script (it derives from the rail
 * graph, which must exist first) and kept for the life of the page.
 */
export function inboxStore(): ReturnType<typeof createInboxStore> {
  if (!store) {
    railGraph();
    store = withEffectRoot(createInboxStore).value;
  }
  return store;
}
