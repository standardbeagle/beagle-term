// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The credential dialog mounted over the REAL authPromptStore, the way App.svelte shows it.
 *
 * The bug this pins: the dialog was one component instance reused as the queue advanced, so the
 * password typed for one host sat pre-filled in the next host's prompt, one click from being sent
 * there. Every question must start empty, answer only its own request, and leave no secret behind.
 */

// Force Svelte's client build (the server build has no mount).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend, linkListeners } = vi.hoisted(() => ({
  linkListeners: new Set<(c: { status: string }) => void>(),
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: (h: (c: { status: string }) => void) => {
    linkListeners.add(h);
    return () => linkListeners.delete(h);
  },
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import CredentialPromptHost from './CredentialPromptHost.svelte';
import { authPromptStore } from '$lib/stores/auth-prompts.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let unsubs: (() => void)[] = [];

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
}

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

const dialog = () => host!.querySelector<HTMLElement>('[role="dialog"]');
const field = () => host!.querySelector<HTMLInputElement>('.credential-input');

function type(value: string) {
  const input = field()!;
  input.value = value;
  input.dispatchEvent(new Event('input', { bubbles: true }));
}

async function clickConnect() {
  host!.querySelector<HTMLButtonElement>('.submit-btn')!.click();
  await settle();
}

async function clickCancel() {
  host!.querySelector<HTMLButtonElement>('.cancel-btn')!.click();
  await settle();
}

async function ask(requestId: string, hostLabel: string) {
  emit('auth:required', {
    requestId, prompt: `Password for testuser@${hostLabel}:`, connectionKey: `testuser@${hostLabel}:22`, hostLabel
  });
  await settle();
}

beforeEach(async () => {
  handlers.clear();
  mockSend.mockClear();
  authPromptStore.reset();
  unsubs = authPromptStore.subscribe();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(CredentialPromptHost, { target: host, props: {} } as never) as Record<string, unknown>;
  await settle();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  unsubs.forEach((u) => u());
  unsubs = [];
  authPromptStore.reset();
});

describe('credential dialog: one question, one field, one answer', () => {
  it('a second host asked after the first is answered starts with an empty field', async () => {
    await ask('req-a', 'alpha');
    expect(field()!.value).toBe('');
    type('secret-a');
    await clickConnect();
    expect(sent('auth:response')).toEqual([{ requestId: 'req-a', credential: 'secret-a' }]);
    expect(dialog()).toBeNull();

    await ask('req-b', 'bravo');
    expect(dialog()!.dataset.requestId).toBe('req-b');
    expect(dialog()!.textContent).toContain('bravo');
    expect(field()!.value).toBe('');
  });

  it('two hosts asking at once each get their own empty field, and each answer goes only to its own request', async () => {
    await ask('req-a', 'alpha');
    await ask('req-b', 'bravo');
    // The oldest is on screen, naming its host.
    expect(dialog()!.dataset.requestId).toBe('req-a');
    expect(dialog()!.textContent).toContain('alpha');

    const first = field()!;
    type('secret-a');
    await clickConnect();

    // The queue advanced to the second host: a NEW field, empty, for the second request.
    expect(dialog()!.dataset.requestId).toBe('req-b');
    expect(dialog()!.textContent).toContain('bravo');
    expect(field()).not.toBe(first);
    expect(field()!.value).toBe('');

    type('secret-b');
    await clickConnect();

    expect(sent('auth:response')).toEqual([
      { requestId: 'req-a', credential: 'secret-a' },
      { requestId: 'req-b', credential: 'secret-b' }
    ]);
    expect(dialog()).toBeNull();
  });

  it('a question the backend stopped waiting for takes its typed value with it', async () => {
    await ask('req-a', 'alpha');
    await ask('req-b', 'bravo');
    const first = field()!;
    type('typed-for-alpha');

    emit('auth:expired', { requestId: 'req-a' });
    await settle();

    expect(dialog()!.dataset.requestId).toBe('req-b');
    expect(field()!.value).toBe('');
    // The detached element of the dialog that went does not keep the secret either.
    expect(first.value).toBe('');
    // Nothing was sent for the expired request.
    expect(sent('auth:response')).toEqual([]);
  });

  it('the same host asking again (a wrong password) is a new, empty question', async () => {
    await ask('req-a', 'alpha');
    type('wrong');
    await clickConnect();
    await ask('req-a2', 'alpha');
    expect(field()!.value).toBe('');
  });

  it('submit clears the field and keeps no secret in the store', async () => {
    await ask('req-a', 'alpha');
    await ask('req-b', 'bravo');
    const input = field()!;
    type('hunter2');
    await clickConnect();
    expect(input.value).toBe('');
    expect(JSON.stringify(authPromptStore.credentials)).not.toContain('hunter2');
    expect(host!.innerHTML).not.toContain('hunter2');
  });

  it('cancel answers nothing, clears the field, and the next question is empty', async () => {
    await ask('req-a', 'alpha');
    await ask('req-b', 'bravo');
    const input = field()!;
    type('never-sent');
    await clickCancel();
    expect(input.value).toBe('');
    expect(sent('auth:cancel')).toEqual([{ requestId: 'req-a' }]);
    expect(JSON.stringify(mockSend.mock.calls)).not.toContain('never-sent');
    expect(field()!.value).toBe('');
  });

  it('Escape cancels its own request only', async () => {
    await ask('req-a', 'alpha');
    await ask('req-b', 'bravo');
    type('x');
    field()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(sent('auth:cancel')).toEqual([{ requestId: 'req-a' }]);
    expect(dialog()!.dataset.requestId).toBe('req-b');
    expect(field()!.value).toBe('');
  });

  it('Enter in the field submits to the request the field was opened for', async () => {
    await ask('req-a', 'alpha');
    type('via-enter');
    field()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(sent('auth:response')).toEqual([{ requestId: 'req-a', credential: 'via-enter' }]);
  });

  it('is invisible to password managers: no form, no name or id, no autofill', async () => {
    await ask('req-a', 'alpha');
    const input = field()!;
    expect(input.type).toBe('password');
    expect(input.getAttribute('autocomplete')).toBe('new-password');
    expect(input.hasAttribute('name')).toBe(false);
    expect(input.hasAttribute('id')).toBe(false);
    expect(input.closest('form')).toBeNull();
    expect(input.hasAttribute('value')).toBe(false);
  });
});

