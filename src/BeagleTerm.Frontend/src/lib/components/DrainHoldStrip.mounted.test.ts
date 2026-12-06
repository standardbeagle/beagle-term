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

const { handlers, asked, answers, noted, expected, askedChoice, replacements } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, () => Promise<unknown>>,
  noted: [] as Array<[string, string]>,
  expected: [] as string[][],
  askedChoice: [] as string[][],
  replacements: new Map<string, unknown>()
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
vi.mock('$lib/stores/connection.svelte', () => ({
  connectionStore: {
    get replacements() { return replacements; },
    noteReplaceChosen: (key: string, when: string) => { noted.push([key, when]); }
  }
}));
vi.mock('$lib/stores/interruptions.svelte', () => ({
  interruptions: { expectReplacement: (keys: string[]) => { expected.push([...keys]); } }
}));
vi.mock('$lib/stores/replace-choice.svelte', () => ({
  replaceChoice: { ask: async (keys: string[]) => { askedChoice.push([...keys]); } }
}));
vi.mock('$lib/utils/host-name', () => ({
  hostLabelOf: (key: string) => (key === 'u@hub:22' ? 'hub' : key)
}));

import { mount, unmount, tick } from 'svelte';
import DrainHoldStrip from './DrainHoldStrip.svelte';
import { replaceFlows } from '$lib/stores/replace-flows.svelte';
import { heldText, hostFlowPhrase, inboxFlowWords, parseHeldWork, parseReplaceFlow, phaseLabel, waitingFor } from '$lib/utils/replace-flow';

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

function render(correlationId = 'c-1') {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DrainHoldStrip as never, { target: host, props: { correlationId, program: 'claude' } }) as Record<string, unknown>;
}

const heldWire = (over: Record<string, unknown> = {}) => ({
  heldId: 'held-1', connectionKey: 'u@hub:22', planId: 'sd-1', method: 'process.spawn', correlationId: 'c-1',
  sessionManagerId: 'sm-1', program: 'claude', cwd: '/home/u/work', since: 1, phase: 'drain', working: 2, needsInput: 0, ...over
});

const flowWire = (over: Record<string, unknown> = {}) => ({
  connectionKey: 'u@hub:22', planId: 'sd-1', phase: 'drain', working: 2, needsInput: 0, held: 1, legacy: false,
  startedAt: 1, phaseAt: 1, detail: null, ...over
});

beforeEach(async () => {
  asked.length = 0;
  noted.length = 0;
  expected.length = 0;
  askedChoice.length = 0;
  replacements.clear();
  for (const k of Object.keys(answers)) delete answers[k];
  replaceFlows.reset();
  stop = replaceFlows.initialize();
  // The initial read of the backend's flows lands before anything is emitted.
  await settle();
  asked.length = 0;
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  stop?.();
  stop = null;
});

describe('the words of a drain', () => {
  it('says what a held terminal waits for, phase by phase', () => {
    expect(heldText({ working: 2, needsInput: 0 }, 'hub')).toBe('Waiting for the server update on hub — starts when 2 working terminals finish');
    expect(heldText({ working: 1, needsInput: 0 }, 'hub')).toBe('Waiting for the server update on hub — starts when 1 working terminal finishes');
    expect(heldText({ working: 0, needsInput: 0 }, 'hub', 'replace')).toBe('Server update on hub — starts on the new server in a moment');
    expect(waitingFor(1, 1)).toBe('2 working terminals finish');
    expect(phaseLabel('drain')).toBe('Drain');
    expect(phaseLabel('replace')).toBe('Replace');
    expect(phaseLabel('continue')).toBe('Continue');
  });

  it('names the phase on the host row and in the Inbox', () => {
    expect(hostFlowPhrase({ phase: 'drain', held: 3, working: 2, needsInput: 0 })).toBe('draining: 3 held, 2 working');
    expect(hostFlowPhrase({ phase: 'cancelled', held: 0, working: 0, needsInput: 0 })).toBeNull();
    const words = inboxFlowWords({ phase: 'drain', held: 1, working: 1, needsInput: 0 }, 'hub')!;
    expect(words.title).toBe('Drain: hub replaces its server when idle');
    expect(words.phrases).toContain('new terminals wait; running ones continue');
  });

  it('reads only well-formed flows and holds', () => {
    expect(parseReplaceFlow(flowWire())?.phase).toBe('drain');
    expect(parseReplaceFlow({ connectionKey: 'k', phase: 'nonsense' })).toBeNull();
    expect(parseHeldWork({ heldId: 'h' })).toBeNull();
    expect(parseHeldWork(heldWire())?.program).toBe('claude');
  });
});

