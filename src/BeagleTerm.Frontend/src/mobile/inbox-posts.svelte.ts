import { flushSync } from 'svelte';
import { asks, asRead, parseOver, type Post } from '$lib/stores/post-model';
import type { MobileTransport } from './transport';
import { keepsAnswerTo } from '$lib/stores/given-list.svelte';
import { createQuestionFiles, postQuestion } from '$lib/utils/question-files';
import type { InboxHosts, Stamped } from './inbox-hosts.svelte';
import type { InboxRows } from './inbox-rows.svelte';

/** How often one listing is asked for again at most (`relist`). */
const MAX_ASKS = 5;

interface PostListReply {
  sessionManagerId?: string | null;
  posts?: unknown[];
  daemonInstanceId?: unknown;
  rev?: unknown;
}

/** The daemon's post feed stamps (`PostFeed`): a revision gap means a lost frame, and the host is listed again. */
export interface Revisioned { daemonInstanceId?: unknown; rev?: unknown }

export type InboxPosts = ReturnType<typeof createInboxPosts>;

interface PostsOptions {
  transport: MobileTransport;
  hosts: InboxHosts;
  rows: InboxRows;
  questionFiles: ReturnType<typeof createQuestionFiles>;
  clock: () => number;
  stopped: () => boolean;
}