describe('the window loses its link while a password is asked for', () => {
  afterEach(() => {
    mockSend.mockReset();
    vi.useRealTimers();
  });

  it('Connect that never left keeps the dialog usable, and the next press answers', async () => {
    await ask('req-a', 'alpha');
    type('secret-a');
    mockSend.mockReturnValue('refused');
    await clickConnect();
    expect(field()!.value).toBe('secret-a');
    expect(host!.querySelector('[data-testid="auth-not-sent"]')).not.toBeNull();

    mockSend.mockReset();
    mockSend.mockReturnValue('sent');
    await clickConnect();
    expect(sent('auth:response')).toEqual([{ requestId: 'req-a', credential: 'secret-a' }]);
    expect(dialog()).toBeNull();
  });

  it('Cancel closes the dialog at once, and the backend is told when the link is back', async () => {
    await ask('req-a', 'alpha');
    mockSend.mockReturnValue('refused');
    await clickCancel();
    expect(dialog()).toBeNull();

    mockSend.mockReset();
    mockSend.mockReturnValue('sent');
    for (const h of linkListeners) h({ status: 'connected' });
    expect(sent('auth:cancel')).toEqual([{ requestId: 'req-a' }]);
    for (const h of linkListeners) h({ status: 'connected' });
    expect(sent('auth:cancel')).toHaveLength(1);
  });

  it('a cancelled question asked again before the backend knew stays closed', async () => {
    await ask('req-a', 'alpha');
    mockSend.mockReturnValue('refused');
    await clickCancel();
    mockSend.mockReset();
    mockSend.mockReturnValue('sent');
    await ask('req-a', 'alpha');
    expect(dialog()).toBeNull();
    expect(sent('auth:cancel')).toEqual([{ requestId: 'req-a' }]);
  });

  it('the dialog goes when the wait is over, link or no link', async () => {
    vi.useFakeTimers();
    await ask('req-a', 'alpha');
    mockSend.mockReturnValue('refused');
    vi.advanceTimersByTime(180_000);
    await settle();
    expect(dialog()).toBeNull();
  });
});

describe('authPromptStore answers', () => {
  it('an answer for a request that is no longer asked is never sent', () => {
    emit('auth:required', { requestId: 'live', prompt: 'Password' });
    emit('auth:expired', { requestId: 'live' });
    authPromptStore.respond('live', 'late-secret');
    authPromptStore.respond('never-asked', 'stray-secret');
    expect(sent('auth:response')).toEqual([]);
  });
});

describe('Remember this password', () => {
  const remember = () => host!.querySelector<HTMLInputElement>('[data-testid="auth-remember"]');

  async function askLogin(requestId: string, hostLabel: string) {
    emit('auth:required', {
      requestId, prompt: `Password for testuser@${hostLabel}:`, connectionKey: `testuser@${hostLabel}:22`,
      hostLabel, offerRemember: true
    });
    await settle();
  }

  it('is offered unticked, and is sent only when ticked', async () => {
    await askLogin('req-a', 'alpha');
    expect(remember()).not.toBeNull();
    expect(remember()!.checked).toBe(false);
    type('secret-a');
    await clickConnect();
    expect(sent('auth:response')).toEqual([{ requestId: 'req-a', credential: 'secret-a' }]);

    await askLogin('req-b', 'bravo');
    remember()!.click();
    await settle();
    type('secret-b');
    await clickConnect();
    expect(sent('auth:response')[1]).toEqual({ requestId: 'req-b', credential: 'secret-b', remember: true });
  });

  it('starts unticked on every question, even after the last one was ticked', async () => {
    await askLogin('req-a', 'alpha');
    remember()!.click();
    await settle();
    await clickCancel();
    await askLogin('req-b', 'alpha');
    expect(remember()!.checked).toBe(false);
  });

  it('is not offered for a question that cannot be kept (a passphrase, a raw ssh:// login)', async () => {
    await ask('req-c', 'charlie');
    expect(remember()).toBeNull();
    authPromptStore.respond('req-c', 'x', true);
    expect(sent('auth:response')).toEqual([{ requestId: 'req-c', credential: 'x' }]);
  });
});
