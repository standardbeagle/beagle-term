// @vitest-environment happy-dom
import { flushSync, mount, unmount } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { asked } = vi.hoisted(() => ({ asked: [] as [string, unknown][] }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: async (m: string, p: unknown) => { asked.push([m, p]); return { ok: true, value: {} }; } }));
vi.mock('$lib/stores/messages', () => ({ on: () => () => {}, send: () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));

import ClaudeAccountCard from './ClaudeAccountCard.svelte';
import { claudeAccounts } from '$lib/stores/claude-accounts.svelte';
import type { ClaudeAccountsState, ClaudeSwitchTarget } from '$lib/utils/claude-accounts';

const row = (over: Partial<ClaudeSwitchTarget> = {}): ClaudeSwitchTarget => ({
  hostKey: 'local', host: 'this computer', dir: '/a', folder: '~/.claude', replaces: 'old@example.com', sessions: 2, required: true, stopped: [],
  newSessionsReady: false, status: 'offered', detail: null, ...over
});
const state = (targets: ClaudeSwitchTarget[], profile: string | null = 'Default'): ClaudeAccountsState => ({
  settings: { accounts: profile ? [{ email: 'ai@example.com', browser: 'chrome', profile, threshold: 99, early: null }] : [], openAt: null },
  usageAvailable: true, accounts: [], browsers: [{ id: 'chrome', label: 'Chrome', profiles: [{ dir: 'Default', name: 'ai' }] }], errors: {}, canOpenByItself: true,
  card: { email: 'old@example.com', level: 'low', usedPct: 99, window: 'week', resetsAt: null, targets,
    next: { email: 'ai@example.com', usedPct: 12, roomPct: 30, resetsAt: null, suggested: true } }
});

describe('ClaudeAccountCard', () => {
  let app: ReturnType<typeof mount>;
  beforeEach(() => { asked.length = 0; document.body.innerHTML = '<input id="mine">'; app = mount(ClaudeAccountCard, { target: document.body }); });
  afterEach(() => { void unmount(app); claudeAccounts.set(null); });
  const show = (s: ClaudeAccountsState) => { claudeAccounts.set(s); flushSync(); };
  const main = () => document.querySelector<HTMLButtonElement>('[data-testid=claude-account-main]');

  it('appears without taking the keyboard, and names what is replaced', () => {
    document.getElementById('mine')!.focus();
    show(state([row()]));
    expect(document.activeElement?.id).toBe('mine');
    expect(document.body.textContent).toContain('ai@example.com then replaces old@example.com in ~/.claude');
    main()!.click();
    expect(asked).toEqual([['claude-accounts:switch', {}]]);
  });

  it('asks for a profile first when the next account has none', () => {
    show(state([row()], null));
    expect(main()).toBeNull();
    expect(document.body.textContent).toContain('Choose a profile in Settings');
  });

  it('offers the places with nothing running, apart', () => {
    show(state([row(), row({ dir: '/b', host: 'box', required: false, sessions: 0 })]));
    expect(document.querySelectorAll('[data-testid=claude-account-target]')).toHaveLength(0);
    expect(document.querySelector('summary')!.textContent).toContain('1 other place is on old@example.com');
    show(state([row(), row({ dir: '/b', host: 'box' })]));
    expect(document.querySelectorAll('[data-testid=claude-account-target]')).toHaveLength(2);
  });

  it('gives a wrong account a way out, not only the same again', () => {
    show(state([row({ status: 'wrong-account', detail: 'x@example.com' })]));
    const labels = [...document.querySelectorAll('button')].map((b) => b.textContent!.trim());
    expect(labels).toEqual(['✕', 'Choose another profile in Settings', 'Try this profile again', 'Keep this account']);
  });

  it('closes at one press of ×, whatever it is doing', () => {
    show(state([row({ status: 'waiting' })]));
    document.querySelector<HTMLButtonElement>('[aria-label=Close]')!.click();
    expect(asked).toEqual([['claude-accounts:close', {}]]);
  });
});
