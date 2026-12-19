// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const { calls, rules } = vi.hoisted(() => ({
  calls: [] as [string, any][],
  rules: { local: [{ id: 'a', project: '/p/one', subject: 'git push', answer: 'allow' }], remote: [{ id: 'b', project: '/p/two', subject: 'npm test', answer: 'ask' }] } as Record<string, any[]>
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, args: any) => {
    calls.push([method, args]);
    const host = args.sessionManagerId ? 'remote' : 'local';
    if (method === 'acp:removeReviewRule') rules[host] = rules[host].filter((r) => r.id !== args.id);
    return { ok: true, value: { rules: rules[host] } };
  }
}));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { sessionManagers: new Map([
    ['l', { id: 'l', connectionKey: 'local', state: 'connected' }],
    ['r1', { id: 'r1', connectionKey: 'me@box:22', hostLabel: 'box', state: 'connected' }],
    ['r2', { id: 'r2', connectionKey: 'me@box:22', hostLabel: 'box', state: 'connected' }],
    ['r3', { id: 'r3', connectionKey: 'me@gone:22', hostLabel: 'gone', state: 'disconnected' }]
  ]) }
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string | null, l?: string) => l ?? k ?? 'This PC' }));
import { mount, unmount, tick } from 'svelte';
import ReviewRules from './ReviewRules.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 6; i++) { await Promise.resolve(); await tick(); } };

describe('ReviewRules', () => {
  it('lists every connected host once, and removes a rule on the host that holds it', async () => {
    const target = document.body.appendChild(document.createElement('div'));
    mounted = mount(ReviewRules, { target });
    await settle();
    const rows = () => [...target.querySelectorAll('[data-testid="review-rule"]')];
    expect(rows().map((r) => [r.getAttribute('data-answer'), r.querySelector('code')!.textContent])).toEqual([['allow', 'git push'], ['ask', 'npm test']]);
    expect(calls.map(([, a]) => a)).toEqual([{}, { sessionManagerId: 'r1' }]);
    rows()[1].querySelector('button')!.click();
    await settle();
    expect(calls.find(([m]) => m === 'acp:removeReviewRule')![1]).toEqual({ id: 'b', sessionManagerId: 'r1' });
    expect(rows()).toHaveLength(1);
  });
});
