import { describe, it, expect, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  request: vi.fn(),
  waiting: new Set<string>(),
  noteReplaceChosen: vi.fn(),
  endWaitingReplace: vi.fn()
}));

vi.mock('./messages', () => ({
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!h.handlers.has(type)) h.handlers.set(type, new Set());
    h.handlers.get(type)!.add(handler);
    return () => { h.handlers.get(type)?.delete(handler); };
  }),
  onConnectionChange: vi.fn(() => () => {}),
  send: vi.fn(),
  discardQueued: vi.fn()
}));
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => h.request(...a) }));
vi.mock('./connection.svelte', () => ({
  connectionStore: {
    get replacements() { return new Map([...h.waiting].map((k) => [k, { key: k, phase: 'waiting' }])); },
    noteReplaceChosen: (key: string, when: string) => { h.waiting.add(key); h.noteReplaceChosen(key, when); },
    endWaitingReplace: (key: string) => { h.waiting.delete(key); h.endWaitingReplace(key); }
  }
}));
vi.mock('./interruptions.svelte', () => ({ interruptions: { expectReplacement: vi.fn() } }));

import { replaceFlows } from './replace-flows.svelte';

function emit(type: string, payload: unknown) {
  h.handlers.get(type)?.forEach((fn) => fn(payload));
}

const flow = (phase: string, over: Record<string, unknown> = {}) => ({
  connectionKey: 'beagle@inspiron:22', planId: 'sd-1', phase, working: 1, needsInput: 0, held: 0, legacy: false,
  startedAt: 1, phaseAt: 1, ...over
});

beforeEach(() => {
  replaceFlows.reset();
  h.handlers.clear();
  h.waiting.clear();
  h.noteReplaceChosen.mockClear();
  h.endWaitingReplace.mockClear();
  h.request.mockReset();
  h.request.mockResolvedValue({ ok: true, value: { flows: [], held: [] } });
  replaceFlows.initialize();
});

/** The window's "will be replaced once its terminals are idle" follows the backend's flow, to its end. */
describe('the waiting line follows the flow', () => {
  it('a drain shows the host as waiting', () => {
    emit('connection:replaceFlow', flow('drain'));
    expect(h.waiting.has('beagle@inspiron:22')).toBe(true);
  });

  for (const phase of ['continue', 'cancelled', 'failed']) {
    it(`a flow that ends (${phase}) ends the waiting line with it`, () => {
      emit('connection:replaceFlow', flow('drain'));
      emit('connection:replaceFlow', flow(phase));
      expect(h.endWaitingReplace).toHaveBeenCalledWith('beagle@inspiron:22');
      expect(h.waiting.has('beagle@inspiron:22')).toBe(false);
    });
  }

  it('a page that loads after the flow ended shows no waiting line for it', async () => {
    h.request.mockResolvedValueOnce({ ok: true, value: { flows: [flow('continue')], held: [] } });
    replaceFlows.initialize();
    await vi.waitFor(() => expect(replaceFlows.flowFor('beagle@inspiron:22')?.phase).toBe('continue'));
    expect(h.noteReplaceChosen).not.toHaveBeenCalled();
  });
});
