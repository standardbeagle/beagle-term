// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  handlers: new Map<string, Set<(p: unknown) => void>>(),
  sent: [] as { type: string; payload: unknown }[]
}));

vi.mock('$lib/stores/messages', () => ({
  on: (type: string, fn: (p: unknown) => void) => {
    if (!h.handlers.has(type)) h.handlers.set(type, new Set());
    h.handlers.get(type)!.add(fn);
    return () => h.handlers.get(type)?.delete(fn);
  },
  send: (type: string, payload: unknown) => h.sent.push({ type, payload }),
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

// The desktop and its processes: one terminal on the asked host, one local.
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    desktops: [{ id: 'd1', processes: [
      { id: 'tile-remote', daemonProcessId: 'p-remote', sessionManagerId: 'sm-remote' },
      { id: 'tile-local', sessionManagerId: 'sm-local' }
    ] }]
  }
}));
vi.mock('$lib/stores/connection.svelte', () => ({
  processConnectionKey: (p: { sessionManagerId?: string }) => (p.sessionManagerId === 'sm-remote' ? 'beagle@buildhost3:22' : 'local')
}));

import { mount, unmount, tick } from 'svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import SecretConsentDialog from './SecretConsentDialog.svelte';
import { secretConsentStore } from '$lib/stores/secret-consent.svelte';

