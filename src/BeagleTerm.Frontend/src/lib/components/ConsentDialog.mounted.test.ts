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

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', async (original) => ({ ...(await original<object>()), tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { mount, unmount, tick } from 'svelte';
import ConsentDialog from './ConsentDialog.svelte';
import { consentQuestions } from '$lib/stores/consent-questions.svelte';
import { MAX_SURFACES, surfaces } from '$lib/stores/surfaces.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown>;

beforeEach(async () => {
  surfaces.reset();
  consentQuestions.reopen();
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ConsentDialog, { target: host } as never) as Record<string, unknown>;
  await tick();
});

afterEach(() => {
  unmount(mounted);
  host.remove();
});

const wire = (n: number, over: Record<string, unknown> = {}) => ({
  id: `beagle-consent-${n}`, ownerProcessId: 'p1', carrier: 'daemon', kind: 'markdown', placement: 'panel', title: `Question ${n}?`,
  data: { markdown: `It runs \`thing-${n}\`` }, state: 'fresh', seq: n, updatedAt: `2026-12-27T10:00:0${n}Z`,
  actions: [{ id: 'allow', label: 'Allow', effect: { type: 'event' } }, { id: 'deny', label: 'Deny', effect: { type: 'event' } }],
  ...over
});
const ask = async (n: number, over?: Record<string, unknown>) => {
  surfaces.changed({ sessionId: 'sm1', surface: wire(n, over) });
  await tick();
};
const gone = async (n: number) => {
  surfaces.removed({ sessionId: 'sm1', ownerProcessId: 'p1', id: `beagle-consent-${n}`, reason: 'answered' });
  await tick();
};
const at = (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const press = async (id: string) => { at(id)!.click(); await tick(); };
/** The question has stood there long enough to be answered. */
const settle = async () => { await vi.waitFor(() => expect((at('consent-allow') as HTMLButtonElement).disabled).toBe(false), 3000); };

describe('ConsentDialog', () => {
  it('shows what a program asks, and nothing that is not such a question', async () => {
    await ask(1, { carrier: 'mcp' });
    await ask(2, { id: 'my-own-question' });
    expect(at('consent-dialog')).toBeNull();
    await ask(3);
    expect(host.textContent).toContain('Question 3?');
    expect(host.textContent).toContain('thing-3');
  });

  it.each(['allow', 'deny'])('%s is sent for the question that is shown, once', async (action) => {
    let done!: (v: unknown) => void;
    mockTryRequest.mockReturnValue(new Promise((r) => { done = r; }));
    await ask(1);
    await settle();
    await press(`consent-${action}`);
    await press('consent-allow');
    await vi.waitFor(() => expect(mockTryRequest).toHaveBeenCalled());
    expect(mockTryRequest.mock.calls.filter(([type]) => type === 'surface:action').map(([, p]) => p))
      .toEqual([expect.objectContaining({ sessionManagerId: 'sm1', ownerProcessId: 'p1', id: 'beagle-consent-1', actionId: action })]);
    done({ ok: true, value: {} });
    await gone(1);
    expect(at('consent-dialog')).toBeNull();
  });

  it('a click meant for one question does not answer the one that takes its place', async () => {
    await ask(1);
    await ask(2);
    await settle();
    await press('consent-allow');
    await gone(1);
    expect(host.textContent).toContain('Question 2?');
    await press('consent-allow');
    await press('consent-deny');
    const answered = mockTryRequest.mock.calls.filter(([type]) => type === 'surface:action').map(([, p]) => (p as { id: string }).id);
    expect(answered).toEqual(['beagle-consent-1']);
  });

  it('Later and Escape answer nothing, and the question can be brought back', async () => {
    await ask(1);
    await press('consent-later');
    expect(at('consent-dialog')).toBeNull();
    expect(consentQuestions.waiting).toHaveLength(1);
    consentQuestions.reopen();
    await tick();
    at('consent-later')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await tick();
    expect(at('consent-dialog')).toBeNull();
    expect(mockTryRequest).not.toHaveBeenCalled();
  });

  it('a new question is shown though an earlier one was put off, also one that has its number again', async () => {
    await ask(1);
    await press('consent-later');
    await ask(2);
    expect(host.textContent).toContain('Question 2?');
    await press('consent-later');
    await gone(1);
    await ask(1, { title: 'After a restart?', updatedAt: '2026-12-27T11:00:00Z' });
    expect(host.textContent).toContain('After a restart?');
  });

  it('says why an answer was not taken', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'That question has ended', payload: {} } });
    await ask(1);
    await settle();
    await press('consent-allow');
    await vi.waitFor(() => expect(at('consent-refused')?.textContent).toContain('That question has ended'));
  });

  it('is shown in a window that holds as many surfaces as it can', async () => {
    for (let i = 0; i < MAX_SURFACES; i++) surfaces.changed({ sessionId: 'sm1', surface: wire(1, { id: `s${i}`, carrier: 'mcp' }) });
    await ask(2);
    expect(host.textContent).toContain('Question 2?');
  });
});
