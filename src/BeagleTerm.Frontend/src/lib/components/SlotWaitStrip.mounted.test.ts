// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL strip; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, asked, answers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, () => Promise<unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  }
}));

import { mount, unmount, tick } from 'svelte';
import SlotWaitStrip from './SlotWaitStrip.svelte';
import { slotWaitStore, slotWaitText, slotWaitActivity, slotRetryText, ordinal } from '$lib/stores/slot-waits.svelte';
import { STALL_AFTER_MS } from '$lib/utils/activity-state';

const NOW = 1_800_000_000_000;
let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let stop: (() => void) | null = null;

function emit(type: string, payload: unknown) {
  for (const h of handlers.get(type) ?? []) h(payload);
}

const settle = async () => {
  for (let i = 0; i < 3; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  }
};

function render(correlationId: string) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(SlotWaitStrip as never, { target: host, props: { correlationId, program: 'claude' } }) as Record<string, unknown>;
}

const waiting = (over: Record<string, unknown> = {}) => ({
  sessionManagerId: 'sm-1', correlationId: 'c-1', allocationId: 'fa-abc', host: 'basebox', queue: 'agents', position: 2, program: 'claude', ...over
});

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: NOW });
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  slotWaitStore.reset();
  stop = slotWaitStore.initialize();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  stop?.();
  stop = null;
  vi.useRealTimers();
});

describe('slot wait text and state', () => {
  it('says which place in line and on which host', () => {
    expect(slotWaitText({ position: 2, host: 'basebox' })).toBe('Waiting for an agent slot · 2nd in line on basebox');
    expect(slotWaitText({ position: 1 })).toBe('Waiting for an agent slot · 1st in line');
    expect(slotWaitText({ host: 'hub' })).toBe('Waiting for an agent slot · on hub');
    expect(slotWaitText({})).toBe('Waiting for an agent slot');
    expect([1, 2, 3, 4, 11, 12, 13, 21, 22, 23, 101].map(ordinal))
      .toEqual(['1st', '2nd', '3rd', '4th', '11th', '12th', '13th', '21st', '22nd', '23rd', '101st']);
  });

  it('says what happened when the daemon re-took the wait, in place of the place in line', () => {
    expect(slotWaitText({ position: 2, host: 'basebox', retaken: 'slots-added' })).toBe('Slots were added on basebox — starting');
    expect(slotWaitText({ host: 'basebox', retaken: 'room' })).toBe('A slot is free on basebox — starting');
    expect(slotWaitText({ retaken: 'retry' })).toBe('Retried — starting');
  });

  it('words a Retry the daemon did not act on', () => {
    expect(slotRetryText({ retaken: true }, 'hub')).toBeNull();
    expect(slotRetryText({ retaken: false, why: 'no-room', position: 2 }, 'hub')).toBe('No free slot yet on hub — kept its place (2nd in line)');
    expect(slotRetryText({ retaken: false, why: 'not-waiting' })).toBe('Its slot was already granted');
    expect(slotRetryText({ retaken: false, error: 'Refused: not-yours' })).toBe('Refused: not-yours');
  });

  it('is a request in flight in the shared vocabulary: working while its place moves, stalled when it sits still, never needs-input', () => {
    expect(slotWaitActivity({ movedAt: NOW }, NOW + 1_000)).toBe('working');
    expect(slotWaitActivity({ movedAt: NOW }, NOW + STALL_AFTER_MS + 1)).toBe('stalled');
  });
});

