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
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));

const { world } = vi.hoisted(() => ({
  world: { asked: [] as Array<{ type: string; payload: Record<string, unknown> }>, answer: null as null | ((type: string, payload: Record<string, unknown>) => unknown) }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push({ type, payload });
    try { return { ok: true, value: world.answer!(type, payload) }; } catch (error) { return { ok: false, error }; }
  }
}));
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: async () => true }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: async () => null }));
vi.mock('$lib/stores/show-terminal', () => ({ showTerminal: () => true, pressShowTerminal: async (_id: string, show: () => boolean) => { show(); return null; } }));
vi.mock('$lib/stores/unplaced.svelte', () => ({ unplacedStore: { start: () => () => {} } }));
vi.mock('$lib/stores/ui-actions-wiring', () => ({ actionRoute: () => null }));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import NextDays from './NextDays.svelte';
import { withGoals } from './goal-fixtures';
import { LOCAL, NOW, UNDO, answerPlan, scenes, type PlanScene, type SceneName } from './plan-fixtures';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { MAY_NOT_MOVE, planAccess } from '$lib/stores/plan-access.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = <T extends HTMLElement = HTMLElement>(q: string) => document.querySelector<T>(q);
const all = (q: string) => [...document.querySelectorAll<HTMLElement>(q)];
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };
const id = (name: string) => `[data-testid="${name}"]`;
const mover = (item: string) => one(`[data-work-key="${LOCAL} ${item}"]`)!;
const queue = () => all(`${id('work-queued')} [data-item^="b-"]`).map((e) => e.dataset.item);
const moves = () => world.asked.filter((a) => a.type === 'plan:move').map((a) => a.payload);
const key = (e: HTMLElement, k: string, o: KeyboardEventInit = {}) => {
  const event = new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...o });
  e.dispatchEvent(event);
  flushSync();
  return event;
};

async function settle() { for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(scene: SceneName | PlanScene) {
  const s = typeof scene === 'string' ? scenes[scene]() : scene;
  world.answer = (type, payload) => answerPlan(s, type, payload);
  planView.open('days');
  page = mount(NextDays, { target: host, props: { now: NOW } });
  await settle();
}
async function pick(item: string, choice: string) {
  press(one(`[data-item="${item}"] ${id('work-more')}`)!);
  await settle();
  press(one(id(`move-${choice}`))!);
  await settle();
}

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  host = document.body.appendChild(document.createElement('div'));
  world.asked = [];
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planView.close();
  planAccess.reset();
  projectPlanStore.reset();
  projectGoalsStore.reset();
  host.remove();
  useFormats(resolveFormats());
});

describe('the next days', () => {
  it('has the work in its parts across projects and hosts, in the order it starts, and says what is paused', async () => {
    await show('busyLine');
    expect(queue()).toEqual(['b-load', 'b-digest', 'b-guide', 'b-tiles', 'b-dutch', 'b-storms', 'b-relay']);
    expect(words(one(id('work-running')))).toContain('orchard-api Passkey sign-in');
    expect(words(one('[data-item="c-index"]'))).toContain('Claude on cellar');
    expect(words(one(id('line-paused')))).toContain('paper-relay');
    // What runs and what is paused has no buttons to be moved with.
    expect(one(`[data-item="b-passkeys"] ${id('work-more')}`)).toBeNull();
    expect(one(`[data-item="b-relay"] ${id('work-more')}`)).toBeNull();
  });

  it('has the machines with what runs, waits and is reserved, and never takes an unread one for free', async () => {
    await show('busyLine');
    const machines = words(one(id('days-machines')));
    expect(machines).toContain('Reserved, starts 15:45');
    expect(machines).toContain('Expected 18:20');
    expect(machines).toContain('Kept free for the release');
    expect(machines).toContain('Only a reserved start is kept. The others are expected, not promised');
    expect(words(all(id('plan-machine')).find((m) => m.dataset.state === 'unread')!)).toContain('not counted as free');
    expect(machines).toContain('Nothing planned on loft.');
    expect(all(id('plan-machine'))).toHaveLength(3);
    press([...one(id('days-machines'))!.querySelectorAll('button')].find((b) => words(b) === 'Show it')!);
    expect(all(id('plan-machine'))).toHaveLength(4);
  });

  it('has the accounts with what is left and when each ends, and what the plan assumes', async () => {
    await show('busyLine');
    expect(all(id('plan-account')).map((a) => words(a.querySelector('small')))).toEqual([
      '23% left', '25% left', '60% left', 'What is left is not known, so it is not counted as free']);
    expect(words(one(id('days-accounts')))).toContain('Empty 15:50 to 18:20');
    const assumed = words(one(id('days-assumes')));
    for (const s of ['Machines count as they are now', 'A reserved start is kept', 'go on at today\'s pace', 'Times are measured from']) expect(assumed).toContain(s);
  });

  it('says which goal a move makes late, and nothing of those it leaves alone', async () => {
    const s = withGoals();
    // The last in the line is done after midnight, when the goal's day is over.
    const last = s.backlog[0].result!.items.at(-1)!;
    Object.assign(last, { ends: { halfBy: NOW + 5 * 3_600_000, mostBy: NOW + 11 * 3_600_000 }, unknown: null });
    await show(s);
    await pick('b-load', 'later');
    expect(all(`${id('move-goals')} li`).map(words)).toEqual([expect.stringMatching(/^Spring release \(11 Mar\) may miss its day: its last piece is done /)]);
    press(one(id('move-cancel'))!);
    await settle();
    expect(one(id('move-goals'))).toBeNull();
  });

  it('is one quiet line where a source is not there', async () => {
    await show('noSources');
    expect(all('[role="alert"]')).toHaveLength(0);
    expect(words(one(id('work-empty')))).toContain('The backlog is empty');
  });

  it('says that a host did not give its line', async () => {
    await show('hostAway');
    expect(words(host)).toMatch(/The backlog on cellar (is not known|is shown as last read)\. The host did not answer in time\.( |$)/);
  });

  it('says that a host is too old to give its line', async () => {
    await show('olderHost');
    expect(words(host)).toMatch(/The backlog on cellar (is not known|is shown as last read)\. It needs a newer BeagleTerm to show this\.( |$)/);
  });
});

