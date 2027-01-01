// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
type Policy = { on: boolean; own: string[]; builtIn: { what: string; advice?: string | null }[]; problem?: string | null };
const h = vi.hoisted(() => ({ calls: [] as [string, Record<string, unknown>][], hosts: [] as { hostKey: string; label: string; result?: unknown; error?: string }[], refusal: null as string | null }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, args: Record<string, unknown>) => {
    if (method === 'commandPolicy:list') return { ok: true, value: { hosts: structuredClone(h.hosts) } };
    h.calls.push([method, args]);
    if (h.refusal) return { ok: false, error: { message: h.refusal } };
    const { hostKey, ...change } = args;
    const host = h.hosts.find((x) => x.hostKey === hostKey)!;
    host.result = { ...(host.result as Policy), ...change };
    return { ok: true, value: {} };
  }
}));

import { mount, tick, unmount } from 'svelte';
import { commandApproval } from '$lib/stores/command-approval.svelte';
import CommandApprovalSetting from './CommandApprovalSetting.svelte';

let shown: ReturnType<typeof mount> | undefined;
afterEach(() => { if (shown) unmount(shown); shown = undefined; h.calls = []; h.refusal = null; commandApproval.resetForTests(); document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 20; i++) { await Promise.resolve(); await tick(); } };
const policy = (over: Partial<Policy> = {}): Policy => ({
  on: false, own: [], problem: null,
  builtIn: [{ what: 'Deleting folders' }, { what: 'Forced git pushes', advice: 'Use --force-with-lease' }], ...over
});
async function show(...results: Policy[]) {
  h.hosts = results.map((result, i) => ({ hostKey: i ? `wsl:box${i}` : 'local', label: i ? `box${i}` : 'This computer', result }));
  shown = mount(CommandApprovalSetting, { target: document.body });
  await settle();
}
const switches = () => [...document.querySelectorAll<HTMLButtonElement>('[role="switch"]')];
const own = () => document.querySelector<HTMLTextAreaElement>('[data-testid="command-approval-own"]');
const save = () => document.querySelector<HTMLButtonElement>('[data-testid="command-approval-save"]');
function type(text: string) { own()!.value = text; own()!.dispatchEvent(new Event('input', { bubbles: true })); }

describe('command approval', () => {
  it('is off, shows what is always blocked, and one press turns that host on', async () => {
    await show(policy(), policy());
    expect(switches().map((s) => s.getAttribute('aria-checked'))).toEqual(['false', 'false']);
    expect(own()).toBeNull();
    expect(document.body.textContent).toContain('Deleting folders. You are asked.');
    expect(document.body.textContent).toContain('Claude is told: Use --force-with-lease');
    switches()[1].click();
    await settle();
    expect(h.calls).toEqual([['commandPolicy:set', { hostKey: 'wsl:box1', on: true }]]);
    expect(switches().map((s) => s.getAttribute('aria-checked'))).toEqual(['false', 'true']);
  });

  it('saves the entries without empty lines, and only when asked to', async () => {
    await show(policy({ on: true, own: ['a b'] }));
    expect(own()!.value).toBe('a b');
    expect(save()).toBeNull();
    type('a b\n\n  c => d  \n');
    await settle();
    expect(h.calls).toEqual([]);
    save()!.click();
    await settle();
    expect(h.calls).toEqual([['commandPolicy:set', { hostKey: 'local', own: ['a b', 'c => d'] }]]);
    expect(own()!.value).toBe('a b\nc => d');
    expect(save()).toBeNull();
  });

  it('keeps what was typed when the host refuses it, and says why', async () => {
    await show(policy({ on: true }));
    h.refusal = 'Not saved: an entry is a command';
    type('=> x');
    await settle();
    save()!.click();
    await settle();
    expect(document.querySelector('[role="alert"]')?.textContent).toBe(h.refusal);
    expect(own()!.value).toBe('=> x');
  });

  it('says when the file of a host does not count', async () => {
    await show(policy({ problem: 'command-policy.kdl has a mistake' }));
    expect(document.querySelector('[role="alert"]')?.textContent).toContain('has a mistake');
  });
});