describe('the slot-wait strip', () => {
  it('shows the wait the daemon reports for this spawn, and nothing for another spawn', async () => {
    render('c-1');
    emit('process:slotWaiting', waiting({ correlationId: 'other' }));
    await settle();
    expect(host!.querySelector('[data-testid="pty-slot-wait"]')).toBeNull();

    emit('process:slotWaiting', waiting());
    await settle();
    const strip = host!.querySelector<HTMLElement>('[data-testid="pty-slot-wait"]')!;
    expect(strip).not.toBeNull();
    expect(strip.dataset.state).toBe('working');
    expect(strip.dataset.allocationId).toBe('fa-abc');
    expect(host!.querySelector('[data-testid="pty-slot-wait-text"]')!.textContent).toBe('Waiting for an agent slot · 2nd in line on basebox');

    // Its place moves: the text follows.
    emit('process:slotWaiting', waiting({ position: 1 }));
    await settle();
    expect(host!.querySelector('[data-testid="pty-slot-wait-text"]')!.textContent).toBe('Waiting for an agent slot · 1st in line on basebox');
  });

  it('Cancel gives the place up through fleet:cancel on the owning session manager, as the user', async () => {
    render('c-1');
    emit('process:slotWaiting', waiting());
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="pty-slot-cancel"]')!.click();
    await settle();
    expect(asked).toEqual([{ type: 'fleet:cancel', payload: { allocationId: 'fa-abc', machine: 'basebox', sessionManagerId: 'sm-1', force: 'user' } }]);
    // The daemon answers the spawn slot-cancelled: the wait is over, the strip goes.
    emit('process:error', { correlationId: 'c-1', code: 'slot-cancelled', error: 'Cancelled while waiting for an agent slot' });
    await settle();
    expect(host!.querySelector('[data-testid="pty-slot-wait"]')).toBeNull();
    expect(slotWaitStore.get('c-1')).toBeUndefined();
  });

  it('shows the daemon refusal when it will not cancel', async () => {
    answers['fleet:cancel'] = async () => ({ ok: false, error: { message: 'That allocation is not here' } });
    render('c-1');
    emit('process:slotWaiting', waiting());
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="pty-slot-cancel"]')!.click();
    await settle();
    expect(host!.querySelector('[role="alert"]')!.textContent).toBe('That allocation is not here');
    expect(host!.querySelector('[data-testid="pty-slot-wait"]')).not.toBeNull();
  });

  it('says so when the daemon re-takes the wait itself, until its place next moves', async () => {
    render('c-1');
    emit('process:slotWaiting', waiting());
    await settle();
    emit('process:slotWaiting', waiting({ position: null, retaken: 'slots-added' }));
    await settle();
    const text = () => host!.querySelector('[data-testid="pty-slot-wait-text"]')!.textContent;
    expect(text()).toBe('Slots were added on basebox — starting');
    expect(host!.querySelector<HTMLButtonElement>('[data-testid="pty-slot-retry"]')!.disabled).toBe(true);
    // The same place again is not news; a moved place is.
    emit('process:slotWaiting', waiting({ position: null }));
    await settle();
    expect(text()).toBe('Slots were added on basebox — starting');
    emit('process:slotWaiting', waiting({ position: 1 }));
    await settle();
    expect(text()).toBe('Waiting for an agent slot · 1st in line on basebox');
  });

  it('Retry now asks the daemon that holds the wait, and says why when it keeps the place', async () => {
    answers['fleet:retry'] = async () => ({ ok: true, value: { retaken: false, why: 'no-room', position: 2 } });
    render('c-1');
    emit('process:slotWaiting', waiting());
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="pty-slot-retry"]')!.click();
    await settle();
    expect(asked).toEqual([{ type: 'fleet:retry', payload: { allocationId: 'fa-abc', sessionManagerId: 'sm-1' } }]);
    expect(host!.querySelector('[data-testid="pty-slot-retry-note"]')!.textContent).toBe('No free slot yet on basebox — kept its place (2nd in line)');
  });

  it('Retry now that re-took the wait shows the daemon\'s notice, no note', async () => {
    answers['fleet:retry'] = async () => {
      emit('process:slotWaiting', waiting({ position: null, retaken: 'retry' }));
      return { ok: true, value: { retaken: true, why: 'retry' } };
    };
    render('c-1');
    emit('process:slotWaiting', waiting());
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="pty-slot-retry"]')!.click();
    await settle();
    expect(host!.querySelector('[data-testid="pty-slot-retry-note"]')).toBeNull();
    expect(host!.querySelector('[data-testid="pty-slot-wait-text"]')!.textContent).toBe('Retried on basebox — starting');
  });

  it('goes when the program starts', async () => {
    render('c-1');
    emit('process:slotWaiting', waiting());
    await settle();
    emit('process:spawned', { correlationId: 'c-1', processId: 'p-1', pid: 1, sessionManagerId: 'sm-1' });
    await settle();
    expect(host!.querySelector('[data-testid="pty-slot-wait"]')).toBeNull();
  });

  it('a remounted block finds the wait again by its spawn\'s correlation id', async () => {
    emit('process:slotWaiting', waiting());
    render('c-1');
    await settle();
    expect(host!.querySelector('[data-testid="pty-slot-wait"]')).not.toBeNull();
  });
});