describe('DrainHoldStrip', () => {
  it('shows nothing for a spawn that is not held', async () => {
    render();
    await settle();
    expect(host!.querySelector('[data-testid="pty-drain-hold"]')).toBeNull();
  });

  it('shows the held state with Start now on the current server and Replace now, and the drain rule', async () => {
    render();
    emit('process:drainHeld', heldWire());
    await settle();
    const strip = host!.querySelector('[data-testid="pty-drain-hold"]')!;
    expect(strip.getAttribute('data-phase')).toBe('drain');
    const text = host!.querySelector('[data-testid="pty-drain-hold-text"]')!;
    expect(text.textContent).toBe('Waiting for the server update on hub — starts when 2 working terminals finish');
    expect(text.getAttribute('title')).toBe('New terminals wait; running ones continue.');
    expect(text.getAttribute('role')).toBe('status');
    expect(host!.querySelector('[data-testid="pty-drain-start-now"]')!.textContent).toBe('Start now on the current server');
    expect(host!.querySelector('[data-testid="pty-drain-replace-now"]')!.textContent).toBe('Replace now');
  });

  it('Start now asks the backend to start that one request on the current server', async () => {
    render();
    emit('process:drainHeld', heldWire());
    await settle();
    (host!.querySelector('[data-testid="pty-drain-start-now"]') as HTMLButtonElement).click();
    await settle();
    expect(asked.find((a) => a.type === 'connection:drainStartNow')?.payload).toEqual({ heldId: 'held-1', heldCorrelationId: 'c-1' });
  });

  it('Replace now asks first what it stops (the replace choice), for that host', async () => {
    render();
    emit('process:drainHeld', heldWire());
    await settle();
    (host!.querySelector('[data-testid="pty-drain-replace-now"]') as HTMLButtonElement).click();
    await settle();
    expect(askedChoice).toEqual([['u@hub:22']]);
  });

  it('follows its host into the Replace phase: no more buttons, new words', async () => {
    render();
    emit('process:drainHeld', heldWire());
    await settle();
    emit('connection:replaceFlow', flowWire({ phase: 'replace' }));
    await settle();
    expect(host!.querySelector('[data-testid="pty-drain-hold"]')!.getAttribute('data-phase')).toBe('replace');
    expect(host!.querySelector('[data-testid="pty-drain-hold-text"]')!.textContent).toBe('Server update on hub — starts on the new server in a moment');
    expect(host!.querySelector('[data-testid="pty-drain-start-now"]')).toBeNull();
    // What the replace stops is expected: it continues in place instead of being toasted.
    expect(expected).toEqual([['u@hub:22']]);
  });

  it('goes with the spawn\'s answer, either way', async () => {
    render();
    emit('process:drainHeld', heldWire());
    await settle();
    emit('process:spawned', { correlationId: 'c-1' });
    await settle();
    expect(host!.querySelector('[data-testid="pty-drain-hold"]')).toBeNull();

    emit('process:drainHeld', heldWire({ heldId: 'held-2' }));
    await settle();
    expect(host!.querySelector('[data-testid="pty-drain-hold"]')).not.toBeNull();
    emit('process:drainReleased', { heldId: 'held-2', correlationId: 'c-1', outcome: 'continue' });
    await settle();
    expect(host!.querySelector('[data-testid="pty-drain-hold"]')).toBeNull();
  });
});

describe('a reload mid-flow', () => {
  it('reads the backend\'s flows and held work whole, and carries the replace on', async () => {
    stop?.();
    replaceFlows.reset();
    answers['connection:replaceFlows'] = async () => ({
      ok: true,
      value: { flows: [flowWire({ held: 1 })], held: [heldWire()] }
    });
    stop = replaceFlows.initialize();
    await settle();

    expect(replaceFlows.flowFor('u@hub:22')?.held).toBe(1);
    expect(replaceFlows.heldFor('c-1')?.heldId).toBe('held-1');
    // The page's own view of the replace is rebuilt from the flow, so the header and the Continue restart work.
    expect(noted).toEqual([['u@hub:22', 'idle']]);
    render();
    await settle();
    expect(host!.querySelector('[data-testid="pty-drain-hold"]')).not.toBeNull();
  });

  it('keeps at most a bounded number of held requests', async () => {
    const { MAX_HELD_SHOWN } = await import('$lib/stores/replace-flows.svelte');
    for (let i = 0; i < MAX_HELD_SHOWN + 5; i++) emit('process:drainHeld', heldWire({ heldId: `h${i}`, correlationId: `c${i}` }));
    expect(replaceFlows.held.size).toBe(MAX_HELD_SHOWN);
    expect(replaceFlows.heldFor('c0')).toBeUndefined();
  });
});
