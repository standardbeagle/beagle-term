/**
 * The window's own entries in Go to (Ctrl+Alt+G), the command palette: open Settings, and the ways of
 * leaving the window (power-actions.ts). Registered once, at startup (window-start.ts), with the acts App owns.
 */
import { registerSearchSource, type SearchHit } from './search-sources';
import { POWER_ACTIONS, type PowerActionId } from './power-actions';

export interface AppSearchActions {
  openSettings(): void;
  /** Runs a power act; a destructive one asks first (the caller's confirmation, as the menu's). */
  power(id: PowerActionId): void;
}

function score(query: string, words: readonly string[]): number {
  const q = query.trim().toLowerCase();
  if (!q) return 0;
  if (words.some((w) => w.startsWith(q))) return 0.9;
  return words.some((w) => w.includes(q)) ? 0.6 : 0;
}

const POWER_WORDS: Record<PowerActionId, readonly string[]> = {
  reload: ['reload', 'refresh', 'restart window', 'power'],
  exit: ['exit', 'quit', 'close window', 'power', 'shut down'],
  'close-all': ['close all', 'stop everything', 'stop server', 'shut down', 'power', 'quit']
};

/** The entries for a query (pure over its inputs). */
export function appHits(query: string, actions: AppSearchActions): SearchHit[] {
  const hits: SearchHit[] = [];
  const s = score(query, ['settings', 'preferences', 'options', 'configure']);
  if (s) {
    hits.push({ key: 'settings', title: 'Settings', subtitle: 'Ctrl+,', badge: 'app', score: s,
      activate: { to: 'call', run: () => actions.openSettings() } });
  }
  for (const a of POWER_ACTIONS) {
    const p = score(query, POWER_WORDS[a.id]);
    if (p) {
      hits.push({ key: a.id, title: a.confirm ? `${a.label}…` : a.label, subtitle: a.description, badge: 'app', score: p,
        activate: { to: 'call', run: () => actions.power(a.id) } });
    }
  }
  return hits;
}

let registered = false;

export function registerAppSearch(actions: AppSearchActions): void {
  if (registered) return;
  registered = true;
  registerSearchSource({
    id: 'app', label: 'BeagleTerm', owner: 'builtin', minQueryLength: 2, maxHits: 4,
    search: ({ query }) => appHits(query, actions)
  });
}
