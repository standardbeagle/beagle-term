/**
 * Each project's notice queue (spec §6.5): what agents posted for the user — status updates, direct
 * answers, "your action needed" — mirrored per host. The daemon of the host whose terminal posted a
 * notice owns it (`notice.*`, `notices.db`); this store holds each host's set, merges hosts by the
 * window's project key, and sends the user's acts back: read, dismiss, press an action.
 *
 * On every `sm:connected` it asks `notice:list`, which also subscribes this window to
 * `notice:changed` / `notice:removed` for that host. Unread notices survive a reload and a daemon
 * restart because the daemon keeps them; nothing here is persisted.
 *
 * An unread `action` notice asks the user to do something, so it raises attention on the desktop
 * that shows the terminal which posted it (like needs-input), and is listed under Inbox › Needs you.
 * Reading or dismissing it puts the light down.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { onSessionManagerGone } from './session-manager-gone';
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { desktopStore } from './desktop.svelte';
import { attentionStore } from './attention.svelte';
import { windowKeyOf } from '$lib/utils/rail-projects';

export type NoticeKind = 'update' | 'answer' | 'action';
export type NoticeSeverity = 'info' | 'warning' | 'error';

export interface NoticeAction {
  id: string;
  label: string;
  /** `event`, `open-panel:<id>`, `open-file:<path>[:<line>]` or `command:<line>`. */
  effect: string;
}

export interface Notice {
  id: string;
  /** The daemon's project key; `projectKey` qualified by host is `windowKey`. */
  projectKey: string;
  windowKey: string;
  projectName: string;
  hostKey: string;
  kind: NoticeKind;
  severity: NoticeSeverity;
  category: string | null;
  key: string | null;
  title: string | null;
  /** The poster's one-line TL;DR, shown in narrow places (the rail) instead of the body. */
  summary: string | null;
  body: string | null;
  hasHtml: boolean;
  /** Where the host wrote the HTML page, for the viewer. */
  htmlPath: string | null;
  actions: NoticeAction[];
  from: { processId: string | null; name: string | null; agent: string | null };
  createdAt: string;
  updatedAt: string;
  readAt: string | null;
  pressed: { actionId: string; at: string } | null;
  /**
   * What it asked for no longer applies, and why — the daemon's verdict (`InboxRule`): `pressed` (an action
   * was pressed), `answered` (the user typed into, or answered, its terminal after it was posted),
   * `poster-gone` (its terminal ended and its buttons went only to it). A resolved notice is also read.
   */
  resolved: { reason: string; at: string } | null;
  /** The session manager it was heard through: the host's daemon is addressed by it. */
  sessionManagerId: string;
}

/** Bounds what one window holds from one host (the daemon keeps 2000). */
export const MAX_NOTICES_PER_HOST = 2000;

/**
 * Why a notice left: `withdrawn` (its poster took it down), `dismissed` (the user, here or in another
 * window), `over-cap` (the host's bound evicted it), `removed` (gone from a re-list, cause unknown).
 */
export type NoticeGoneReason = 'withdrawn' | 'dismissed' | 'over-cap' | 'removed';
export interface GoneNotice { notice: Notice; reason: NoticeGoneReason }
/** How many removed notices are remembered, so a view that showed one can say it went and why. */
export const MAX_GONE_NOTICES = 100;

const goneReasonOf = (v: unknown): NoticeGoneReason =>
  v === 'withdrawn' || v === 'dismissed' || v === 'over-cap' ? v : 'removed';

const hostOf = (connectionKey: string | null | undefined) => connectionKey || 'local';
const str = (v: unknown) => (typeof v === 'string' ? v : null);

