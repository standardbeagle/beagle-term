// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => {
  const can = { switch: true, restart: true, remove: true, edit: true, keep: false };
  const all = () => ({
    local: [
      { id: 'program:ai-usage', kind: 'program', name: 'ai-usage', about: 'What is left', shows: ['Status bar'], command: 'ai-usage --status', on: true,
        state: 'running', trouble: false, can, addedBy: 'you, in Settings', edit: { command: 'ai-usage', args: ['--status'], secrets: [], cores: 0.5 } },
      { id: 'program:feed', kind: 'program', name: 'feed', shows: [], on: true, state: 'crash-loop', trouble: true,
        reason: 'It ended 3 times in 10 minutes', output: 'TypeError: boom', can },
      { id: 'live:p9:build', kind: 'live', name: 'build', shows: ['Status bar'], on: null, state: 'running', trouble: false,
        reason: 'Started by hand', processId: 'p9', can: { ...can, switch: false, restart: false, remove: false, edit: false, keep: true },
        edit: { command: '/opt/build feed', args: ['--status'] } },
    ],
    box: [{ id: 'agent:claude', kind: 'agent', name: 'Claude Code', shows: ["Agents' tools"], on: true, state: 'set-up', trouble: false, can: { ...can, restart: false, remove: false, edit: false } }],
  }) as Record<string, any[]>;
  return { calls: [] as [string, any][], lists: all(), all, fail: null as string | null, silence: undefined as number | undefined, links: [] as any[], dialogItem: undefined as string | undefined, plugins: new Map<string, any>() };
});
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, args: any, options?: any) => {
    h.calls.push([method, args]);
    if (method.startsWith('plugins:')) h.silence = options?.timeoutMs;
    const host = args.sessionManagerId === 'host:me@box:22' ? 'box' : 'local';
    if (h.fail && method !== 'addon:hooked') return { ok: false, error: { message: h.fail } };
    if (method === 'addon:switch' && 'on' in args) h.lists[host] = h.lists[host].map((i) => (i.id === args.id ? { ...i, on: args.on, state: args.on ? 'running' : 'disabled' } : i));
    if (method === 'addon:remove') h.lists[host] = h.lists[host].filter((i) => i.name !== args.name);
    if (method === 'addon:offers') return { ok: true, value: { secrets: ['OPENAI_API_KEY'], offers: [
      { name: 'ai-usage', command: 'ai-usage', args: ['--status'], about: 'What is left', installed: true, source: 'bundled' },
      { name: 'other', command: 'other', args: [], installed: false, get: 'example.org', source: 'bundled' }] } };
    return { ok: true, value: { items: h.lists[host], problems: [], path: '/cfg/addons.kdl' } };
  },
}));
vi.mock('$lib/stores/messages', () => ({ send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/host-links.svelte', () => ({ hostLinks: {
  get all() { return h.links; },
  get: (k: string) => h.links.find((l) => l.connectionKey === k),
  routeTo: (k: string) => h.links.find((l) => l.connectionKey === k)?.sessionManagerId,
} }));
vi.mock('$lib/stores/status-items.svelte', () => ({ statusItemsStore: { configureAll: vi.fn() } }));
vi.mock('$lib/stores/plugins.svelte', () => ({ pluginRegistry: { get plugins() { return h.plugins; } } }));
vi.mock('$lib/stores/settings-dialog.svelte', () => ({ settingsDialog: { get item() { return h.dialogItem; } } }));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string | null, l?: string) => l ?? (k === 'local' ? 'This PC' : k) }));
vi.mock('$lib/stores/status-commands.svelte', () => ({ statusCommands: { list: [], loaded: true, save: vi.fn(() => null) } }));

import { mount, unmount, tick } from 'svelte';
import AddonsSettings from './AddonsSettings.svelte';
import { hooked } from '$lib/stores/hooked.svelte';