function emit(type: string, payload: unknown) {
  for (const fn of h.handlers.get(type) ?? []) fn(payload);
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(async () => {
  h.handlers.clear();
  h.sent = [];
  secretConsentStore.reset();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(SecretConsentDialog, { target: host } as never) as Record<string, unknown>;
  await tick();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

const ask = (id = 'q1', names = ['OPENAI_API_KEY']) =>
  emit('secret:consentRequested', { correlationId: id, connectionKey: 'beagle@buildhost3:22', names, timeoutMs: 60_000 });

describe('SecretConsentDialog (SPEC §6.2)', () => {
  it('asks for questions raised before it mounted', () => {
    expect(h.sent.map((m) => m.type)).toContain('secret:consentPending');
  });

  it('says what goes where, in plain words', async () => {
    ask();
    await tick();
    const text = host!.textContent ?? '';
    expect(text).toContain('Use OPENAI_API_KEY on beagle@buildhost3?');
    expect(text).toContain('beagle');
    expect(text).toContain('including agents');
    expect(text).toContain('forgotten after 12 hours');
  });

  it.each([
    ['secret-consent-allow-host', 'allow-host'],
    ['secret-consent-allow-once', 'allow-once'],
    ['secret-consent-deny', 'deny'],
    ['secret-consent-not-now', 'not-now']
  ])('%s answers %s on the question id and takes it down', async (testId, answer) => {
    ask();
    await tick();
    (host!.querySelector(`[data-testid="${testId}"]`) as HTMLButtonElement).click();
    await tick();
    expect(h.sent.filter((m) => m.type === 'secret:consent')).toEqual([{ type: 'secret:consent', payload: { correlationId: 'q1', answer } }]);
    expect(host!.querySelector('[data-testid="secret-consent-dialog"]')).toBeNull();
  });

  it('counts down from the question, however long the window has been open', async () => {
    const later = Date.now() + 600_000;
    const clock = vi.spyOn(Date, 'now').mockReturnValue(later);
    try {
      emit('secret:consentRequested', { correlationId: 'late', connectionKey: 'beagle@buildhost3:22', names: ['OPENAI_API_KEY'], timeoutMs: 60_000 });
      await tick();
      expect(host!.textContent).toContain('(60s)');
    } finally {
      clock.mockRestore();
    }
  });

  it('starts on the button that allows nothing', async () => {
    ask();
    await tick();
    expect((document.activeElement as HTMLElement | null)?.dataset.testid).toBe('secret-consent-not-now');
  });

  it('what a host still waits for outlives the question', async () => {
    ask();
    emit('secret:waitingChanged', { waiting: [
      { connectionKey: 'beagle@buildhost3:22', name: 'OPENAI_API_KEY', denied: false, since: '2026-12-08T10:00:00Z', ask: 'a1' },
      { connectionKey: 7 }
    ] });
    emit('secret:consentClosed', { correlationId: 'q1' });
    await tick();
    expect(secretConsentStore.pending).toEqual([]);
    expect(secretConsentStore.waiting).toEqual([
      { connectionKey: 'beagle@buildhost3:22', name: 'OPENAI_API_KEY', denied: false, since: Date.parse('2026-12-08T10:00:00Z'), ask: 'a1' }
    ]);
    emit('secret:waitingChanged', { waiting: [] });
    expect(secretConsentStore.waiting).toEqual([]);
  });

  it('Escape is not now, never deny', async () => {
    ask();
    await tick();
    host!.querySelector('[data-testid="secret-consent-dialog"]')!
      .dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await tick();
    expect(h.sent.find((m) => m.type === 'secret:consent')?.payload).toEqual({ correlationId: 'q1', answer: 'not-now' });
  });

  it('a question closed by the backend goes without an answer', async () => {
    ask();
    await tick();
    emit('secret:consentClosed', { correlationId: 'q1' });
    await tick();
    expect(host!.querySelector('[data-testid="secret-consent-dialog"]')).toBeNull();
    expect(h.sent.some((m) => m.type === 'secret:consent')).toBe(false);
  });

  it('questions queue, one at a time; a replay does not duplicate', async () => {
    ask('q1');
    ask('q2', ['A', 'B']);
    ask('q1');
    await tick();
    expect(secretConsentStore.pending.map((q) => q.correlationId)).toEqual(['q1', 'q2']);
    expect(host!.textContent).toContain('1 more question waiting');
    (host!.querySelector('[data-testid="secret-consent-deny"]') as HTMLButtonElement).click();
    await tick();
    expect(host!.textContent).toContain('Use A, B on beagle@buildhost3?');
  });
});

describe('a host asking to STORE secrets (bctl secret set / import)', () => {
  const askStore = (replacing: string[] = []) =>
    emit('secret:consentRequested', { correlationId: 's1', connectionKey: 'beagle@buildhost3:22', names: ['B2_KEY'],
      kind: 'store', replacing, timeoutMs: 60_000 });

  it('says it adds to the vault, with only Store and Don\'t store', async () => {
    askStore(['B2_KEY']);
    await tick();
    const text = host!.textContent ?? '';
    expect(text).toContain('Store B2_KEY from beagle@buildhost3?');
    expect(text).toContain('add this secret to your vault');
    expect(host!.querySelector('[data-testid="secret-store-replacing"]')?.textContent).toContain('B2_KEY');
    expect(host!.querySelector('[data-testid="secret-consent-allow-host"]')).toBeNull();
    // Focus starts on the refusal: Enter on a question that appeared mid-typing must not store.
    expect(document.activeElement?.getAttribute('data-testid')).toBe('secret-store-deny');
  });

  it.each([
    ['secret-store-accept', 'store'],
    ['secret-store-deny', 'deny']
  ])('%s answers %s', async (testId, answer) => {
    askStore();
    await tick();
    (host!.querySelector(`[data-testid="${testId}"]`) as HTMLButtonElement).click();
    await tick();
    expect(h.sent.find((m) => m.type === 'secret:consent')?.payload).toEqual({ correlationId: 's1', answer });
  });
});

describe('a host asking to change how secrets are handed out (bctl secret delivery)', () => {
  const names = Array.from({ length: 19 }, (_, i) => `KEY_${i}`);
  const askDelivery = (delivery: string, which = names) =>
    emit('secret:consentRequested', { correlationId: 'd1', connectionKey: 'beagle@buildhost3:22', names: which,
      kind: 'delivery', delivery, timeoutMs: 60_000 });

  it('lists every name, says what changes, and focuses the refusal', async () => {
    askDelivery('on-request');
    await tick();
    const text = host!.textContent ?? '';
    expect(text).toContain('Hand out 19 secrets only when asked for?');
    expect(text).toContain('beagle@buildhost3');
    const listed = [...host!.querySelectorAll('[data-testid="secret-delivery-names"] li')].map((li) => li.textContent);
    expect(listed).toEqual(names);
    expect(host!.querySelector('[data-testid="secret-consent-allow-host"]')).toBeNull();
    expect(document.activeElement?.getAttribute('data-testid')).toBe('secret-delivery-deny');
  });

  it.each([
    ['auto', 'Put A_KEY into every new terminal?', 'A terminal started as an agent does not get it, unless its host still runs an older session server.'],
    ['auto-agents', 'Put A_KEY into every new terminal, agents too?', 'So can an agent, which can print a key or send it on.']
  ])('%s says whether agents get them', async (delivery, title, agents) => {
    askDelivery(delivery, ['A_KEY']);
    await tick();
    expect(host!.querySelector('#secret-consent-title')?.textContent?.trim()).toBe(title);
    expect(host!.textContent).toContain(agents);
    expect(host!.textContent).toContain('Only change it if you know about this request.');
  });

  it.each([
    ['secret-delivery-accept', 'change'],
    ['secret-delivery-deny', 'deny']
  ])('%s answers %s', async (testId, answer) => {
    askDelivery('on-request');
    await tick();
    (host!.querySelector(`[data-testid="${testId}"]`) as HTMLButtonElement).click();
    await tick();
    expect(h.sent.find((m) => m.type === 'secret:consent')?.payload).toEqual({ correlationId: 'd1', answer });
  });
});

describe('the asked host\'s terminals (SPEC §6.2)', () => {
  it('wait on the user while the question is open, and not after', async () => {
    processActivity.reset();
    processActivity.apply({ processId: 'p-remote', state: 'working' });
    ask();
    await tick();
    expect(processActivity.get('p-remote')).toMatchObject({ state: 'needs-input' });
    expect(processActivity.get('p-remote')?.evidence).toContain('OPENAI_API_KEY');
    expect(processActivity.get('tile-local')).toBeUndefined();
    (host!.querySelector('[data-testid="secret-consent-allow-once"]') as HTMLButtonElement).click();
    await tick();
    expect(processActivity.get('p-remote')?.state).toBe('working');
  });

  it('a question the backend closes releases them too', async () => {
    processActivity.reset();
    ask();
    await tick();
    expect(processActivity.get('p-remote')?.state).toBe('needs-input');
    emit('secret:consentClosed', { correlationId: 'q1' });
    await tick();
    expect(processActivity.get('p-remote')).toBeUndefined();
  });
});

describe('secretConsentStore', () => {
  it('drops a question with no id or no names', () => {
    secretConsentStore.reset();
    secretConsentStore.request({ connectionKey: 'x', names: ['A'] });
    secretConsentStore.request({ correlationId: 'q', connectionKey: 'x', names: [] });
    expect(secretConsentStore.pending).toHaveLength(0);
  });

  it('expire removes it without sending', () => {
    secretConsentStore.reset();
    h.sent = [];
    secretConsentStore.request({ correlationId: 'q', connectionKey: 'x', names: ['A'], timeoutMs: 5 }, 0);
    expect(secretConsentStore.pending[0].deadline).toBe(5);
    secretConsentStore.expire('q');
    expect(secretConsentStore.pending).toHaveLength(0);
    expect(h.sent).toHaveLength(0);
  });
});