/** The posts as their hosts last said, each host's set in the order of its own feed. */
export function createInboxPosts({ transport, hosts: { hosts, hostKeyOf, stampOf }, rows, questionFiles, clock, stopped }: PostsOptions) {
  let posts = $state<Record<string, Post>>({});
  /** The last listing failed and nothing has been listed since: why. */
  let listError = $state<string | null>(null);
  let listed = $state(false);

  /** `before`: what was held of the post, where the list it stood in has been replaced. */
  function put(raw: unknown, sessionManagerId: string | null, before: Record<string, Post> = posts): void {
    const p = parseOver(raw, hostKeyOf(sessionManagerId), sessionManagerId ?? '', (id) => before[id]);
    if (!p) return;
    const prior = posts[p.id];
    // A late frame never undoes a newer one.
    if (prior && prior.updatedAt > p.updatedAt) return;
    // Posted again in place: what was typed was for the one before.
    const held = prior ?? before[p.id];
    if (held && held.postedAt !== p.postedAt) rows.setDraft(`post:${p.id}`, '');
    posts = { ...posts, [p.id]: p };
    questionFiles.changed(held, p);
  }

  /** Each host's place in its daemon's post feed (host key → instance and last revision applied). */
  const feed = new Map<string, { instance: string; rev: number }>();
  const relisting = new Set<string>();
  /** The last frame skipped because its host was to be listed. */
  const skipped = new Map<string, { instance: string; rev: number }>();

  /** Lists a host until the answer is from after every frame that was skipped for it (model `listing-older-than-a-change`). */
  async function relist(host: string, routing: string | null): Promise<void> {
    relisting.add(host);
    try {
      for (let ask = 0; ask < MAX_ASKS; ask++) {
        if (!(await listHost(routing))) return;
        const at = feed.get(host);
        const last = skipped.get(host);
        if (!at || !last || (at.instance === last.instance && at.rev >= last.rev)) return;
      }
    } finally {
      relisting.delete(host);
      skipped.delete(host);
    }
  }

  /** Whether to apply a post frame; on a gap (or a new daemon) the host is listed again and the frame skipped. */
  function inOrder(p: Stamped & Revisioned): boolean {
    if (typeof p.rev !== 'number' || typeof p.daemonInstanceId !== 'string') return true;
    const routing = stampOf(p);
    const host = hostKeyOf(routing);
    const at = feed.get(host);
    if (!at || at.instance !== p.daemonInstanceId || p.rev > at.rev + 1) {
      skipped.set(host, { instance: p.daemonInstanceId, rev: p.rev });
      if (!relisting.has(host)) void relist(host, routing && hosts.has(routing) ? routing : null);
      return false;
    }
    if (p.rev <= at.rev) return false;
    feed.set(host, { instance: at.instance, rev: p.rev });
    return true;
  }

  async function listHost(routing: string | null): Promise<boolean> {
    const outcome = await transport.request<PostListReply>('post:list', routing ? { sessionManagerId: routing } : {});
    if (stopped()) return false;
    if (!outcome.ok) {
      listError = outcome.error.message;
      flushSync();
      return false;
    }
    // A remote host is addressed by its route id, whatever its daemon calls itself in the reply.
    const via = routing && hosts.has(routing) ? routing : (outcome.value.sessionManagerId ?? routing);
    const host = hostKeyOf(via);
    const held = feed.get(host);
    // From before a frame applied since it was asked for: what the phone holds is newer.
    if (held && outcome.value.daemonInstanceId === held.instance && typeof outcome.value.rev === 'number' && outcome.value.rev < held.rev) return true;
    if (typeof outcome.value.rev === 'number' && typeof outcome.value.daemonInstanceId === 'string')
      feed.set(host, { instance: outcome.value.daemonInstanceId, rev: outcome.value.rev });
    else feed.delete(host);
    // The host's set, replaced: a post missing from a fresh listing is gone.
    const kept: Record<string, Post> = {};
    const before = posts;
    for (const [id, p] of Object.entries(before)) if (p.hostKey !== host) kept[id] = p;
    posts = kept;
    for (const raw of outcome.value.posts ?? []) put(raw, via, before);
    for (const [id, p] of Object.entries(before)) if (!(id in posts)) questionFiles.over(postQuestion(p));
    listed = true;
    listError = null;
    flushSync();
    return true;
  }

  /** Whether the post is still the one that was shown: posted again in place since, it is news. */
  const isStillShown = (p: Post): boolean => !posts[p.id] || posts[p.id].postedAt === p.postedAt;
  const stillShown = (shown: readonly Post[]): string[] => shown.filter(isStillShown).map((p) => p.id);

  /** A post has left the queue: what only informed is gone, what asked is kept closed (the host's frames confirm it). */
  function dropDismissed(shown: readonly Post[]): void {
    const at = new Date(clock()).toISOString();
    const next = { ...posts };
    for (const id of stillShown(shown)) {
      rows.setDraft(`post:${id}`, '');
      const p = next[id];
      if (!p) continue;
      questionFiles.over(postQuestion(p));
      if (asks(p)) next[id] = { ...p, dismissedAt: p.dismissedAt ?? at, state: p.state === 'open' ? 'dismissed' : p.state };
      else delete next[id];
    }
    posts = next;
  }

  /** Cleared questions leave Needs you with their host's word; its post:changed brings the same. */
  function markReadHere(shown: readonly Post[]): void {
    const at = new Date(clock()).toISOString();
    const next = { ...posts };
    for (const id of stillShown(shown)) if (next[id]) next[id] = asRead(next[id], at, true);
    posts = next;
  }

  /** Their host took them away. */
  function remove(ids: readonly string[]): void {
    const rest = { ...posts };
    for (const id of ids) {
      if (rest[id]) questionFiles.over(postQuestion(rest[id]));
      delete rest[id];
      rows.setDraft(`post:${id}`, '');
    }
    posts = rest;
  }

  /** The host is not online any more. Its open questions stay when it is only `away` (the inbox's `dropHost`). */
  function dropHost(key: string, away: boolean): void {
    const keptPosts: Record<string, Post> = {};
    const stays = (p: Post) => away && asks(p) && p.answerable && p.state === 'open' && keepsAnswerTo(p);
    for (const [id, p] of Object.entries(posts)) if (p.hostKey !== key || stays(p)) keptPosts[id] = p;
    posts = keptPosts;
  }

  return {
    /** Every post held, by its id. */
    get all(): Readonly<Record<string, Post>> { return posts; },
    /** Something has been listed (an empty inbox is then really empty, not still loading). */
    get listed(): boolean { return listed; },
    get listError(): string | null { return listError; },
    put, inOrder, listHost, isStillShown, dropDismissed, markReadHere, remove, dropHost
  };
}
