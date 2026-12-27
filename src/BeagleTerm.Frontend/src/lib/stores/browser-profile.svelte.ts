/**
 * Which browser profile web pages open in when they go to the user's own browser: the system's default, or one profile of
 * a browser on the window's computer (work, personal, an account to sign in with). The window only keeps the choice; the
 * backend opens the page by it, whoever asked (LinkBrowserProfile.cs), and says so when the profile is gone.
 */
import { contributePreference } from './preferences.svelte';
import { tryRequest } from './rpc';

export interface BrowserProfileChoice {
  /** `<browser id>|<profile folder>`: what is stored. */
  value: string;
  /** The browser's name: Chrome, Edge. */
  browser: string;
  /** The profile's name, as the browser's own menu shows it. */
  name: string;
}

export const browserProfile = contributePreference({
  id: 'browser.profile', section: 'Browser', shownOn: 'general', title: 'Browser profile', type: 'string',
  description: 'The browser profile web pages open in when they go to your own browser. Empty: the system\'s default browser.',
  default: '', maxLength: 64,
});

export const profileLabel = (p: BrowserProfileChoice): string => `${p.browser}: ${p.name}`;

function createBrowserProfiles() {
  let list = $state.raw<BrowserProfileChoice[]>([]);
  const listeners = new Set<() => void>();
  return {
    get list() { return list; },
    /** The chosen profile, while it is on this computer. */
    get chosen() { return list.find((p) => p.value === browserProfile.value) ?? null; },
    /** Asks the backend which profiles there are; a failed answer keeps the ones known. */
    async refresh(): Promise<void> {
      const out = await tryRequest<{ profiles: BrowserProfileChoice[] }>('browser:profiles', {});
      if (!out.ok || JSON.stringify(out.value.profiles) === JSON.stringify(list)) return;
      list = out.value.profiles;
      for (const l of listeners) l();
    },
    onChange(listener: () => void): () => void {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  };
}

export const browserProfiles = createBrowserProfiles();
