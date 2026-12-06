/**
 * Review panels: what is waiting on the user's answer, and what was answered (the archive).
 *
 * Pending reviews are read off the surfaces store (the daemon marks them: `review.state`). The archive is a
 * view over the posts store: a surface its emitter waited on is a post, and a closed one is the record of what
 * was asked and how it ended (`posts.closed`). Only a host whose daemon predates posts still has the old
 * archive (`surface.archiveList` / `.archiveGet`, its `reviews.db`), mirrored here as before — re-read on
 * every `sm:connected` and kept current by `surface:archived` / `surface:archiveRemoved`, an entry held once
 * by archive id however many tabs reach its host.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { onSessionManagerGone } from './session-manager-gone';
import { tryRequest } from './rpc';
import { surfaces } from './surfaces.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { posts, type Post } from './posts.svelte';
import {
  groupReviews, parseArchived, pendingOf,
  type ArchivedReview, type PendingReview, type ReviewGroup
} from '$lib/utils/review-list';

/** What one window holds of the archive (the daemon keeps up to 1000 per host). */
export const MAX_ARCHIVED = 2000;

interface ArchivedPayload { entry?: unknown; sessionId?: string; sessionManagerId?: string }
interface ArchiveRemovedPayload { archiveIds?: unknown; sessionId?: string; sessionManagerId?: string }
interface ArchiveListResult { entries?: unknown[] }
interface ArchiveGetResult { entry?: unknown }

function hostOf(p: { sessionId?: string; sessionManagerId?: string }): string | undefined {
  return p.sessionManagerId ?? p.sessionId;
}

/** A closed surface post as the archive entry it replaced (archive id = post id, as the daemon's wrapper says). */
export function archivedOf(p: Post): ArchivedReview | null {
  if (!p.surface || !p.from.processId) return null;
  return {
    archiveId: p.id,
    id: p.surface.id,
    ownerProcessId: p.from.processId,
    emitterName: p.from.name,
    kind: p.surface.kind,
    title: p.title,
    outcome: p.state === 'answered' ? 'submitted' : p.state === 'dismissed' ? 'dismissed' : 'withdrawn',
    actionId: p.answer?.actionId ?? null,
    actionLabel: p.answer?.label ?? null,
    values: p.answer?.values ?? null,
    ...(p.surface.data ? { data: p.surface.data } : {}),
    cwd: p.cwd,
    repo: p.repo && typeof p.repo.state === 'string' ? (p.repo as unknown as ArchivedReview['repo']) : null,
    askedAt: p.createdAt,
    closedAt: p.answer?.at || p.resolved?.at || p.updatedAt,
    saved: true,
    sessionManagerId: p.sessionManagerId
  };
}

