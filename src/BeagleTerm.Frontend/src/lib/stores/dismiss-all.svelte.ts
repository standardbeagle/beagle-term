/**
 * "Dismiss all": the notices listed at the press that only want to be read, off every list at once and off their hosts a moment
 * later. A host deletes such a notice for good, so the press can be undone until it is sent; nothing is sent before.
 *
 * It takes the versions that were on screen: one posted again, redrawn, or asking something by then is left where it is. A host that
 * is away or refuses keeps its own, and that is said. A page that is reloaded meanwhile has dismissed nothing.
 *
 * Model: `notices-dismissed-together`. The posts store (`posts.svelte.ts`) holds the notices and sends the dismissal.
 */
import { flushSync } from 'svelte';
import { askedAs } from '$lib/utils/question-hold.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { hostLinks } from './host-links.svelte';
import { onlyInforms, type Post } from './post-model';

/** How long the press can be undone. */
export const UNDO_MS = 5000;

/** What the window says of the last press (NotificationToast). */
export interface DismissedAll {
  /** What went, and what stayed and why. */
  text: string;
  /** Brings all of them back. Null: none went, or they were sent. */
  undo: (() => void) | null;
}

const byHost = (list: readonly Post[]): Post[][] => [...new Set(list.map((p) => p.hostKey))].map((host) => list.filter((p) => p.hostKey === host));
const stayed = (group: readonly Post[], why: string) => `${group.length} on ${hostLabelOf(group[0].hostKey)} stayed: ${why}`;

export function createDismissAll(store: {
  held: (p: Post) => Post | undefined;
  dismiss: (list: readonly Post[]) => Promise<string | null>;
}) {
  /** Off the lists, by what each said (`seenAs`). */
  let away = $state.raw<ReadonlySet<string>>(new Set());
  /** What can be undone now: how many went. */
  let offered = $state.raw<DismissedAll | null>(null);
  /** What stayed and why, until it is read and closed or everything is back. */
  let left = $state.raw<readonly string[]>([]);
  /** Sends the last press's, while it can still be undone. */
  let sendNow: (() => void) | null = null;

  /** Posted again it has another `postedAt`, redrawn in place another `updatedAt`; read since, it is the same. */
  const seenAs = (p: Post) => `${askedAs(p)} ${p.updatedAt}`;
  const isAway = (p: Post): boolean => away.size > 0 && away.has(seenAs(p)) && onlyInforms(p);

  const comeBack = (list: readonly Post[]) => {
    const next = new Set(away);
    for (const p of list) next.delete(seenAs(p));
    away = next;
  };

  /** A host that does not answer holds up its own only. */
  async function send(list: readonly Post[]): Promise<void> {
    await Promise.all(byHost(list).map(async (group) => {
      const same = group.filter((p) => {
        const now = store.held(p);
        return !!now && isAway(now);
      });
      const why = same.length ? await store.dismiss(same) : null;
      const refused = why ? same.filter((p) => store.held(p)) : [];
      comeBack(group);
      if (why && refused.length) left = [...left, stayed(refused, why)];
      flushSync();
    }));
  }

  return {
    /** Dismissed with the others, whether or not its host knows yet. */
    isAway,
    get said(): DismissedAll | null {
      const text = [offered?.text, ...left].filter(Boolean).join(' ');
      return text ? { text, undo: offered?.undo ?? null } : null;
    },
    closeSaid() {
      offered = null;
      left = [];
    },
    dismissAll(list: readonly Post[]): void {
      sendNow?.();
      const todo = list.filter(onlyInforms);
      const going = todo.filter((p) => !hostLinks.isAway(p.hostKey));
      const kept = byHost(todo.filter((p) => hostLinks.isAway(p.hostKey))).map((g) => stayed(g, 'it is not connected.'));
      left = kept;
      if (!going.length) return;
      away = new Set([...away, ...going.map(seenAs)]);
      const once = (then: () => void) => () => {
        if (sendNow !== commit) return;
        clearTimeout(timer);
        sendNow = null;
        offered = null;
        then();
        flushSync();
      };
      const commit = once(() => void send(going));
      const undo = once(() => {
        comeBack(going);
        left = left.filter((l) => !kept.includes(l));
      });
      const timer = setTimeout(commit, UNDO_MS);
      sendNow = commit;
      offered = { text: `${going.length} ${going.length === 1 ? 'notice' : 'notices'} dismissed.`, undo };
    },
    /** Test seam. */
    reset() {
      sendNow = null;
      offered = null;
      left = [];
      away = new Set();
    }
  };
}