describe('moving an item', () => {
  it('shows what gets earlier and what gets later, in which project, and changes nothing yet', async () => {
    await show('busyLine');
    await pick('b-guide', 'earlier');
    const effect = one(id('move-effect'))!;
    expect(words(effect)).toContain('Getting started guide: from 3 to 1 in line.');
    expect([...effect.querySelectorAll('tbody tr')].map((r) => words(r.querySelector('th')))).toEqual([
      'orchard-api Getting started guide', 'orchard-api Load test the new sign-in', 'tidepool Weekly digest e-mail']);
    expect(words(effect.querySelectorAll('tbody tr')[1])).toContain('1 h to 4 h later');
    expect(queue().slice(0, 3)).toEqual(['b-guide', 'b-load', 'b-digest']);
    expect(moves()).toEqual([]);
    expect(document.activeElement).toBe(mover('b-guide'));

    press(one(id('move-cancel'))!);
    await settle();
    expect(one(id('move-effect'))).toBeNull();
    expect(queue().slice(0, 3)).toEqual(['b-load', 'b-digest', 'b-guide']);
    expect(moves()).toEqual([]);
    expect(document.activeElement).toBe(mover('b-guide'));
  });

  it('makes it, keeps the undo in sight with what was done, and undoes it', async () => {
    await show('busyLine');
    await pick('b-guide', 'earlier');
    press(one(id('move-apply'))!);
    await settle();
    expect(moves()).toEqual([{ hostKey: LOCAL, id: 'b-guide', beforeId: 'b-load', order: 'order-1' }]);
    expect(one(id('move-effect'))).toBeNull();
    expect(words(one(`${id('move-undo-bar')} p`))).toBe('Getting started guide is now 1 in line, it was 3. Others: 2 later.');
    expect(queue().slice(0, 3)).toEqual(['b-guide', 'b-load', 'b-digest']);

    // It stays while another move is looked at.
    await pick('b-dutch', 'first');
    expect(one(id('move-undo-bar'))).not.toBeNull();
    press(one(id('move-cancel'))!);

    press(one(id('move-undo'))!);
    await settle();
    expect(moves()[1]).toEqual({ hostKey: LOCAL, ...UNDO });
    expect(queue().slice(0, 3)).toEqual(['b-load', 'b-digest', 'b-guide']);
    expect(one(id('move-undo-bar'))).toBeNull();
    expect(words(host)).toContain('The move was undone.');
  });

  it('goes with the keys alone: Alt and an arrow, Enter, and Escape that leaves the page open', async () => {
    await show('busyLine');
    mover('b-guide').focus();
    expect(key(mover('b-guide'), 'ArrowUp', { altKey: true }).defaultPrevented).toBe(true);
    await settle();
    expect(queue()[0]).toBe('b-guide');
    expect(document.activeElement).toBe(mover('b-guide'));
    key(mover('b-guide'), 'Escape');
    await settle();
    expect(one(id('move-effect'))).toBeNull();
    expect(planView.isOpen).toBe(true);

    key(mover('b-guide'), 'ArrowUp', { altKey: true });
    await settle();
    // A key still held from before is not a yes.
    key(mover('b-guide'), 'Enter', { repeat: true });
    await settle();
    expect(moves()).toEqual([]);
    key(mover('b-guide'), 'Enter');
    await settle();
    expect(moves()).toHaveLength(1);
  });

  it('a move chosen in the detail closes it, and the row has the keyboard while the effect shows', async () => {
    await show('busyLine');
    mover('b-guide').click();
    await settle();
    expect(one(id('work-detail'))).not.toBeNull();
    one(id('detail-move-earlier'))!.click();
    await settle();
    expect(one(id('work-detail'))).toBeNull();
    expect(one(id('move-effect'))).not.toBeNull();
    expect(document.activeElement).toBe(mover('b-guide'));
  });

  it('on a device that may not move work: says so before, shows the preview, and has no way to make it', async () => {
    planAccess.ofDevice(false);
    await show('busyLine');
    expect(MAY_NOT_MOVE).toContain('“Start agents” for it in Settings › Remote access');
    expect(words(host)).not.toContain('Enter uses the order');
    await pick('b-guide', 'earlier');
    const effect = one(id('move-effect'))!;
    expect(words(effect)).toContain('from 3 to 1 in line');
    expect(words(one(id('move-elsewhere')))).toBe(MAY_NOT_MOVE);
    expect(one(id('move-apply'))).toBeNull();
    expect(words(effect)).not.toContain('undo');
    key(mover('b-guide'), 'Enter');
    await settle();
    expect(moves()).toEqual([]);

    // Its host says yes: the same page can make it.
    planAccess.ofDevice(true);
    await settle();
    expect(one(id('move-elsewhere'))).toBeNull();
    press(one(id('move-apply'))!);
    await settle();
    expect(moves()).toHaveLength(1);
  });

  it.each([['a move', 'Nothing was moved.'], ['an undo', 'The move was not undone.']])('when the permission is taken away before %s: says why, shows the real line, and the controls go', async (what, said) => {
    const s = scenes.busyLine();
    await show(s);
    await pick('b-guide', 'earlier');
    const refuse = () => {
      world.answer = (type, payload) => {
        // The device gate's own answer.
        if (type === 'plan:move') throw { code: 'backend', message: 'Not allowed', payload: { code: 'forbidden', message: 'Not allowed' } };
        return answerPlan(s, type, payload);
      };
    };
    if (what === 'a move') refuse();
    press(one(id('move-apply'))!);
    await settle();
    if (what === 'an undo') { refuse(); press(one(id('move-undo'))!); await settle(); }

    expect(words(one(`${id('move-told')} span`))).toBe(`${said} ${MAY_NOT_MOVE}`);
    // The move that could not be undone stands.
    expect(queue().slice(0, 3)).toEqual(what === 'a move' ? ['b-load', 'b-digest', 'b-guide'] : ['b-guide', 'b-load', 'b-digest']);
    expect(planAccess.mayMove).toBe(false);
    expect(one(id('move-undo-bar'))).toBeNull();
    const sent = moves().length;
    await pick('b-dutch', 'first');
    expect(one(id('move-apply'))).toBeNull();
    key(mover('b-dutch'), 'Enter');
    await settle();
    expect(moves()).toHaveLength(sent);
  });

  it('keeps what a move did in sight without the undo, once the device may not move work', async () => {
    await show('busyLine');
    await pick('b-guide', 'earlier');
    press(one(id('move-apply'))!);
    await settle();
    planAccess.ofDevice(false);
    await settle();
    expect(words(one(id('move-undo-bar')))).toContain('is now 1 in line');
    expect(one(id('move-undo'))).toBeNull();
  });

  it('says why a move was refused, and shows the line as it is', async () => {
    const s = scenes.busyLine();
    await show(s);
    await pick('b-guide', 'earlier');
    world.answer = (type, payload) => {
      if (type === 'plan:move') throw { code: 'backend', message: 'The queue has changed since; look at it again before you move this item' };
      return answerPlan(s, type, payload);
    };
    press(one(id('move-apply'))!);
    await settle();
    expect(words(one(id('move-told')))).toContain('The queue has changed since');
    expect(one(id('move-undo-bar'))).toBeNull();
    expect(queue()[0]).toBe('b-load');
    press(one(`${id('move-told')} button`)!);
    expect(one(id('move-told'))).toBeNull();
  });
});

it.each(Object.keys(scenes) as SceneName[])('has no fault a screen reader would meet: %s', async (name) => {
  await show(name);
  const button = one('[data-work-key]');
  if (button) { key(button, 'ArrowDown', { altKey: true }); await settle(); }
  const r = await axe.run(one(id('plan-frame'))!, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'heading-order': { enabled: false } } });
  expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
});
