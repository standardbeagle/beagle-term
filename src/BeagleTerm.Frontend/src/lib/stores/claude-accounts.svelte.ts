/**
 * The Claude accounts as the window's backend holds them (`claude-accounts:*`, ClaudeAccountSwitcher.cs). A copy: every
 * act is asked of the backend, and what it answers or announces is what is shown.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';
import { hostLabelOf } from '$lib/utils/host-name';
import type { ClaudeAccountSettings, ClaudeAccountsState } from '$lib/utils/claude-accounts';

function createClaudeAccountsStore() {
  let state = $state<ClaudeAccountsState | null>(null);
  let error = $state<string | null>(null);
  let asking = $state(false);
  let unsubs: (() => void)[] = [];

  function take(raw: unknown) {
    const next = (raw as { state?: ClaudeAccountsState } | null)?.state;
    if (!next || !Array.isArray(next.accounts)) return;
    // Every host by the name its terminals show: the same place is never called two things.
    state = {
      ...next,
      accounts: next.accounts.map((a) => ({ ...a, places: a.places.map((p) => ({ ...p, host: hostLabelOf(p.hostKey, p.hostKey === 'local' ? null : p.host) })) })),
      card: next.card && { ...next.card, targets: next.card.targets.map((t) => ({ ...t, host: hostLabelOf(t.hostKey, t.hostKey === 'local' ? null : t.host) })) }
    };
  }

  async function ask(act: string, payload: Record<string, unknown> = {}, timeoutMs?: number): Promise<boolean> {
    asking = true;
    error = null;
    flushSync();
    const r = await tryRequest<unknown>(`claude-accounts:${act}`, payload, timeoutMs ? { timeoutMs } : undefined);
    asking = false;
    if (r.ok) take(r.value);
    else error = r.error.message;
    flushSync();
    return r.ok;
  }

  return {
    initialize(): () => void {
      for (const u of unsubs) u();
      unsubs = [
        on<unknown>('claude-accounts:changed', (p) => { take(p); flushSync(); }),
        on<{ message?: string }>('claude-accounts:refused', (p) => { error = p?.message ?? null; flushSync(); }),
        onConnectionChange((c) => { if (c.status === 'connected' && c.reconnected) void ask('get'); })
      ];
      void ask('get');
      return () => { for (const u of unsubs) u(); unsubs = []; };
    },
    get state() { return state; },
    get card() { return state?.card ?? null; },
    get error() { return error; },
    get asking() { return asking; },
    /** Reads every host again: who is signed in where. ai-usage may take a while. */
    refresh: () => ask('get', { refresh: true }, 120_000),
    save: (settings: ClaudeAccountSettings) => ask('save', { settings }),
    openProfile: (browser: string, profile: string) => ask('openProfile', { browser, profile }),
    createProfile: (email: string, browser: string) => ask('createProfile', { email, browser }),
    switchTo: (target?: { email?: string; hostKey?: string; dir?: string }) => ask('switch', { ...target }),
    cancel: (hostKey: string, dir: string) => ask('cancel', { hostKey, dir }),
    resume: () => ask('resume', {}, 60_000),
    close: () => ask('close'),
    /** Tests only. */
    set(next: ClaudeAccountsState | null, err: string | null = null) { state = next; error = err; }
  };
}

export const claudeAccounts = createClaudeAccountsStore();