function createReviewsStore() {
  /** archiveId → entry. */
  let byId = $state<Record<string, ArchivedReview>>({});
  /** archiveId → the session managers it was heard through. Plain: bookkeeping, not rendered. */
  const via = new Map<string, Set<string>>();
  /** The review the archive viewer shows (fetched whole), or null. */
  let viewing = $state<ArchivedReview | null>(null);
  let unsubs: Array<() => void> = [];

  function hold(entry: ArchivedReview): boolean {
    const hosts = via.get(entry.archiveId) ?? new Set<string>();
    hosts.add(entry.sessionManagerId);
    via.set(entry.archiveId, hosts);
    if (byId[entry.archiveId]) return false;
    if (Object.keys(byId).length >= MAX_ARCHIVED) return false;
    byId = { ...byId, [entry.archiveId]: entry };
    return true;
  }

  function release(archiveId: string, host: string | null) {
    const hosts = via.get(archiveId);
    if (host && hosts) {
      hosts.delete(host);
      if (hosts.size > 0) {
        // Still reachable through another tab on that host: answer through it from now on.
        const entry = byId[archiveId];
        if (entry && entry.sessionManagerId === host) byId = { ...byId, [archiveId]: { ...entry, sessionManagerId: [...hosts][0] } };
        return;
      }
    }
    via.delete(archiveId);
    if (archiveId in byId) {
      const { [archiveId]: _gone, ...rest } = byId;
      byId = rest;
    }
  }

  /** Whether a session manager's host keeps posts: its archive is the posts store's, not this one. */
  const keepsPosts = (sessionManagerId: string): boolean =>
    posts.keepsPosts(sessionManagerStore.getSessionManager(sessionManagerId)?.connectionKey || 'local');

  function archived(p: ArchivedPayload) {
    const host = hostOf(p);
    if (!host || keepsPosts(host)) return;
    const entry = parseArchived(p.entry, host);
    if (!entry) return;
    hold(entry);
    flushSync();
  }

  function archiveRemoved(p: ArchiveRemovedPayload) {
    if (!Array.isArray(p.archiveIds)) return;
    // Evicted on the HOST: gone for every tab that reaches it.
    for (const id of p.archiveIds) if (typeof id === 'string') release(id, null);
    if (viewing && !byId[viewing.archiveId]) viewing = null;
    flushSync();
  }

  function replaceHost(host: string, list: unknown[]) {
    for (const [id, hosts] of via) if (hosts.has(host)) release(id, host);
    for (const raw of list) {
      const e = parseArchived(raw, host);
      if (e) hold(e);
    }
    flushSync();
  }

  function forgetHost(host: string) {
    for (const [id, hosts] of [...via]) if (hosts.has(host)) release(id, host);
    flushSync();
  }

  async function refresh(sessionManagerId: string): Promise<void> {
    // Let the posts store ask first: a host that keeps posts has its closed questions there.
    await Promise.resolve();
    if ((await posts.whenListed(sessionManagerId)) === 'posts') {
      forgetHost(sessionManagerId);
      return;
    }
    const outcome = await tryRequest<ArchiveListResult>('surface:listArchive', { sessionManagerId });
    // A daemon from before reviews has no archive: nothing to show, not an error.
    if (outcome.ok) replaceHost(sessionManagerId, outcome.value.entries ?? []);
  }

  const hostKeyOf = (sessionManagerId: string): string | null =>
    sessionManagerStore.getSessionManager(sessionManagerId)?.connectionKey ?? null;

  // Plain getters, as in the surfaces store: a component reads them through `$derived`, and a
  // module-level derived read outside any effect can hand back a stale value.
  const pendingNow = (): PendingReview[] => pendingOf(surfaces.all);
  const archiveNow = (): ArchivedReview[] => {
    const fromPosts = posts.closed.flatMap((p) => archivedOf(p) ?? []);
    const ids = new Set(fromPosts.map((e) => e.archiveId));
    return [...fromPosts, ...Object.values(byId).filter((e) => !ids.has(e.archiveId))]
      .sort((a, b) => b.closedAt.localeCompare(a.closedAt));
  };

  return {
    /** Surfaces waiting on the user, oldest ask first. */
    get pending(): PendingReview[] {
      return pendingNow();
    },
    /** Closed reviews on every connected host, newest first. */
    get archive(): ArchivedReview[] {
      return archiveNow();
    },
    /** Both, grouped by project (the Projects lens's key). */
    get groups(): ReviewGroup[] {
      return groupReviews(pendingNow(), archiveNow(), hostKeyOf);
    },
    get viewing(): ArchivedReview | null {
      return viewing;
    },
    /** Opens the read-only viewer on one archived review, fetching what it asked. Resolves to an error, or null. */
    async open(entry: ArchivedReview): Promise<string | null> {
      viewing = entry;
      const outcome = await tryRequest<ArchiveGetResult>('surface:getArchived', {
        sessionManagerId: entry.sessionManagerId, archiveId: entry.archiveId
      });
      if (!outcome.ok) return outcome.error.message;
      // The daemon answers archiveGet from its posts too, so one call serves both kinds of host.
      const full = parseArchived(outcome.value.entry, entry.sessionManagerId);
      if (full && viewing?.archiveId === entry.archiveId) viewing = full;
      return null;
    },
    close(): void {
      viewing = null;
    },
    refresh,
    archived,
    archiveRemoved,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<ArchivedPayload>('surface:archived', archived),
        on<ArchiveRemovedPayload>('surface:archiveRemoved', archiveRemoved),
        on<{ sessionManagerId?: string }>('sm:connected', (p) => {
          if (p.sessionManagerId) void refresh(p.sessionManagerId);
        }),
        onSessionManagerGone(forgetHost)
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byId = {};
      via.clear();
      viewing = null;
    }
  };
}

export const reviews = createReviewsStore();
reviews.start();
