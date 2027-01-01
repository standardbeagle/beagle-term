// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The Inbox lens (spec v11 §3, phase 2a) mounted over the REAL stores: Inbox zero, request cards
 * that are status-only while their dialog is up, Show dialog for a put-off question, Enter that
 * opens and never answers, the roving stop, and an axe pass.
 */

// Force Svelte's client build and its client reactivity (the server build's SvelteMap/SvelteSet
// notify nobody, so the graph and the tree would never update).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
const openedNode = vi.hoisted(() => vi.fn());
vi.mock('$lib/utils/rail-open', async (actual) => {
  const real = await actual<typeof import('$lib/utils/rail-open')>();
  return { ...real, openNode: (...args: Parameters<typeof real.openNode>) => { openedNode(...args); real.openNode(...args); } };
});
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import axe from 'axe-core';
import InboxLens, { actLabel, sameWay } from './InboxLens.svelte';
import { askNavView } from '$lib/stores/view-nav';
import { posts } from '$lib/stores/posts.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { authPromptStore } from '$lib/stores/auth-prompts.svelte';
import { serverReplacePromptStore } from '$lib/stores/server-replace-prompt.svelte';
import { inboxStore } from '$lib/stores/inbox.svelte';
import { clearedAsks } from '$lib/stores/cleared-asks.svelte';
import { needsYou } from '$lib/stores/needs-you.svelte';
import { accountAsk } from '$lib/utils/account-ask';
import { PROMPT_SETTLE_MS } from '$lib/utils/prompt-answer';
import { waitKey, type NeedsYouList, type Wait } from '$lib/utils/needs-you-list';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let unsubs: (() => void)[] = [];

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): unknown[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p);
}

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(InboxLens, { target: host, props: { onFocusWork: vi.fn() } } as never) as Record<string, unknown>;
  await settle();
  return mounted as unknown as { focusFirst(): boolean; reveal(key: string): Promise<boolean> };
}

const card = (key: string) => host!.querySelector<HTMLElement>(`[data-inbox-key="${key}"]`);

beforeEach(() => {
  // Reduced motion: a card's opening animation cancelled by the unmount rejects a promise nobody holds.
  vi.spyOn(window, 'matchMedia').mockImplementation((q) => Object.assign(new EventTarget(),
    { matches: q.includes('reduced-motion'), media: q, onchange: null, addListener() {}, removeListener() {} }) as MediaQueryList);
  desktopStore.cleanup();
  desktopStore.initialize();
  emit('desktop:restored', {
    desktops: [{ id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] }]
  });
  flushSync();
  railStore.reset();
  authPromptStore.reset();
  serverReplacePromptStore.reset();
  inboxStore().reset();
  // Kept across a reload by design; the tests reuse request ids, the backend never does.
  clearedAsks.reset();
  unsubs = authPromptStore.subscribe();
  mockSend.mockClear();
});

afterEach(() => {
  needsYou.provide(null);
  vi.restoreAllMocks();
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  unsubs.forEach((u) => u());
  posts.reset();
  sessionManagerStore.cleanup();
  authPromptStore.reset();
  serverReplacePromptStore.reset();
  railStore.reset();
  mockSend.mockReset();
});

