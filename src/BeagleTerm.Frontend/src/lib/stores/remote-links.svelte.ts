/**
 * How the link of each terminal on another computer is (docs/features/remote-terminals.md), by the daemon's word: `remote`
 * of `process:activity`, which a new window hears too, and of `process:exited`, which says why a terminal was lost.
 *
 * A link that is up and lost nothing is not kept: only what the user has to know is. What an ended terminal lost stays said
 * with its block, for the last MAX_KEPT of them.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { on } from './messages';
import { clock } from '$lib/utils/formats.svelte';
import { formatBytes } from '$lib/utils/format-bytes';

export interface RemoteLink {
  host: string;
  link: 'up' | 'silent' | 'lost';
  /** `mosh`: the terminal waits for its host however long it is silent, and is never lost by that. */
  via?: string | null;
  /** Since when the other computer has not answered. */
  silentSince?: string | null;
  silentBecause?: string | null;
  /** The other computer refused the sign-in: BeagleTerm waits for the user to connect again. */
  signInRefused?: boolean;
  /** Why the terminal was lost. */
  reason?: string | null;
  /** Bytes of output that are gone for good. */
  missing?: number;
}

const MAX_KEPT = 200;

function read(value: unknown): RemoteLink | null {
  const v = value as RemoteLink | null | undefined;
  if (!v || typeof v !== 'object' || typeof v.host !== 'string') return null;
  return v.link === 'up' || v.link === 'silent' || v.link === 'lost' ? v : null;
}

/** What the strip says; null when there is nothing to say. */
export function remoteLinkText(link: RemoteLink, now: number): string | null {
  const missing = (link.missing ?? 0) > 0
    ? `${formatBytes(link.missing ?? 0)} of its output did not arrive.` : '';
  if (link.link === 'lost') return [`The terminal on ${link.host} was lost.`, link.reason, missing].filter(Boolean).join(' ');
  if (link.link === 'silent') {
    const at = link.silentSince ? Date.parse(link.silentSince) : NaN;
    if (link.via === 'mosh') {
      const heard = Number.isNaN(at) ? 'a while ago' : `at ${clock(at, now)}`;
      return `${link.host} was last heard from ${heard}. The terminal goes on by itself when it answers; what you type is kept until then.`;
    }
    const since = Number.isNaN(at) ? '' : ` since ${clock(at, now)}`;
    return [`No answer from ${link.host}${since}.`, link.silentBecause,
      link.signInRefused ? 'Connect this tab again to sign in. After more than a minute the terminal may be lost.'
        : 'BeagleTerm keeps trying. If it takes longer than a minute, the terminal may be lost.', missing].filter(Boolean).join(' ');
  }
  return missing || null;
}

function createRemoteLinks() {
  const links = new SvelteMap<string, RemoteLink>();
  let unsubs: Array<() => void> = [];

  function note(p: { processId?: string; remote?: unknown; gone?: boolean }) {
    // The end of a terminal another window holds: that window alone hears process:exited.
    if (p.gone) return over(p.processId);
    const link = p.processId ? read(p.remote) : null;
    if (!p.processId || !link) return;
    if (link.link === 'up' && !link.missing) links.delete(p.processId);
    else links.set(p.processId, link);
    if (links.size > MAX_KEPT) {
      // The oldest that has ended goes first; one that is silent now is still news.
      const oldest = [...links].find(([, l]) => l.link !== 'silent')?.[0];
      if (oldest) links.delete(oldest);
    }
    // Written from a WebSocket handler: flush so the strip shows it now (flush-sync rule).
    flushSync();
  }

  function over(processId: string | undefined) {
    if (!processId || links.get(processId)?.link !== 'silent') return;
    links.delete(processId);
    flushSync();
  }

  /** It has ended: a silence is over, and a loss or a gap stays said. */
  function ended(p: { processId?: string; remote?: unknown }) {
    note(p);
    over(p.processId);
  }

  return {
    of(processId: string | null | undefined): RemoteLink | undefined {
      return processId ? links.get(processId) : undefined;
    },
    note,
    ended,
    start() {
      if (unsubs.length) return;
      unsubs = [on('process:activity', note), on('process:exited', ended),
        on<{ processIds?: string[] }>('process:interrupted', (p) => { for (const id of p.processIds ?? []) over(id); })];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      links.clear();
    }
  };
}

export const remoteLinks = createRemoteLinks();
try {
  remoteLinks.start();
} catch (err) {
  // No message bus in this context (a unit test that stubs the module), as in readonly-terminals.svelte.ts.
  // eslint-disable-next-line no-console
  console.warn('[remote-links] could not subscribe', err);
}
