// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const h = vi.hoisted(() => ({ calls: [] as Record<string, unknown>[], hosts: [] as unknown[], refusal: null as string | null }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, args: Record<string, unknown>) => {
    if (method === 'proof:settings') return { ok: true, value: { hosts: structuredClone(h.hosts) } };
    h.calls.push(args);
    return h.refusal ? { ok: false, error: { message: h.refusal } } : { ok: true, value: {} };
  }
}));
vi.mock('$lib/stores/project-registry.svelte', () => ({
  projectRegistry: { all: [{ hostKey: 'local', daemonKey: 'folder:/app', name: 'app', offered: true }, { hostKey: 'local', daemonKey: 'folder:/web', name: 'web', offered: true }] }
}));

import { mount, tick, unmount } from 'svelte';
import { proofSettings } from '$lib/stores/proof-settings.svelte';
import { unsaved } from './kit/unsaved.svelte';
import ProofSettings from './ProofSettings.svelte';

let shown: ReturnType<typeof mount> | undefined;
afterEach(() => { if (shown) unmount(shown); shown = undefined; h.calls = []; h.refusal = null; proofSettings.resetForTests(); document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 20; i++) { await Promise.resolve(); await tick(); } };
const one = <T extends HTMLElement>(id: string) => document.querySelector<T>(`[data-testid="${id}"]`)!;
async function put(id: string, value: string, event = 'change') {
  one<HTMLInputElement>(id).value = value;
  one(id).dispatchEvent(new Event(event, { bubbles: true }));
  await settle();
}
async function show() {
  h.hosts = [{ hostKey: 'local', label: 'This computer', result: {
    wishes: { video: 'when-it-applies', presentation: 'always', report: 'always', 'press-release': 'when-it-applies' },
    projects: [{ key: 'folder:/app', wishes: { video: 'never' } }], privateNames: ['Example Client'], taskMb: 300, hostGb: 20, oldVideos: 'keep', writer: 'agy:gemini-4-neon-high', reviewer: 'codex:gpt-6.3-astra', usedBytes: 2048 } }];
  shown = mount(ProofSettings, { target: document.body });
  await settle();
}

describe('what is asked of finished work', () => {
  it('is set for the host and for a project, whose other wishes stay', async () => {
    await show();
    await put('proof-wish-video', 'always');
    expect(h.calls.at(-1)).toEqual({ hostKey: 'local', wishes: { video: 'always' } });
    await put('proof-project-report', 'never');
    expect(h.calls.at(-1)).toEqual({ hostKey: 'local', project: { key: 'folder:/app', wishes: { video: 'never', report: 'never' } } });
    expect([...one('proof-add-project').querySelectorAll('option')].map((o) => o.textContent)).toEqual(['Add a project', 'web']);
  });

  it('shows what is so again when the host refuses', async () => {
    await show();
    h.refusal = 'Not saved: task-mb is a number from 10 to 10000';
    await put('proof-task-mb', '5');
    expect(one('proof-settings-refused').textContent).toContain('from 10 to 10000');
    expect(one<HTMLInputElement>('proof-task-mb').value).toBe('300');
  });

  it('keeps typed names until they are saved, and says so before Settings is left', async () => {
    await show();
    await put('proof-names', 'Example Client\n Box ', 'input');
    expect(h.calls).toEqual([]);
    expect(unsaved.pending).toBe('the names that are taken out');
    one('proof-names-save').click();
    await settle();
    expect(h.calls).toEqual([{ hostKey: 'local', privateNames: ['Example Client', 'Box'] }]);
    expect(unsaved.pending).toBeNull();
  });
});
