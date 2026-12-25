// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const h = vi.hoisted(() => ({ calls: [] as [string, unknown][], answer: {} as Record<string, unknown> }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, args: { on?: boolean }) => {
    h.calls.push([method, args]);
    if (method === 'savedScreens:set') h.answer = { ...h.answer, on: args.on };
    return { ok: true, value: h.answer };
  }
}));

import { mount, tick, unmount } from 'svelte';
import SavedScreensSetting from './SavedScreensSetting.svelte';

let shown: ReturnType<typeof mount> | undefined;
afterEach(() => { if (shown) unmount(shown); shown = undefined; h.calls = []; document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 12; i++) { await Promise.resolve(); await tick(); } };
async function show(answer: Record<string, unknown>) {
  h.answer = answer;
  shown = mount(SavedScreensSetting, { target: document.body });
  await settle();
}
const theSwitch = () => document.querySelector<HTMLButtonElement>('[role="switch"]');

describe('saving the last lines of each terminal', () => {
  it('is on, and one press turns it off', async () => {
    await show({ supported: true, on: true, why: null });
    expect(theSwitch()?.getAttribute('aria-checked')).toBe('true');
    theSwitch()!.click();
    await settle();
    expect(h.calls.at(-1)).toEqual(['savedScreens:set', { on: false }]);
    expect(theSwitch()?.getAttribute('aria-checked')).toBe('false');
  });

  it('says that the organization turned it off, and offers no switch', async () => {
    await show({ supported: true, on: false, why: 'organization' });
    expect(document.body.textContent).toContain('Turned off by your organization.');
    expect(document.querySelector('[data-testid="saved-screens-fixed"]')?.textContent).toBe('Off');
    expect(theSwitch()).toBeNull();
  });

  it('says how long the lines can be read', async () => {
    await show({ supported: true, on: true, why: null, untilRestart: true });
    expect(document.body.textContent).toContain('a key that is gone when the computer restarts');
    expect(document.body.textContent).not.toContain('or a restart of your computer');
  });

  it('names the hosts that have not confirmed it, and those with a newer choice', async () => {
    await show({ supported: true, on: false, why: null, hosts: [{ host: 'box', state: 'same' }, { host: 'far', state: 'waiting' }, { host: 'other', state: 'differs' }] });
    expect(document.querySelector('[data-testid="saved-screens-waiting"]')?.textContent).toContain('by far.');
    expect(document.querySelector('[data-testid="saved-screens-differs"]')?.textContent).toContain('on other.');
    expect(document.body.textContent).not.toContain('box');
  });

  it('is there for the hosts where this computer saves nothing itself, and says so', async () => {
    await show({ supported: false, on: false, why: null, choice: null, hosts: [] });
    expect(theSwitch()?.getAttribute('aria-checked')).toBe('true');
    expect(document.body.textContent).toContain('This computer saves none of its own.');
    theSwitch()!.click();
    await settle();
    expect(h.calls.at(-1)).toEqual(['savedScreens:set', { on: false }]);
  });

  it('says where an administrator turned it off', async () => {
    await show({ supported: true, on: true, why: null, hosts: [{ host: 'box', state: 'organization' }] });
    expect(document.querySelector('[data-testid="saved-screens-organization"]')?.textContent).toContain('on box.');
  });
});
