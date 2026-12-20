/**
 * What a terminal's place says in words: the cwd slot (header, rail row) and the place card's lines. Pure; the place
 * itself comes from `terminalPlace` (stores/process-identity.ts), whose order is the daemon's.
 */
import type { PlaceView } from '$lib/stores/process-identity';
import { formatPlacePath } from './path-display';

/** What the cwd slot shows: a path, a faint dash, or `location unknown`. */
export interface CwdSlot {
  text: string;
  /** Faint: nothing known (a dash) or unknown behind a transparent program. */
  faint: boolean;
  /** The slot holds a real path (copyable, card shows it). */
  hasPath: boolean;
  /** Its tooltip when it holds no path. */
  title?: string;
}

/** The text for the cwd slot at `maxCh` characters (`formatPlacePath`'s rule), prefixed for an ended or start place. */
export function cwdSlot(place: PlaceView, maxCh?: number, opts: { inWords?: boolean } = {}): CwdSlot {
  if (!place.cwd) {
    if (place.source === 'unknown') {
      return { text: 'location unknown', faint: true, hasPath: false, title: 'The remote shell does not report its directory' };
    }
    return { text: '—', faint: true, hasPath: false, title: 'This program has not reported its directory' };
  }
  // `inWords`: a launch's header says where it runs as a phrase — "in ~/work/core/agnt" — not a bare path.
  const prefix = place.source === 'last' ? 'last in ' : opts.inWords ? 'in ' : '';
  const room = maxCh === undefined ? undefined : Math.max(8, maxCh - prefix.length);
  return { text: prefix + formatPlacePath(place.cwd, place.home, place.platform, room), faint: false, hasPath: true };
}

const SOURCE_WORDS: Record<string, string> = {
  agent: "the agent's own report",
  foreground: "the running program's directory",
  osc7: "the shell's report",
  remote: 'the remote shell\'s report',
  process: "the terminal's own directory",
  shell: "the shell's location",
  start: 'where it started (nothing reported since)',
  last: 'last seen before it ended'
};

/** `12 s ago`, `4 min ago`, `2 h ago`. */
export function agoWords(at: number, now: number): string {
  const s = Math.max(0, Math.round((now - at) / 1000));
  if (s < 60) return `${s} s ago`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} min ago`;
  const h = Math.floor(m / 60);
  return h < 24 ? `${h} h ago` : `${Math.floor(h / 24)} d ago`;
}

/** The card's source line: `live · the agent's own report · 12 s ago`. */
export function placeSourceLine(place: PlaceView, now: number): string {
  if (!place.cwd) {
    return place.source === 'unknown' || place.source === 'pending'
      ? 'The program in front carries a shell from another computer, which does not report its directory.'
      : 'This program has not reported its directory.';
  }
  const live = place.source !== 'last' && place.source !== 'start';
  const parts = [live ? 'live' : null, SOURCE_WORDS[place.source ?? ''] ?? null,
    typeof place.observedAt === 'number' ? agoWords(place.observedAt, now) : null].filter(Boolean);
  return parts.join(' · ');
}

/** The card's `started in …` line, only when it differs from where it is. */
export function startedInLine(place: PlaceView): string | null {
  if (!place.startedIn || place.startedIn === place.cwd || place.source === 'remote') return null;
  return `started in ${formatPlacePath(place.startedIn, place.home, place.platform)}`;
}

/** The line a shell prints so its directory is reported (OSC 7), for the unknown card. */
export const OSC7_SNIPPET = `PROMPT_COMMAND='printf "\\e]7;file://%s%s\\e\\\\" "$HOSTNAME" "$PWD"'`;
