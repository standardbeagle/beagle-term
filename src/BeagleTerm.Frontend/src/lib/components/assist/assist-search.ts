/**
 * The help and assist entries in Go to (Ctrl+Alt+G) — the window's command palette: open a command as a form, take
 * the tour, switch the pipeline X-ray, open the assist settings. Registered once, at startup (App.svelte).
 */
import { registerSearchSource, type SearchHit } from '$lib/utils/search-sources';
import { commandForm } from '$lib/stores/command-form.svelte';
import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
import { xrayEnabled } from '$lib/stores/object-preferences.svelte';
import { assistEnabled } from '$lib/stores/assist-preferences.svelte';
import { assistTourControl } from './assist-tour.svelte';

function matches(query: string, ...words: string[]): number {
  const q = query.trim().toLowerCase();
  if (!q) return 0;
  return words.some(w => w.startsWith(q) || q.startsWith(w)) ? 0.9 : words.some(w => w.includes(q)) ? 0.6 : 0;
}

/** The entries for a query (pure over its inputs; the actions reach the stores). */
export function assistHits(query: string, activeSessionManagerId: () => string | undefined): SearchHit[] {
  const q = query.trim();
  const hits: SearchHit[] = [];
  // Only a Verb-Noun name: a bare word is more likely a search for something else than a command.
  if (/^[A-Za-z]+-[A-Za-z][\w.]*$/.test(q)) {
    hits.push({
      key: 'form', title: `Open ${q} as a form`, subtitle: 'A field per parameter; the exact line as you fill it in', badge: 'form',
      score: 0.85,
      activate: { to: 'call', run: () => commandForm.open({ command: q, sessionManagerId: activeSessionManagerId() }) },
    });
  }
  const tour = matches(q, 'tour', 'welcome', 'getting started', 'help');
  if (tour) hits.push({ key: 'tour', title: 'Take the PowerShell tour', subtitle: 'Grids, $sel, pipeline X-ray, forms, explain', badge: 'help', score: tour,
    activate: { to: 'call', run: () => assistTourControl.start() } });
  const xray = matches(q, 'x-ray', 'xray', 'pipeline');
  if (xray) hits.push({ key: 'xray', title: `Pipeline X-ray: turn ${xrayEnabled.value ? 'off' : 'on'}`, badge: 'setting', score: xray,
    activate: { to: 'call', run: () => xrayEnabled.set(!xrayEnabled.value) } });
  const settings = matches(q, 'assist', 'hints', 'tips', 'help cards', 'settings');
  if (settings) hits.push({ key: 'assist-settings', title: 'Help & assist settings', subtitle: assistEnabled.value ? 'On' : 'Off', badge: 'setting', score: settings,
    activate: { to: 'call', run: () => settingsDialog.open({ query: 'Help & assist' }) } });
  return hits;
}

let registered = false;

export function registerAssistSearch(): void {
  if (registered) return;
  registered = true;
  registerSearchSource({
    id: 'powershell-assist', label: 'PowerShell', owner: 'builtin', minQueryLength: 2, maxHits: 4,
    search: async ({ query }) => {
      const { desktopStore } = await import('$lib/stores/desktop.svelte');
      return assistHits(query, () => desktopStore.activeForegroundProcess?.sessionManagerId);
    },
  });
}