/** A wire record made safe to hold, or null. */
export function parseNotice(raw: unknown, hostKey: string, sessionManagerId: string): Notice | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || typeof r.projectKey !== 'string') return null;
  const from = (r.from && typeof r.from === 'object' ? r.from : {}) as Record<string, unknown>;
  const pressed = r.pressed && typeof r.pressed === 'object' ? (r.pressed as Record<string, unknown>) : null;
  const resolved = r.resolved && typeof r.resolved === 'object' ? (r.resolved as Record<string, unknown>) : null;
  return {
    id: r.id,
    projectKey: r.projectKey,
    windowKey: windowKeyOf(r.projectKey, hostKey),
    projectName: str(r.projectName) ?? r.projectKey,
    hostKey,
    kind: r.kind === 'answer' || r.kind === 'action' ? r.kind : 'update',
    severity: r.severity === 'warning' || r.severity === 'error' ? r.severity : 'info',
    category: str(r.category),
    key: str(r.key),
    title: str(r.title),
    summary: str(r.summary),
    body: str(r.body),
    hasHtml: r.hasHtml === true,
    htmlPath: str(r.htmlPath),
    actions: Array.isArray(r.actions)
      ? (r.actions as unknown[]).flatMap((a): NoticeAction[] => {
          if (!a || typeof a !== 'object') return [];
          const x = a as Record<string, unknown>;
          return typeof x.id === 'string' && typeof x.label === 'string'
            ? [{ id: x.id, label: x.label, effect: typeof x.effect === 'string' ? x.effect : 'event' }]
            : [];
        })
      : [],
    from: { processId: str(from.processId), name: str(from.name), agent: str(from.agent) },
    createdAt: str(r.createdAt) ?? '',
    updatedAt: str(r.updatedAt) ?? str(r.createdAt) ?? '',
    readAt: str(r.readAt),
    pressed: pressed && typeof pressed.actionId === 'string' ? { actionId: pressed.actionId, at: str(pressed.at) ?? '' } : null,
    resolved: resolved && typeof resolved.reason === 'string' ? { reason: resolved.reason, at: str(resolved.at) ?? '' } : null,
    sessionManagerId
  };
}

/** Newest first. */
const newestFirst = (a: Notice, b: Notice) => b.updatedAt.localeCompare(a.updatedAt) || (a.id < b.id ? -1 : 1);

interface Stamped { sessionId?: string; sessionManagerId?: string }

