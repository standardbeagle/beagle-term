// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});
const { world, sent } = vi.hoisted(() => ({
  world: { asked: [] as Array<[string, Record<string, unknown>]>, answer: (_type: string, _payload: Record<string, unknown>): unknown => null },
  sent: [] as Array<[string, unknown]>
}));
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push([type, payload]); }, on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push([type, payload]);
    return { ok: true, value: await world.answer(type, payload) };
  }
}));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import { planShell } from '$lib/stores/plan-shell';
import { projectTalk } from '$lib/stores/project-talk.svelte';
import ProjectTalk from './ProjectTalk.svelte';
import type { TalkLaunch } from '$lib/utils/project-talk';

const AGENTS = [
  { way: 'chat', agent: 'claude', name: 'Claude', missing: null, models: ['opus', 'sonnet'], efforts: ['low', 'high'] },
  { way: 'chat', agent: 'codex', name: 'Codex', missing: null, models: [], efforts: [] },
  { way: 'chat', agent: 'opencode', name: 'OpenCode', missing: 'OpenCode is not installed on this host', models: [], efforts: [] },
  { way: 'terminal', agent: 'claude', name: 'Claude', missing: null, models: ['opus', 'sonnet'], efforts: ['low', 'high'] },
  { way: 'terminal', agent: 'agy', name: 'Antigravity', missing: null, models: ['m-high'], efforts: ['high'], effortInModel: true }
];
const HERE = { hostKey: 'local', project: 'repo:/w/web' };
const THERE = { hostKey: 'dev@basebox:22', project: 'repo:/srv/web' };

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
let opened: Array<[string, TalkLaunch]> = [];
let refuse: string | null = null;
let stored: string | null = null;
const one = <T extends HTMLElement = HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`);
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };
const pick = (id: string, value: string) => { const s = one<HTMLSelectElement>(id)!; s.value = value; s.dispatchEvent(new Event('change', { bubbles: true })); flushSync(); };
async function settle() { for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
const launches = () => world.asked.filter(([t]) => t === 'plan:talkLaunch').map(([, p]) => p);

/** As in a window that has just opened. */
async function show(places = [HERE]) {
  projectTalk.reset();
  planShell.bind({
    openTerminal: async () => null, openWebPage: async () => null, openAttention: async () => null, openPlanQuestion: async () => null, leave: () => {},
    openTalk: async (h, l) => { opened.push([h, l]); return refuse; }
  });
  page = mount(ProjectTalk, { target: host, props: { places } });
  await settle();
}

beforeEach(() => {
  host = document.body.appendChild(document.createElement('div'));
  [opened, refuse, stored, world.asked, sent.length] = [[], null, null, [], 0];
  world.answer = (type, payload) => {
    if (type === 'ui:pref:get') return { key: payload.key, value: stored };
    if (type === 'plan:talkOptions') return { hosts: [{ hostKey: payload.hostKey, label: 'x', result: { folder: payload.hostKey === 'local' ? '/w/web' : '/srv/web', agents: AGENTS } }] };
    return { hosts: [{ hostKey: payload.hostKey, label: 'x', result: { kind: payload.way === 'terminal' ? 'pty' : 'claude', command: payload.agent, args: [], cwd: '/w/web', name: 'Plan work: web' } }] };
  };
});
afterEach(async () => { if (page) await unmount(page); page = null; host.remove(); });

describe('Plan work', () => {
  it('first asks how, starts it on the project’s host, and is one press the next time', async () => {
    await show();
    press(one('project-talk')!);
    await settle();
    expect(words(one('project-talk-panel'))).toContain('It starts in /w/web on this PC.');
    pick('project-talk-model', 'opus');
    pick('project-talk-effort', 'high');
    press(one('project-talk-start')!);
    await settle();
    expect(launches()).toEqual([{ ...HERE, way: 'chat', agent: 'claude', model: 'opus', effort: 'high' }]);
    expect(opened.map(([h]) => h)).toEqual(['local']);
    expect(one('project-talk-panel')).toBeNull();
    expect(sent).toEqual([['ui:pref:set', { key: 'project.talk', value: JSON.stringify({ way: 'chat', agent: 'claude', model: 'opus', effort: 'high' }) }]]);

    press(one('project-talk')!);
    await settle();
    expect(launches()).toHaveLength(2);
    expect(one('project-talk-panel')).toBeNull();
  });

  it('starts what was chosen in an earlier window with one press, and says what that is', async () => {
    stored = JSON.stringify({ way: 'terminal', agent: 'agy', model: 'm-high', effort: null });
    await show();
    expect(one('project-talk')!.title).toBe('Talk about the project with Antigravity, m-high, in a terminal');
    press(one('project-talk')!);
    await settle();
    expect(launches()).toEqual([{ ...HERE, way: 'terminal', agent: 'agy', model: 'm-high' }]);
  });

  it('keeps the choice and says why in place when it does not start', async () => {
    stored = JSON.stringify({ way: 'chat', agent: 'claude', model: 'sonnet', effort: null });
    refuse = 'There is no open tab on this host.';
    await show();
    press(one('project-talk')!);
    await settle();
    expect(words(one('project-talk-error'))).toBe(refuse);
    expect(one<HTMLSelectElement>('project-talk-model')!.value).toBe('sonnet');
    expect(sent).toEqual([]);
    // Another choice is another try.
    press(one<HTMLInputElement>('project-talk-terminal')!);
    expect(one('project-talk-error')).toBeNull();
    expect(one<HTMLSelectElement>('project-talk-model')!.value).toBe('sonnet');
  });

  it('lists what the host has: a program that is not installed cannot be chosen, one that never ran has no models yet', async () => {
    await show();
    press(one('project-talk-menu')!);
    await settle();
    const names = () => [...one<HTMLSelectElement>('project-talk-agent')!.options].map((o) => [words(o), o.disabled]);
    expect(names()).toEqual([['Claude', false], ['Codex', false], ['OpenCode (not installed)', true]]);
    pick('project-talk-agent', 'codex');
    expect(one('project-talk-model')).toBeNull();
    expect(words(one('project-talk-panel'))).toContain('Codex lists its models once it has run here.');
    press(one<HTMLInputElement>('project-talk-terminal')!);
    expect(names()).toEqual([['Claude', false], ['Antigravity', false]]);
    expect((await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.map((v) => v.id)).toEqual([]);
  });

  it('opens before the host has answered, and says that it reads', async () => {
    let answer = (_: unknown) => {};
    const then = world.answer;
    world.answer = (type, payload) => (type === 'plan:talkOptions' ? new Promise((r) => { answer = () => r(then(type, payload)); }) : then(type, payload));
    await show();
    press(one('project-talk')!);
    await settle();
    expect(words(one('project-talk-panel'))).toContain('Reading what this host can start');
    expect(one<HTMLButtonElement>('project-talk-start')!.disabled).toBe(true);
    answer(null);
    await settle();
    expect(one<HTMLSelectElement>('project-talk-agent')!.value).toBe('claude');
  });

  it('asks for the host only where the project is on several', async () => {
    await show([HERE, THERE]);
    press(one('project-talk')!);
    await settle();
    pick('project-talk-host', THERE.hostKey);
    await settle();
    expect(words(one('project-talk-panel'))).toContain('/srv/web');
    press(one('project-talk-start')!);
    await settle();
    expect(launches()[0]).toMatchObject(THERE);
    expect(opened[0][0]).toBe(THERE.hostKey);
  });

  it('keeps the choice of the host where one cannot answer', async () => {
    const then = world.answer;
    world.answer = (type, payload) => (type === 'plan:talkOptions' && payload.hostKey === 'local' ? { hosts: [{ hostKey: 'local', label: 'x', error: 'Its session server is older' }] } : then(type, payload));
    await show([HERE, THERE]);
    press(one('project-talk')!);
    await settle();
    expect(words(one('project-talk-panel'))).toContain('Its session server is older');
    pick('project-talk-host', THERE.hostKey);
    expect(words(one('project-talk-panel'))).not.toContain('Its session server is older');
    await settle();
    expect(one<HTMLButtonElement>('project-talk-start')!.disabled).toBe(false);
  });

  it('opens nothing once it was cancelled or its page left, however late the host answers', async () => {
    let answer = () => {};
    const then = world.answer;
    world.answer = (type, payload) => (type === 'plan:talkLaunch' ? new Promise((r) => { answer = () => r(then(type, payload)); }) : then(type, payload));
    for (const leave of ['cancel', 'page']) {
      await show();
      press(one('project-talk-menu')!);
      await settle();
      press(one('project-talk-start')!);
      await settle();
      if (leave === 'cancel') press([...host.querySelectorAll('button')].find((b) => words(b) === 'Cancel')!);
      else { await unmount(page!); page = null; }
      answer();
      await settle();
      expect(opened, leave).toEqual([]);
      expect(sent, leave).toEqual([]);
      if (page) { expect(one('project-talk-panel')).toBeNull(); await unmount(page); page = null; }
    }
  });

  it('closes on Escape alone, and gives the keyboard back', async () => {
    const outer = vi.fn();
    window.addEventListener('keydown', outer);
    await show();
    press(one('project-talk-menu')!);
    await settle();
    expect(one('project-talk-panel')!.contains(document.activeElement)).toBe(true);
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    flushSync();
    window.removeEventListener('keydown', outer);
    expect(one('project-talk-panel')).toBeNull();
    expect(document.activeElement).toBe(one('project-talk-menu'));
    expect(outer).not.toHaveBeenCalled();
  });
});