let mounted: ReturnType<typeof mount> | null = null;
let target: HTMLElement;
const settle = async () => { for (let i = 0; i < 12; i++) { await Promise.resolve(); await tick(); } };
const rows = () => [...target.querySelectorAll<HTMLElement>('[data-testid="addon-row"]')];
const row = (name: string) => rows().find((r) => r.dataset.name === name)!;
const button = (el: ParentNode, text: RegExp) => [...el.querySelectorAll('button')].find((b) => text.test(b.textContent ?? '') || text.test(b.getAttribute('aria-label') ?? ''))!;
async function open() {
  target = document.body.appendChild(document.createElement('div'));
  mounted = mount(AddonsSettings, { target });
  await settle();
}
beforeEach(() => {
  h.calls.length = 0; h.lists = h.all(); h.fail = null; h.dialogItem = undefined; h.silence = undefined; h.plugins = new Map();
  h.links = [{ sessionManagerId: 'host:local', connectionKey: 'local' }, { sessionManagerId: 'host:me@box:22', connectionKey: 'me@box:22', hostLabel: 'box' }];
  hooked.resetForTests();
});
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });

describe('Settings → Add-ons', () => {
  it('lists every kind from every host, what needs the user first, with why and its last output in sight', async () => {
    await open();
    expect(rows().map((r) => r.dataset.name)).toEqual(['feed', 'ai-usage', 'build', 'Claude Code', "BeagleTerm's tools"]);
    expect([...target.querySelectorAll('.sk-group')].map((g) => g.textContent!.trim())).toEqual(['Needs attention (1)', 'Programs kept running (1)', 'Status bar (1)', 'Agents (2)']);
    expect(row('feed').querySelector('[data-testid="addon-reason"]')!.textContent).toContain('3 times in 10 minutes');
    expect(row('feed').querySelector('[data-testid="addon-output"]')!.textContent).toBe('TypeError: boom');
    expect(row('ai-usage').querySelector('pre')).toBeNull();
    expect(row('Claude Code').textContent).toContain('box');
  });

  it('switches and restarts on the item\'s own host, and says why when it was not done', async () => {
    await open();
    row('Claude Code').querySelector<HTMLButtonElement>('[role="switch"]')!.click();
    await settle();
    expect(h.calls.find(([m]) => m === 'addon:switch')![1]).toEqual({ id: 'agent:claude', on: false, sessionManagerId: 'host:me@box:22' });
    expect(row('Claude Code').dataset.state).toBe('disabled');
    h.fail = 'No add-on named that';
    button(row('feed'), /^Restart/).click();
    await settle();
    expect(row('feed').querySelector('[role="alert"]')!.textContent).toBe('No add-on named that');
  });

  it('adds one from what is installed, and names a secret instead of taking it', async () => {
    await open();
    button(target, /Add add-on/).click();
    await settle();
    const form = target.querySelector<HTMLFormElement>('form')!;
    button(form, /Browse programs/).click();
    await settle();
    // One that is not here is named, with where to get it, and is never something to choose.
    expect(target.querySelector('button[data-name="other"]')).toBeNull();
    expect(target.querySelector('[data-absent="other"]')!.textContent).toContain('example.org');
    target.querySelector<HTMLButtonElement>('button.offer[data-name="ai-usage"]')!.click();
    await settle();
    form.requestSubmit();
    await settle();
    expect(form.textContent).toContain('ai-usage is already on this host');
    const name = form.querySelector<HTMLInputElement>('input[placeholder="ai-usage"]')!;
    name.value = 'usage-2'; name.dispatchEvent(new Event('input', { bubbles: true }));
    const command = form.querySelector<HTMLInputElement>('input[placeholder="ai-usage --status"]')!;
    command.value = 'ai-usage --api-key abc'; command.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    expect(form.textContent).toContain('This looks like it holds a key');
    command.value = 'ai-usage --status'; command.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    form.requestSubmit();
    await settle();
    expect(h.calls.find(([m]) => m === 'addon:add')![1]).toEqual({
      name: 'usage-2', command: 'ai-usage', args: ['--status'], about: 'What is left', secrets: [], replace: false, sessionManagerId: 'host:local',
    });
  });

  it('makes an add-on of what was started by hand, and says which terminal it takes over', async () => {
    await open();
    button(row('build'), /Keep it running/).click();
    await settle();
    expect(target.querySelector('form')!.textContent).toContain('The terminal this runs in now ends');
    target.querySelector<HTMLFormElement>('form')!.requestSubmit();
    await settle();
    expect(h.calls.find(([m]) => m === 'addon:add')![1]).toMatchObject({ name: 'build-feed', command: '/opt/build feed', args: ['--status'], takeOver: 'p9' });
  });

  it('removes after one question, and an edit keeps what the form does not show', async () => {
    await open();
    row('ai-usage').querySelector<HTMLButtonElement>('.disclose')!.click();
    await settle();
    button(row('ai-usage'), /^Edit/).click();
    await settle();
    const command = target.querySelector<HTMLInputElement>('form input.mono')!;
    command.value = 'ai-usage --status --watch 5'; command.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    target.querySelector<HTMLFormElement>('form')!.requestSubmit();
    await settle();
    expect(h.calls.find(([m]) => m === 'addon:add')![1]).toMatchObject({ name: 'ai-usage', replace: true, cores: 0.5, args: ['--status', '--watch', '5'] });
    button(row('ai-usage'), /^Remove/).click();
    await settle();
    expect(h.calls.some(([m]) => m === 'addon:remove')).toBe(false);
    button(target.querySelector('[data-sk-confirm]')!, /^Remove$/).click();
    await settle();
    expect(rows().some((r) => r.dataset.name === 'ai-usage')).toBe(false);
  });

  it('keeps the list of a host that went away, as last seen and with nothing to press', async () => {
    await open();
    h.links = h.links.slice(0, 1);
    await hooked.refresh();
    await settle();
    expect(target.textContent).toContain('box is not connected');
    expect(row('Claude Code').dataset.state).toBe('away');
    expect(row('Claude Code').querySelector('[role="switch"]')).toBeNull();
  });

  const plugin = (enabled = true) => ({
    name: 'metrics', version: '2.3.1', author: 'Ada', description: 'Charts for metrics', enabled,
    widgets: { gauge: { component: '/plugins/metrics/gauge.js', title: 'Gauge', description: 'One value on a dial' } },
  });

  it('shows a plugin with its version, its author and the widgets it brings', async () => {
    h.plugins = new Map([['metrics', plugin()]]);
    await open();
    expect(row('metrics').textContent).toContain('Charts for metrics');
    row('metrics').querySelector<HTMLButtonElement>('.disclose')!.click();
    await settle();
    const facts = [...row('metrics').querySelectorAll('dt')].map((dt) => [dt.textContent, dt.nextElementSibling!.textContent]);
    expect(facts).toContainEqual(['Version', '2.3.1']);
    expect(facts).toContainEqual(['Author', 'Ada']);
    const widget = row('metrics').querySelector('[data-testid="addon-widget"]')!.textContent;
    for (const part of ['Gauge', 'gauge', 'One value on a dial']) expect(widget).toContain(part);
  });

  it('says why a plugin was not turned off', async () => {
    h.plugins = new Map([['metrics', plugin()]]);
    h.fail = 'There is no plugin with that name.';
    await open();
    row('metrics').querySelector<HTMLButtonElement>('[role="switch"]')!.click();
    await settle();
    expect(h.calls.find(([m]) => m.startsWith('plugins:'))).toEqual(['plugins:disable', { name: 'metrics' }]);
    expect(row('metrics').querySelector('[role="alert"]')!.textContent).toBe('There is no plugin with that name.');
    expect(row('metrics').querySelector('[role="switch"]')!.getAttribute('aria-checked')).toBe('true');
  });

  it('rescans the plugins, with an end to the wait, and says when it did not work', async () => {
    await open();
    const rescan = () => target.querySelector<HTMLButtonElement>('[data-testid="plugins-rescan"]')!;
    h.fail = 'No answer';
    rescan().click();
    await settle();
    expect(h.silence).toBe(20_000);
    expect(target.querySelector('[data-testid="plugins-rescan-error"]')!.textContent).toBe('No answer');
    expect(rescan().disabled).toBe(false);
    h.fail = null;
    rescan().click();
    await settle();
    expect(h.calls.filter(([m]) => m === 'plugins:refresh')).toHaveLength(2);
    expect(target.querySelector('[data-testid="plugins-rescan-error"]')).toBeNull();
    expect(target.querySelector('.rescan [role="status"]')!.textContent).toBe('Plugins found: 0');
  });

  it('opens at the item the status bar\'s mark was about', async () => {
    h.dialogItem = 'program:ai-usage';
    await open();
    expect(row('ai-usage').querySelector('.disclose')!.getAttribute('aria-expanded')).toBe('true');
  });
});