/** Exported for tests that need a second window's copy; the app uses `notices`. */
export function createNoticesStore() {
  /** host → notice id → notice. */
  let byHost = $state<Record<string, Record<string, Notice>>>({});
  const hostOfManager = new Map<string, string>();
  let unsubs: Array<() => void> = [];
  /** The project whose queue the Projects lens shows, and the notice to bring into view. */
  let panel = $state<{ windowKey: string; noticeId: string | null; seq: number } | null>(null);
  /** Action notices whose attention is up: notice id → desktop. */
  const lit = new Map<string, string>();
  /** Hosts whose notice list has been heard: a notice absent from one is gone, not still loading. */
  let listedHosts = $state<Record<string, true>>({});
  /** `host\u0000id` → the last copy of a removed notice and why it went; oldest first, bounded. */
  let goneNotices = $state<Record<string, GoneNotice>>({});
  const goneKey = (host: string, id: string) => `${host}\u0000${id}`;

  function rememberGone(list: readonly Notice[], reason: NoticeGoneReason) {
    if (list.length === 0) return;
    const next = { ...goneNotices };
    for (const n of list) {
      delete next[goneKey(n.hostKey, n.id)];
      next[goneKey(n.hostKey, n.id)] = { notice: n, reason };
    }
    const keys = Object.keys(next);
    for (const k of keys.slice(0, Math.max(0, keys.length - MAX_GONE_NOTICES))) delete next[k];
    goneNotices = next;
  }

  /** A notice back under its id (a re-post by key, a re-list) is no longer gone. */
  function unforget(host: string, ids: readonly string[]) {
    if (!ids.some((id) => goneKey(host, id) in goneNotices)) return;
    const next = { ...goneNotices };
    for (const id of ids) delete next[goneKey(host, id)];
    goneNotices = next;
  }

  /** An action notice raises attention until it is read or gone (§6.5). */
  function syncAttention() {
    const want = new Map<string, Notice>();
    for (const h of Object.values(byHost))
      for (const n of Object.values(h)) if (n.kind === 'action' && !n.readAt) want.set(n.id, n);
    for (const [id, desktopId] of lit) {
      if (want.has(id)) continue;
      attentionStore.clear(desktopId, `notice:${id}`);
      lit.delete(id);
    }
    for (const [id, n] of want) {
      if (lit.has(id) || !n.from.processId) continue;
      const where = desktopStore.locateDaemonProcess(n.from.processId);
      if (!where) continue;
      attentionStore.request(where.desktopId, `notice:${id}`, n.title ?? `${n.projectName}: your action is needed`, {
        kind: 'needs-input', desktopName: where.desktopName, origin: { daemonProcessId: n.from.processId }
      });
      lit.set(id, where.desktopId);
    }
  }

  function stampOf(p: Stamped): { host: string; sm: string } | undefined {
    const sm = p.sessionManagerId ?? p.sessionId;
    if (!sm) return undefined;
    const known = hostOfManager.get(sm);
    if (known) return { host: known, sm };
    const model = sessionManagerStore.getSessionManager(sm);
    return model ? { host: hostOf(model.connectionKey), sm } : undefined;
  }

  function put(n: Notice) {
    const prior = byHost[n.hostKey] ?? {};
    if (!(n.id in prior) && Object.keys(prior).length >= MAX_NOTICES_PER_HOST) return;
    byHost = { ...byHost, [n.hostKey]: { ...prior, [n.id]: n } };
  }

  function drop(host: string, ids: readonly string[], reason: NoticeGoneReason) {
    const prior = byHost[host];
    if (!prior || !ids.some((id) => id in prior)) return;
    rememberGone(ids.flatMap((id) => (prior[id] ? [prior[id]] : [])), reason);
    const next = { ...prior };
    for (const id of ids) delete next[id];
    byHost = { ...byHost, [host]: next };
  }

  function changed(p: Stamped & { notice?: unknown }) {
    const s = stampOf(p);
    if (!s) return;
    const n = parseNotice(p.notice, s.host, s.sm);
    if (!n) return;
    put(n);
    unforget(n.hostKey, [n.id]);
    syncAttention();
    flushSync();
  }

  function removed(p: Stamped & { ids?: unknown; reason?: unknown }) {
    const s = stampOf(p);
    if (!s || !Array.isArray(p.ids)) return;
    drop(s.host, p.ids.filter((x): x is string => typeof x === 'string'), goneReasonOf(p.reason));
    syncAttention();
    flushSync();
  }

  async function refresh(sessionManagerId: string, connectionKey?: string | null): Promise<void> {
    const host = hostOf(connectionKey ?? sessionManagerStore.getSessionManager(sessionManagerId)?.connectionKey);
    hostOfManager.set(sessionManagerId, host);
    const outcome = await tryRequest<{ notices?: unknown[] }>('notice:list', { sessionManagerId });
    // A host whose daemon predates notices simply has none.
    if (!outcome.ok) return;
    const next: Record<string, Notice> = {};
    for (const raw of outcome.value.notices ?? []) {
      const n = parseNotice(raw, host, sessionManagerId);
      if (n && Object.keys(next).length < MAX_NOTICES_PER_HOST) next[n.id] = n;
    }
    // What left while this window was not listening: gone, for a reason nobody told us.
    rememberGone(Object.values(byHost[host] ?? {}).filter((n) => !(n.id in next)), 'removed');
    unforget(host, Object.keys(next));
    byHost = { ...byHost, [host]: next };
    if (!listedHosts[host]) listedHosts = { ...listedHosts, [host]: true };
    syncAttention();
    flushSync();
  }

  /** Groups notices by the session manager to address each host's daemon through. */
  function byManager(list: readonly Notice[]): Map<string, Notice[]> {
    const out = new Map<string, Notice[]>();
    for (const n of list) {
      const live = sessionManagerStore.getSessionManager(n.sessionManagerId)
        ? n.sessionManagerId
        : sessionManagerStore.managersOn(n.hostKey)[0]?.id ?? n.sessionManagerId;
      out.set(live, [...(out.get(live) ?? []), n]);
    }
    return out;
  }

  const allNotices = (): Notice[] => Object.values(byHost).flatMap((h) => Object.values(h)).sort(newestFirst);

  return {
    /** Every notice, newest first. */
    get all(): Notice[] {
      return allNotices();
    },
    get unread(): Notice[] {
      return allNotices().filter((n) => !n.readAt);
    },
    /** A project's notices (by the window's project key), newest first. */
    forProject(windowKey: string): Notice[] {
      return allNotices().filter((n) => n.windowKey === windowKey);
    },
    /** One notice by its host and id (ids are per host). */
    find(hostKey: string, id: string): Notice | undefined {
      return byHost[hostKey]?.[id];
    },
    /** Whether the host's list has been heard, so a notice absent from it is gone rather than loading. */
    listed(hostKey: string): boolean {
      return listedHosts[hostKey] === true;
    },
    /** The last copy of a notice that left, and why; undefined while it is live or never seen. */
    gone(hostKey: string, id: string): GoneNotice | undefined {
      return goneNotices[goneKey(hostKey, id)];
    },
    unreadCount(windowKey: string): number {
      let count = 0;
      for (const h of Object.values(byHost)) for (const n of Object.values(h)) if (n.windowKey === windowKey && !n.readAt) count++;
      return count;
    },
    /** Marks notices read. Resolves to the first refusal text, or null. */
    async markRead(list: readonly Notice[]): Promise<string | null> {
      const todo = list.filter((n) => !n.readAt);
      if (todo.length === 0) return null;
      // Read at once here; the host's notice.changed confirms it.
      const now = new Date().toISOString();
      for (const n of todo) put({ ...n, readAt: now });
      syncAttention();
      let refused: string | null = null;
      for (const [sessionManagerId, group] of byManager(todo)) {
        const outcome = await tryRequest('notice:read', { sessionManagerId, ids: group.map((n) => n.id) });
        if (!outcome.ok) refused ??= outcome.error.message;
      }
      return refused;
    },
    /** Dismisses notices: gone from the host. */
    async dismiss(list: readonly Notice[]): Promise<string | null> {
      let refused: string | null = null;
      for (const [sessionManagerId, group] of byManager(list)) {
        const outcome = await tryRequest('notice:dismiss', { sessionManagerId, ids: group.map((n) => n.id) });
        if (outcome.ok) drop(group[0].hostKey, group.map((n) => n.id), 'dismissed');
        else refused ??= outcome.error.message;
      }
      syncAttention();
      flushSync();
      return refused;
    },
    /** The user pressed one of a notice's actions: recorded on the host and reported to the poster. */
    async press(n: Notice, actionId: string): Promise<string | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest('notice:action', { sessionManagerId, id: n.id, actionId });
      return outcome.ok ? null : outcome.error.message;
    },
    /** The full notice, with its HTML page. */
    async get(n: Notice): Promise<{ html: string | null } | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<{ notice?: { html?: unknown } }>('notice:get', { sessionManagerId, id: n.id });
      return outcome.ok ? { html: str(outcome.value.notice?.html) } : null;
    },
    /** The queue the Projects lens shows (null: none). */
    get panel(): { windowKey: string; noticeId: string | null; seq: number } | null {
      return panel;
    },
    /** Shows a project's queue in the Projects lens; the rail switches to it. */
    openPanel(windowKey: string, noticeId: string | null = null) {
      panel = { windowKey, noticeId, seq: (panel?.seq ?? 0) + 1 };
    },
    closePanel() {
      panel = null;
    },
    refresh,
    changed,
    removed,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<Stamped & { notice?: unknown }>('notice:changed', changed),
        on<Stamped & { ids?: unknown; reason?: unknown }>('notice:removed', removed),
        on<{ sessionManagerId?: string; connectionKey?: string | null }>('sm:connected', (p) => {
          if (p.sessionManagerId) void refresh(p.sessionManagerId, p.connectionKey);
        }),
        onSessionManagerGone((id) => hostOfManager.delete(id))
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byHost = {};
      listedHosts = {};
      goneNotices = {};
      hostOfManager.clear();
      for (const [id, desktopId] of lit) attentionStore.clear(desktopId, `notice:${id}`);
      lit.clear();
      panel = null;
    }
  };
}

export const notices = createNoticesStore();
notices.start();
