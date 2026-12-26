/**
 * How the link of each terminal on another computer is (docs/features/remote-terminals.md), by the daemon's word: `remote`
 * of `process:activity`, which a new window hears too, and of `process:exited`, which says why a terminal was lost.
 *
 * A link that is up and lost nothing is not kept: only what the user has to know is. What an ended terminal lost stays with
 * its block until the window goes.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { on } from './messages';
import { clock } from '$lib/utils/formats.svelte';
import { formatBytes } from '$lib/utils/format-bytes';

export interface RemoteLink {
  host: string;
  link: 'up' | 'silent' | 'lost';
  /** Since when the other computer has not answered. */
  silentSince?: string | null;
  silentBecause?: string | null;
  /** Why the terminal was lost. */
  reason?: string | null;
  /** Bytes of output that are gone for good. */
  missing?: number;
}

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
    const since = Number.isNaN(at) ? '' : ` since ${clock(at, now)}`;
    return [`No answer from ${link.host}${since}.`, link.silentBecause,
      'BeagleTerm keeps trying. If it takes longer than a minute, the terminal may be lost.', missing].filter(Boolean).join(' ');
  }
  return missing || null;
}

function createRemoteLinks() {
  const links = new SvelteMap<string, RemoteLink>();
  let unsubs: Array<() => void> = [];

  function note(p: { processId?: string; remote?: unknown }) {
    const link = p.processId ? read(p.remote) : null;
    if (!p.processId || !link) return;
    if (link.link === 'up' && !link.missing) links.delete(p.processId);
    else links.set(p.processId, link);
    // Written from a WebSocket handler: flush so the strip shows it now (flush-sync rule).
    flushSync();
  }

  /** It has ended: a silence is over, and a loss or a gap stays said. */
  function ended(p: { processId?: string; remote?: unknown }) {
    note(p);
    if (p.processId && links.get(p.processId)?.link === 'silent') links.delete(p.processId);
  }

  return {
    of(processId: string | null | undefined): RemoteLink | undefined {
      return processId ? links.get(processId) : undefined;
    },
    note,
    ended,
    start() {
      if (unsubs.length) return;
      unsubs = [on('process:activity', note), on('process:exited', ended)];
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