describe('the Inbox lens (spec v11 §3)', () => {
  it('says Inbox zero when nothing needs you and nothing ended', async () => {
    await render();
    expect(host!.querySelector('[data-testid="inbox-zero"]')?.textContent).toContain('Inbox zero');
    expect(host!.querySelector('section')).toBeNull();
  });

  it('lists what was put off below everything, opens it, and wakes it', async () => {
    const wire = (id: string, extra: object) => ({
      id, projectKey: 'folder:/w/app', projectName: 'app', kind: 'action', severity: 'info', title: `Which ${id}?`, state: 'open',
      from: { processId: 'p-agent', name: 'claude', agent: 'claude' }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z',
      question: { options: [{ id: 'a', label: 'A' }], recommended: [], multiple: false, freeText: true }, answerable: true,
      readAt: '2026-12-01T09:10:00Z', cleared: true, needsYou: false, snoozable: true, ...extra
    });
    sessionManagerStore.adoptSessionManager({ id: 'sm-1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected' } as never);
    for (const p of [wire('later', { snoozedUntil: '2099-12-02T09:00:00Z' }), wire('soon', { snoozedUntil: '2099-12-01T18:00:00Z' })])
      posts.changed({ sessionManagerId: 'sm-1', post: p });
    await render();
    const items = () => [...host!.querySelectorAll<HTMLElement>('[data-testid="inbox-snoozed-item"]')];
    expect(host!.querySelector('[data-testid="inbox-needs"]')).toBeNull();
    expect(items().map((i) => i.querySelector('.open')?.textContent)).toEqual(['Which soon?', 'Which later?']);
    expect(items()[0].querySelector('.back')?.textContent).toMatch(/\d/);

    items()[0].querySelector<HTMLButtonElement>('[data-testid="inbox-wake"]')!.click();
    await settle();
    expect(sent('post:snooze')).toEqual([expect.objectContaining({ ids: ['soon'], until: null })]);
    expect(items()).toHaveLength(1);
  });

  it('a credential is a status-only card: the dialog answers it, the card never does', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', connectionKey: 'u@devbox:22', hostLabel: 'devbox' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', connectionKey: 'u@stage:22', hostLabel: 'stage' });
    await render();
    const first = card('auth:a1')!;
    expect(first.closest('section')?.getAttribute('aria-labelledby')).toBe('inbox-sec-needs');
    expect(first.textContent).toContain('devbox needs a password');
    expect(first.textContent).toContain('Authentication dialog open');
    expect(card('auth:a2')!.textContent).toContain('Waiting behind another password dialog');
    // Its one button clears it from the list; nothing on the card answers.
    expect([...first.querySelectorAll('button')].map((b) => b.dataset.testid)).toEqual(['inbox-clear']);

    first.focus();
    first.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    expect(sent('auth:response')).toEqual([]);
    expect(sent('auth:cancel')).toEqual([]);
  });

  it('a credential card leads its meta line with the host\'s prompt and wears the needs orb', async () => {
    emit('auth:required', { requestId: 'a1', prompt: '[sudo] password for andy:', connectionKey: 'u@devbox:22', hostLabel: 'devbox' });
    await render();
    const c = card('auth:a1')!;
    expect(c.querySelector('.orb')?.getAttribute('data-s')).toBe('needs');
    // What it is beside how it is: a key tile, the needs orb as its badge.
    expect(c.querySelector('.lead .kind')?.getAttribute('data-icon')).toBe('key');
    expect(c.querySelector('.lead .badge .orb')).not.toBeNull();
    expect(c.textContent).toContain('[sudo] password for andy:');
    expect(c.textContent).not.toMatch(/\bcredential\b/);
  });

  it('a put-off replace question offers Show dialog, which brings the dialog back without answering', async () => {
    serverReplacePromptStore.request({ requestId: 'r1', connectionKey: 'u@stage:22', localVersion: 'b', remoteVersion: 'a', timeoutMs: 60_000 });
    serverReplacePromptStore.putOff();
    await render();
    const c = card('replace:r1')!;
    const btn = c.querySelector<HTMLButtonElement>('[data-testid="inbox-act"]')!;
    expect(btn.textContent).toBe('Show dialog');
    btn.click();
    await settle();
    expect(serverReplacePromptStore.dialogOpen).toBe(true);
    expect(sent('auth:response')).toEqual([]);
    // With the dialog up again the card is status-only.
    expect(card('replace:r1')!.querySelector('[data-testid="inbox-act"]')).toBeNull();
  });

  it('one roving tab stop; arrows, Home and End move it', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', hostLabel: 'two' });
    emit('auth:required', { requestId: 'a3', prompt: 'Password', hostLabel: 'three' });
    const lens = await render();
    const stops = () => [...host!.querySelectorAll<HTMLElement>('li[tabindex="0"]')].map((e) => e.dataset.inboxKey);
    expect(stops()).toEqual(['auth:a1']);
    lens.focusFirst();
    await settle();
    const press = async (key: string) => {
      (document.activeElement as HTMLElement).dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
      await settle();
    };
    await press('ArrowDown');
    expect((document.activeElement as HTMLElement).dataset.inboxKey).toBe('auth:a2');
    await press('End');
    expect((document.activeElement as HTMLElement).dataset.inboxKey).toBe('auth:a3');
    await press('Home');
    expect((document.activeElement as HTMLElement).dataset.inboxKey).toBe('auth:a1');
    expect(stops()).toEqual(['auth:a1']);
  });

  it('Ctrl+W on an item is consumed, never closing a desktop', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    const lens = await render();
    lens.focusFirst();
    await settle();
    const e = new KeyboardEvent('keydown', { key: 'w', ctrlKey: true, bubbles: true, cancelable: true });
    (document.activeElement as HTMLElement).dispatchEvent(e);
    expect(e.defaultPrevented).toBe(true);
  });

  it('passes axe with cards on screen', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    serverReplacePromptStore.request({ requestId: 'r1', connectionKey: 'u@stage:22', localVersion: 'b', remoteVersion: 'a', timeoutMs: 60_000 });
    serverReplacePromptStore.putOff();
    await render();
    const result = await axe.run(host!, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } }
    });
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' ')}`)).toEqual([]);
  });

  it('the store walks eligible items in order and wraps', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', hostLabel: 'two' });
    await render();
    const inbox = inboxStore();
    expect(inbox.eligible.map((e) => e.key)).toEqual(['auth:a1', 'auth:a2']);
    expect(inbox.advance()?.key).toBe('auth:a1');
    expect(inbox.advance()?.key).toBe('auth:a2');
    expect(inbox.advance()?.key).toBe('auth:a1');
  });
});

describe('what only a daemon lists', () => {
  const planned: Wait = (() => {
    const item: Wait['item'] = { kind: 'question', title: 'Keep the old columns?', since: Date.now() - 60_000, key: 'repo:/w/web', project: 'web', projectKey: 'local:local|/w/web',
      guess: false, noticeId: null, surfaceId: null, itemId: 'b1', number: null, url: null, readAt: null, owner: null, hostKey: 'local', hostLabel: 'local' };
    return { item, question: { kind: 'listed', key: 'listed:local:b1', since: item.since, title: item.title, asker: null, where: 'web', group: null, item } };
  })();
  const given = (list: NeedsYouList) => needsYou.provide({ list: () => list, refresh: async () => {} });

  it('has a card that says what it is and where, with one button that goes there and an X', async () => {
    given({ waits: [planned], total: 1, hidden: [] });
    await render();
    const c = card('listed:local:b1')!;
    expect(c.closest('section')?.getAttribute('aria-labelledby')).toBe('inbox-sec-needs');
    for (const said of ['Keep the old columns?', 'question in a plan', 'web']) expect(c.textContent).toContain(said);
    expect([...c.querySelectorAll('button')].map((b) => b.textContent?.trim())).toEqual(['', 'See the question']);
    expect(host!.querySelector('[data-testid="inbox-needs-count"]')?.textContent).toBe('1');
    expect(host!.querySelector('[data-testid="inbox-not-listed"]')).toBeNull();
  });

  it('answers every session at the account question with one press, and names the one where it did not take', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const prompt = (id: string) => ({ id, question: 'This session belongs to another account', detail: [], choices: ['Exit Claude Code', 'Change login'].map((label, index) => ({ index, label, note: null, title: null, effect: null })) });
      const account = accountAsk(['t1', 't2'].map((id) => ({ processId: id, hostKey: id === 't1' ? 'local' : 'ssh:b', name: `agent ${id}`, prompt: prompt(`q-${id}`) })));
      const at: Wait = { ...planned, item: { ...planned.item, itemId: null }, account };
      given({ waits: [at], total: 1, hidden: [] });
      await render();
      const c = host!.querySelector('[data-testid="inbox-account-choices"]')!.closest<HTMLElement>('[data-inbox-key]')!;
      expect(c.dataset.inboxKey).toBe(`account:${account.key}`);
      expect(c.textContent).toContain('Your choice goes to all 2 sessions.');
      const buttons = [...c.querySelectorAll<HTMLButtonElement>('[data-testid="prompt-choice"]')];
      expect(buttons.map((b) => b.textContent?.trim())).toEqual(['Exit Claude Code', 'Change login']);
      await vi.advanceTimersByTimeAsync(PROMPT_SETTLE_MS);
      await settle();
      mockSend.mockClear();
      buttons[1].click();
      await settle();
      const asked = sent('project:answerPrompt') as { processId: string; correlationId: string }[];
      expect(asked).toMatchObject([{ hostKey: 'local', processId: 't1', promptId: 'q-t1', choice: 1, label: 'Change login' }, { hostKey: 'ssh:b', processId: 't2', promptId: 'q-t2', choice: 1, label: 'Change login' }]);
      emit('project:answerPrompt:result', { correlationId: asked[0].correlationId, confirmed: true });
      emit('project:answerPrompt:error', { correlationId: asked[1].correlationId, message: 'The question changed. Nothing was sent.' });
      await settle();
      expect(c.querySelector('[data-testid="prompt-result"]')?.textContent).toContain('Sent to 1 of 2. Not taken: agent t2 (The question changed. Nothing was sent).');
    } finally {
      vi.useRealTimers();
    }
  });

  it('is counted also where its host counts more than it lists, and that is said', async () => {
    given({ waits: [planned], total: 4, hidden: [] });
    await render();
    expect(host!.querySelector('[data-testid="inbox-needs-count"]')?.textContent).toBe('4');
    expect(host!.querySelector('[data-testid="inbox-not-listed"]')?.textContent).toBe('3 more have waited less long and are not listed here.');
  });

  it('is put away with its X without an answer, is told of, and comes back', async () => {
    needsYou.provide({ list: () => {
      const away = clearedAsks.has(waitKey(planned));
      return { waits: away ? [] : [planned], total: away ? 0 : 1, hidden: away ? [planned] : [] };
    }, refresh: async () => {} });
    await render();
    mockSend.mockClear();
    card('listed:local:b1')!.querySelector<HTMLButtonElement>('[data-testid="inbox-clear"]')!.click();
    await settle();
    expect(card('listed:local:b1')).toBeNull();
    expect(mockSend).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="inbox-hidden"]')?.textContent).toContain('1 hidden here, still open.');
    expect(host!.querySelector('[data-testid="inbox-zero"]')?.textContent).toContain('Nothing else needs you.');
    host!.querySelector<HTMLButtonElement>('[data-testid="inbox-show-hidden"]')!.click();
    await settle();
    expect(card('listed:local:b1')).not.toBeNull();
    expect(host!.querySelector('[data-testid="inbox-hidden"]')).toBeNull();
  });
});

describe('a button names what it opens', () => {
  const ref = { to: 'process', desktopId: 'dA', processId: 'p1' } as const;
  it('the terminal, the chat, and Answer for a question', () => {
    expect(actLabel({ act: 'open', ref })).toBe('Open the terminal');
    expect(actLabel({ act: 'open', ref: { to: 'chat', desktopId: 'dA', provider: 'claude', slotId: 's', ownerProcessId: null } })).toBe('Open the chat');
    expect(actLabel({ act: 'open-notices', windowKey: 'w', noticeId: 'n', asks: true })).toBe('Answer');
    expect(actLabel({ act: 'open-notices', windowKey: 'w', noticeId: 'n' })).toBe('Read');
  });
  it('and two that lead to one place are one button', () => {
    expect(sameWay({ act: 'go-terminal', ref }, { act: 'open', ref })).toBe(true);
    expect(sameWay({ act: 'take-over', interruptionId: 'i' }, { act: 'open', ref })).toBe(false);
  });
});

describe('the Inbox from the keyboard', () => {
  const onRow = () => (document.activeElement as HTMLElement | null)?.dataset.inboxKey ?? null;
  const ask = async (command: string) => {
    const said = await askNavView('inbox', command);
    await settle();
    return said;
  };
  const two = () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', connectionKey: 'u@devbox:22', hostLabel: 'devbox' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', connectionKey: 'u@stage:22', hostLabel: 'stage' });
  };

  it('next and previous move its own selection, and stop at the ends', async () => {
    two();
    await render();
    await ask('next');
    expect(onRow()).toBe('auth:a1');
    expect(await ask('prev')).toBe('This is the first item');
    await ask('next');
    expect(onRow()).toBe('auth:a2');
    expect(await ask('next')).toBe('This is the last item');
  });

  it('acts only on an item the user can see selected, and says what an item cannot do', async () => {
    two();
    await render();
    expect(await ask('dismiss')).toContain('Selected "');
    expect(onRow()).toBe('auth:a1');
    await ask('dismiss');
    expect(card('auth:a1')).toBeNull();
    expect(card('auth:a2')).toBeTruthy();
    // Cleared, not answered.
    expect(mockSend.mock.calls.filter(([t]) => String(t).startsWith('auth:'))).toEqual([]);
    await ask('next');
    expect(await ask('terminal')).toContain('has no terminal');
  });

  it.each([
    ['on the desktop that shows it', 'asker', undefined, 'dB'],
    ['or says there is none', 'closed', '"Which one?": It is on no desktop, and no connected host lists it as running. It has probably just ended.', 'dA']
  ])("a question's terminal is its asker's, %s", async (_name, asker, said, active) => {
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [
        { id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] },
        { id: 'dB', name: 'Beta', sortOrder: 1, isActive: false, foregroundProcessId: null, processes: [], attachments: [] }
      ]
    });
    sessionManagerStore.adoptSessionManager({ id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected' } as never);
    const where = vi.spyOn(desktopStore, 'locateDaemonProcessPane')
      .mockImplementation((id) => (id === 'asker' ? { desktopId: 'dB', processId: 'tile' } : undefined));
    posts.changed({ sessionManagerId: 'sm1', notice: {
      id: 'q', projectKey: 'origin:github.com/acme/docs', projectName: 'docs', kind: 'action', severity: 'info', title: 'Which one?', actions: [],
      from: { processId: asker, name: 'claude', agent: 'claude' }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null } });
    try {
      await render();
      await ask('open');
      expect(await ask('terminal')).toBe(said);
      expect(desktopStore.activeDesktopId).toBe(active);
      // From a question's own row: another question of that terminal must not come up instead of the terminal.
      if (!said) expect(openedNode).toHaveBeenLastCalledWith(expect.anything(), undefined, { ask: false });
    } finally {
      where.mockRestore();
    }
  });

  it.each([
    ['goes to the terminal a notice is about, not to its asker\'s', 'other', undefined, 'dB'],
    ['says so when the terminal it is about is gone', 'gone', '"Press a key there": “neon” is on no desktop', 'dA']
  ])('%s', async (_name, about, said, active) => {
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [
        { id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] },
        { id: 'dB', name: 'Beta', sortOrder: 1, isActive: false, foregroundProcessId: null, processes: [], attachments: [] }
      ]
    });
    sessionManagerStore.adoptSessionManager({ id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected' } as never);
    const where = vi.spyOn(desktopStore, 'locateDaemonProcessPane').mockImplementation((id) =>
      id === 'asker' ? { desktopId: 'dA', processId: 'tile-a' } : id === 'other' ? { desktopId: 'dB', processId: 'tile-b' } : undefined);
    posts.changed({ sessionManagerId: 'sm1', notice: {
      id: 'n', projectKey: 'origin:github.com/acme/docs', projectName: 'docs', kind: 'action', severity: 'info', title: 'Press a key there', actions: [],
      from: { processId: 'asker', name: 'claude', agent: 'claude' }, terminal: { processId: about, name: 'neon' },
      createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null } });
    try {
      await render();
      await ask('open');
      const answer = await ask('terminal');
      if (said) expect(answer).toContain(said);
      else expect(answer).toBeUndefined();
      expect(desktopStore.activeDesktopId).toBe(active);
    } finally {
      where.mockRestore();
    }
  });

  it('the X and Delete each clear one entry, unanswered; Clear all takes what is listed and nothing that comes later', async () => {
    two();
    await render();
    const x = card('auth:a1')!.querySelector<HTMLButtonElement>('[data-testid="inbox-clear"]')!;
    expect(x.getAttribute('aria-label')).toMatch(/^Clear “.+”$/);
    x.click();
    await settle();
    expect([card('auth:a1'), !!card('auth:a2')]).toEqual([null, true]);
    card('auth:a2')!.focus();
    card('auth:a2')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete', bubbles: true }));
    await settle();
    expect(card('auth:a2')).toBeNull();

    emit('auth:required', { requestId: 'a3', prompt: 'Password', connectionKey: 'u@devbox:22', hostLabel: 'devbox' });
    emit('auth:required', { requestId: 'a4', prompt: 'Password', connectionKey: 'u@stage:22', hostLabel: 'stage' });
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="inbox-clear-all"]')!.click();
    emit('auth:required', { requestId: 'a5', prompt: 'Password', connectionKey: 'u@late:22', hostLabel: 'late' });
    await settle();
    expect([card('auth:a3'), card('auth:a4'), !!card('auth:a5')]).toEqual([null, null, true]);
    expect(mockSend.mock.calls.filter(([t]) => String(t).startsWith('auth:'))).toEqual([]);
  });

  it('a message under To review that opening does not settle has an X as well', async () => {
    needsYou.provide({ list: () => ({ waits: [], total: 0, hidden: [] }), refresh: async () => {} });
    sessionManagerStore.adoptSessionManager({ id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected' } as never);
    emit('post:changed', { sessionManagerId: 'sm1', post: {
      id: 'n1', projectKey: 'repo:/w/web', projectName: 'web', kind: 'action', severity: 'error', title: 'The nightly crashed', body: null, actions: [],
      from: { processId: 'p1', name: 'claude', agent: 'claude' }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z',
      readAt: null, cleared: false, state: 'open', answerable: true, replyable: true
    } });
    await render();
    const row = card('project-notice:n1')!;
    expect(row.closest('[data-testid="inbox-review"]')).not.toBeNull();
    row.querySelector<HTMLButtonElement>('[data-testid="inbox-clear"]')!.click();
    await settle();
    expect(card('project-notice:n1')).toBeNull();
  });

  describe('Dismiss all under To review', () => {
    const wire = (id: string, extra: object = {}) => ({
      id, projectKey: 'host:', projectName: 'this machine', kind: 'update', severity: 'error', demand: 'outcome', title: `The service ${id} was added`, body: null, actions: [],
      from: { processId: null, name: 'BeagleTerm', agent: null }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z',
      readAt: null, cleared: false, waits: 'none', state: 'open', answerable: false, ...extra
    });
    const push = (post: object) => emit('post:changed', { sessionManagerId: 'sm1', post });
    const all = () => host!.querySelector<HTMLButtonElement>('[data-testid="inbox-dismiss-all"]');
    beforeEach(() => {
      needsYou.provide({ list: () => ({ waits: [], total: 0, hidden: [] }), refresh: async () => {} });
      sessionManagerStore.adoptSessionManager({ id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected' } as never);
    });

    it('says how many, takes the listed notices that only inform, and leaves the rest and what comes after', async () => {
      push(wire('a'));
      push(wire('b'));
      push(wire('todo', { kind: 'action', demand: null, title: 'The nightly crashed', replyable: true }));
      push(wire('ask', { kind: 'action', demand: null, title: 'Which one?', question: { options: [{ id: 'a', label: 'A' }], recommended: [], multiple: false, freeText: true }, answerable: true, waits: 'new' }));
      await render();
      expect(all()?.textContent?.trim()).toBe('Dismiss all 2');
      expect(all()?.title).toMatch(/questions.*stay/i);
      all()!.focus();
      all()!.click();
      push(wire('late'));
      await settle();
      expect([card('project-notice:a'), card('project-notice:b')]).toEqual([null, null]);
      expect(!!card('project-notice:late') && !!card('project-notice:todo') && !!card('project-notice:ask')).toBe(true);
      // The keyboard stays with the list, not with a button that now means the late one.
      expect(document.activeElement).not.toBe(all());
      expect(host!.contains(document.activeElement)).toBe(true);
      expect(sent('post:dismiss')).toEqual([]);

      posts.dismissedAll!.undo!();
      await settle();
      expect(all()?.textContent?.trim()).toBe('Dismiss all 3');
    });

    it('is not there when nothing listed only informs', async () => {
      push(wire('todo', { kind: 'action', demand: null, title: 'The nightly crashed', replyable: true }));
      await render();
      expect(host!.querySelector('[data-testid="inbox-review"]')).not.toBeNull();
      expect(all()).toBeNull();
    });
  });

  it('lists the terminals the user ignores, and Stop ignoring asks the daemon that runs it', async () => {
    const report = (ignored: boolean) =>
      emit('process:activity', { processId: 'ig-1', sessionManagerId: 'sm1', state: 'needs-input', attention: { ask: 3, cleared: false, ignored } });
    report(true);
    await render();
    const list = () => host!.querySelector('[data-testid="inbox-ignored"]');
    expect(list()).not.toBeNull();
    const undo = list()!.querySelector<HTMLButtonElement>('[data-testid="inbox-unignore"]')!;
    expect(undo.getAttribute('aria-label')).toMatch(/^Stop ignoring “.+”$/);
    undo.click();
    await settle();
    expect(mockSend.mock.calls.find(([t]) => t === 'process:set-attention')?.[1]).toMatchObject({ processId: 'ig-1', ignored: false });
    report(false);
    await settle();
    expect(list()).toBeNull();
  });

  it('an empty Inbox takes the keyboard, and Esc leaves it', async () => {
    const onLeave = vi.fn();
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(InboxLens, { target: host, props: { onFocusWork: vi.fn(), onLeave } } as never) as Record<string, unknown>;
    await settle();
    for (const command of ['open', 'next', 'prev', 'act', 'dismiss', 'terminal']) {
      expect(await ask(command)).toBe('Nothing in the Inbox');
    }
    expect(await ask('nextNeeding')).toBe('Nothing needs you');
    const list = host.querySelector('[data-testid="inbox-lens"]')!;
    expect(document.activeElement).toBe(list);
    list.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    expect(onLeave).toHaveBeenCalledTimes(1);
  });
});
