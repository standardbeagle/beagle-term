// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const { server } = vi.hoisted(() => ({ server: { readable: true, problems: [] as { rule: string | null; message: string }[] } }));
vi.mock('$lib/stores/messages', () => ({ send: vi.fn(), on: vi.fn(() => () => {}), onConnectionChange: vi.fn(() => () => {}), discardQueued: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({
  // The server's side: it reads the text it is sent, and refuses a rule for `rm`.
  tryRequest: async (_method: string, args: { rules: string }) => {
    let stored: any = {};
    try { stored = args.rules ? JSON.parse(args.rules) : {}; } catch { /* unreadable, as `server` says */ }
    const own = (stored.rules ?? []) as any[];
    return { ok: true, value: {
      version: 1, readable: server.readable, enter: stored.enter ?? 'enhanced',
      rules: [
        { id: 'git-status', builtIn: true, match: ['git status ...'], title: 'Git status view', view: 'git-status', standard: false, choice: stored.choices?.['git-status'] },
        ...own.filter((r) => r.match !== 'rm').map((r) => ({ ...r, builtIn: false, match: [r.match], title: r.run ?? 'x', standard: !!r.standard }))
      ],
      problems: [...server.problems, ...own.filter((r) => r.match === 'rm').map((r) => ({ rule: r.id, message: 'Not that one.' }))],
      views: [{ id: 'git-status', title: 'Git status view' }]
    } };
  }
}));
import { mount, unmount, tick } from 'svelte';
import EnhancedCommands from './EnhancedCommands.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  settingsStore.setEnhancedCommands(null);
  server.readable = true;
  server.problems = [];
});
const settle = async () => { for (let i = 0; i < 12; i++) { await Promise.resolve(); await tick(); } };
async function open() {
  const target = document.body.appendChild(document.createElement('div'));
  mounted = mount(EnhancedCommands, { target });
  await settle();
  return target;
}
const button = (root: Element, text: string) => [...root.querySelectorAll<HTMLElement>('button')].find((b) => b.textContent!.trim().startsWith(text))!;
const stored = () => JSON.parse(settingsStore.enhancedCommands ?? 'null');
async function type(input: HTMLInputElement | HTMLSelectElement, value: string) {
  input.value = value;
  input.dispatchEvent(new Event(input.tagName === 'SELECT' ? 'change' : 'input', { bubbles: true }));
  await settle();
}

describe('Settings: enhanced commands', () => {
  it('sets one built-in rule, and resets everything after asking', async () => {
    const root = await open();
    button(root.querySelector('[data-rule="git-status"]')!, 'Off').click();
    await settle();
    expect(stored()).toEqual({ version: 1, choices: { 'git-status': 'off' } });
    button(root, 'Reset to the built-in rules').click();
    await settle();
    expect(stored()).not.toBeNull();
    button(root, 'Reset').click();
    await settle();
    expect(stored()).toBeNull();
  });

  it('adds a rule, and refuses one the server would leave out', async () => {
    const root = await open();
    button(root, '+ Add rule').click();
    await settle();
    const match = root.querySelector<HTMLInputElement>('input[placeholder="git status ..."]')!;
    await type(match, 'rm');
    await type(root.querySelector('select')!, 'run');
    await type(root.querySelector<HTMLInputElement>('input[placeholder="lazygit {args}"]')!, 'trash {args}');
    button(root, 'Add rule').click();
    await settle();
    expect(root.textContent).toContain('Not that one.');
    expect(stored()).toBeNull();
    await type(match, 'del ...');
    button(root, 'Add rule').click();
    await settle();
    expect(stored().rules).toEqual([{ id: 'my-1', match: 'del ...', run: 'trash {args}' }]);
  });

  it('shows text it cannot read as it is: nothing to edit, only a reset', async () => {
    server.readable = false;
    server.problems = [{ rule: null, message: 'Your rules could not be read.' }];
    settingsStore.setEnhancedCommands('{oops');
    const root = await open();
    expect(root.querySelector('[data-testid="enhanced-problems"]')!.textContent).toContain('could not be read');
    expect(root.querySelector('[data-rule]')).toBeNull();
    expect(settingsStore.enhancedCommands).toBe('{oops');
    expect(root.querySelector('[data-testid="enhanced-reset"]')).not.toBeNull();
  });
});
