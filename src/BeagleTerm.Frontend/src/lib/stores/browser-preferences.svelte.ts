/**
 * Where a web page opens when nothing asked for a particular place: the user's own browser, or a
 * BeagleTerm browser panel. Contributed to Settings and drawn on the General page only, because
 * it governs every route that opens a page (`shownOn`: the "Commands & widgets" list leaves it out
 * — it was listed there too, as a second "Browser" section with the same control).
 *
 * The ONE reader is `browser-open.ts` (`handleUrlRequested`, through `BrowserOpenDeps.defaultTarget`):
 * `$BROWSER` / `beaglectl open <url>` from any host and every in-app link (server-ready toast, ports
 * drawer, server-ready widget, terminal link clicks) reach it without a target of their own. An
 * explicit request — `beaglectl open --panel|--system`, `beaglectl browser open`, a panel's own
 * "Open in system browser" — keeps its target whatever this says. The daemon never sees it.
 *
 * The default is the system browser: what every one of those routes did before the setting existed.
 * A sign-in page (an OAuth authorization request) ignores a "panel" choice and opens in the system
 * browser (`isSignInUrl`): Google refuses sign-in inside an embedded WebView, which a panel is.
 */
import { contributePreference } from '$lib/stores/preferences.svelte';
import type { OpenTarget } from '$lib/stores/browser-open';

export type { OpenTarget };

/** The choices, in the order the controls show them; the schema's `values` and Settings' buttons alike. */
export const OPEN_TARGET_CHOICES = [
  { value: 'system', label: 'System browser', description: 'Your own browser, on this machine' },
  { value: 'panel', label: 'BeagleTerm browser', description: 'A browser panel on the desktop' },
] as const satisfies readonly { value: OpenTarget; label: string; description: string }[];

export const browserOpenPagesIn = contributePreference({
  id: 'browser.openPagesIn',
  section: 'Browser',
  shownOn: 'general',
  title: 'Open web pages in',
  description:
    'Where a page opens when a program in a terminal opens one ($BROWSER, xdg-open, a dev server\'s ' +
    '--open, "beaglectl open <url>") or you click a link in the window. "System browser" has your ' +
    'sign-ins and passkeys; "BeagleTerm browser" opens a panel on the desktop, which has a button to ' +
    'hand its page to the system browser. Sign-in pages (OAuth) always open in the system browser, ' +
    'where your accounts are. "beaglectl open --panel" and "--system" always open there.',
  type: 'enum',
  default: 'system',
  values: OPEN_TARGET_CHOICES,
});

export function defaultOpenTarget(): OpenTarget {
  return browserOpenPagesIn.value;
}
