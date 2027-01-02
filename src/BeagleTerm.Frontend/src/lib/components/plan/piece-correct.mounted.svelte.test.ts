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
  send, on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));

const { world, opened, send } = vi.hoisted(() => ({
  send: vi.fn(),
  world: { scene: null as unknown, asked: [] as Array<{ type: string; payload: Record<string, unknown> }>, answer: null as null | ((type: string, payload: Record<string, unknown>) => Promise<unknown>) },
  opened: { posts: [] as string[], pages: [] as unknown[], terminals: [] as string[], refuse: null as string | null }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push({ type, payload });
    try { return { ok: true, value: await world.answer!(type, payload) }; } catch (error) { return { ok: false, error }; }
  }
}));
vi.mock('$lib/stores/posts.svelte', () => ({ posts: {
  all: [{ id: 'post-1', hostKey: 'local', from: { processId: 't-auth' }, surface: { id: 's-1' } }], closed: []
}, notices: { openPanel: () => {}, unreadCount: () => 0 } }));
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: async (p: { id: string }) => { opened.posts.push(p.id); return true; } }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: async (r: unknown) => { opened.pages.push(r); return null; } }));
vi.mock('$lib/stores/show-terminal', () => ({
  showTerminal: (id: string) => { opened.terminals.push(id); return true; },
  pressShowTerminal: async (id: string, show: () => boolean) => { if (opened.refuse) return opened.refuse; show(); return id ? null : null; }
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { activeDesktopId: 'd1', locateDaemonProcessPane: () => null } }));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: { request: () => {} } }));
vi.mock('$lib/stores/unplaced.svelte', () => ({ unplacedStore: { start: () => () => {} } }));

import { flushSync, mount, tick, unmount } from 'svelte';
import AllProjects from './AllProjects.svelte';
import { NOW, answerPlan, scenes, type PlanScene } from './plan-fixtures';
import { withCorrection } from './correct-fixtures';
import { refusal } from './goal-fixtures';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { pieceCorrections } from '$lib/stores/piece-corrections.svelte';
import { planAccess } from '$lib/stores/plan-access.svelte';
import { planGroup } from '$lib/stores/plan-group.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = <T extends HTMLElement = HTMLElement>(q: string) => host.querySelector<T>(q);
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };

async function settle() { for (let i = 0; i < 6; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(scene: PlanScene, by: 'project' | 'goal' = 'project') {
  world.answer = async (type, payload) => (type === 'ui:pref:get' ? { key: payload.key, value: by } : answerPlan(scene, type, payload));
  planView.open('overview');
  page = mount(AllProjects, { target: host, props: { now: NOW } });
  await settle();
}
const id = (name: string) => `[data-testid="${name}"]`;
const at = (name: string) => one(id(name))!;
const changes = () => world.asked.filter((a) => a.type === 'piece:correct').map((a) => a.payload);
async function openPiece(title: string) { press(all(id('plan-piece')).find((e) => words(e.querySelector('.title')) === title)!); await settle(); }

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  host = document.body.appendChild(document.createElement('div'));
  Object.assign(opened, { posts: [], pages: [], terminals: [], refuse: null });
  world.asked = [];
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planView.close();
  projectPlanStore.reset();
  planAccess.reset();
  planGroup.reset();
  projectGoalsStore.reset();
  pieceCorrections.reset();
  host.remove();
  useFormats(resolveFormats());
});

const part = (name: string) => all(id('piece-part')).find((e) => words(e).startsWith(name))!;
const pressIn = (e: HTMLElement, name: string) => press([...e.querySelectorAll<HTMLElement>('button')].find((b) => words(b) === name)!);
/** `bind:value` reads the choice through `:checked`, which happy-dom knows for inputs only: without this it is always the first option. */
const choose = (e: HTMLElement, value: string) => {
  const select = e as HTMLSelectElement;
  const find = HTMLElement.prototype.querySelector.bind(select);
  select.querySelector = ((q: string) => (q === ':checked' ? select.options[select.selectedIndex] ?? null : find(q))) as typeof select.querySelector;
  select.value = value;
  select.dispatchEvent(new Event('change', { bubbles: true }));
  flushSync();
};
const submit = async (name: string) => { at(name).dispatchEvent(new SubmitEvent('submit', { bubbles: true, cancelable: true })); await settle(); };

describe('what belongs to a piece, corrected', () => {
  it('is taken out without a question, and Undo puts it back', async () => {
    await show(scenes.normal());
    await openPiece('Rate limits per customer');
    expect(one(id('piece-said'))).toBeNull();
    press(at('piece-correct-open'));
    pressIn(part('Agent limits'), 'Does not belong');
    await settle();
    expect(changes()).toEqual([{ hostKey: 'local', project: expect.any(String), piece: 'branch:feat/rate-limits', part: 'terminal:t-limits', belongs: false, seen: null }]);
    expect(part('Agent limits')).toBeUndefined();
    expect(words(at('piece-said'))).toBe('“limits”: you said it does not belong here.Take back');
    expect(words(at('correct-undo-bar'))).toContain('“limits” was taken out of “Rate limits per customer”.');
    expect(document.activeElement).not.toBe(document.body);
    press(at('correct-undo'));
    await settle();
    expect(part('Agent limits')).toBeDefined();
    expect(one(id('piece-said'))).toBeNull();
    expect(one(id('correct-undo-bar'))).toBeNull();
  });

  it('is put with other work, and a branch needs a name', async () => {
    await show(scenes.normal());
    await openPiece('Rate limits per customer');
    press(at('piece-correct-open'));
    pressIn(part('Pull request #41'), 'Put elsewhere');
    await submit('piece-move');
    expect(words(at('piece-move'))).toContain('Choose where it belongs.');
    expect(at('piece-move-to').getAttribute('aria-invalid')).toBe('true');
    choose(at('piece-move-to'), 'new');
    await submit('piece-move');
    expect(words(at('piece-move'))).toContain('Give the name of a branch, without spaces.');
    expect(at('piece-move-to').getAttribute('aria-invalid')).toBeNull();
    expect(host.querySelector(`#${at('piece-move-branch').getAttribute('aria-describedby')}`)?.textContent).toContain('without spaces');
    expect(changes()).toEqual([]);
    choose(at('piece-move-to'), 'branch:feat/passkeys');
    await submit('piece-move');
    expect(changes()[0]).toMatchObject({ piece: 'branch:feat/passkeys', part: 'pr:41', belongs: true, seen: null });
    await openPiece('Move sign-in to passkeys');
    expect(words(at('plan-detail'))).toContain('#41you put it here');
    expect(words(at('piece-said'))).toContain('Pull request #41: you put it here.');
  });

  it('is undone in one request for each change, with all it had replaced', async () => {
    const s = scenes.normal();
    await show(s);
    const project = projectPlanStore.overview!.projects.find((p) => p.pieces.some((x) => x.id === 'branch:feat/rate-limits'))!;
    const say = (belongs: boolean, piece: string, seen: string | null) =>
      pieceCorrections.correct('x', [{ hostKey: 'local', hostLabel: '', project: project.parts[0].key, piece, part: 'pr:41', belongs, seen }], [], 'Done.');
    const last = () => s.corrected!.said.at(-1)!.version;
    await say(false, 'branch:feat/rate-limits', null);
    await say(true, 'branch:feat/passkeys', last());
    const before = structuredClone(s.corrected!.said);
    await say(true, 'branch:feat/rate-limits', last());
    expect(s.corrected!.said).toHaveLength(1);
    expect(await pieceCorrections.undo()).toBe(true);
    const byVersion = (a: { version: string }, b: { version: string }) => (a.version < b.version ? -1 : 1);
    expect([...s.corrected!.said].sort(byVersion)).toEqual(before.sort(byVersion));
    expect(changes()).toHaveLength(4);
  });

  it('on one host goes on when another refuses, and so does the way back', async () => {
    await show(scenes.normal());
    const refusing = new Set(['far']);
    const kept: string[] = [];
    world.answer = async (type, p) => {
      if (type !== 'piece:correct') return answerPlan(scenes.normal(), type, p);
      if (refusing.has(String(p.hostKey))) throw refusal('failed', `${p.hostKey} said no`);
      kept.push(`${p.hostKey} ${p.piece} ${p.belongs}`);
      return { hostKey: p.hostKey, set: p.belongs === null ? null : { part: p.part, piece: p.piece, belongs: p.belongs, at: 1, version: `${p.hostKey} ${p.piece}` }, removed: [] };
    };
    const step = (hostKey: string, piece: string, belongs: boolean) => ({ hostKey, hostLabel: hostKey, project: 'k', piece, part: 'task:k', belongs, seen: null });
    const move = [step('far', 'branch:y', true), step('near', 'branch:y', true), step('far', 'branch:x', false), step('near', 'branch:x', false)];
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    expect(kept).toEqual(['near branch:y true', 'near branch:x false']);
    expect(pieceCorrections.faultAt('x')).toMatch(/^On .*far.*: far said no\.$/);

    refusing.clear();
    await pieceCorrections.correct('x', move, [], 'Moved.');
    kept.length = 0;
    refusing.add('near');
    expect(await pieceCorrections.undo()).toBe(false);
    expect(kept).toEqual(['far branch:x null', 'far branch:y null']);
    expect(pieceCorrections.undoFault).toContain('near said no');
    refusing.clear();
    expect(await pieceCorrections.undo()).toBe(true);
    expect(kept.slice(2)).toEqual(['near branch:x null', 'near branch:y null']);
    expect(pieceCorrections.undoable).toBeNull();
  });

  it('done by one host and later by another is undone on both', async () => {
    await show(scenes.normal());
    const has = new Map<string, string>();
    let away = true;
    world.answer = async (type, p) => {
      if (type !== 'piece:correct') return answerPlan(scenes.normal(), type, p);
      const host = String(p.hostKey);
      if (host === 'far' && away) throw refusal('failed', 'far said no');
      if (p.belongs === null) { has.delete(host); return { hostKey: host, set: null, removed: [] }; }
      if (has.has(host)) return { hostKey: host, set: null, removed: [] };
      has.set(host, `${host} 1`);
      return { hostKey: host, set: { part: p.part, piece: p.piece, belongs: true, at: 1, version: `${host} 1` }, removed: [] };
    };
    const move = ['near', 'far'].map((hostKey) => ({ hostKey, hostLabel: hostKey, project: 'k', piece: 'branch:y', part: 'pr:4', belongs: true, seen: null }));
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    away = false;
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(true);
    expect([...has.keys()]).toEqual(['near', 'far']);
    expect(await pieceCorrections.undo()).toBe(true);
    expect([...has.keys()]).toEqual([]);
  });

  it('on a host whose answer never came is named, and Undo does not say that all is as before', async () => {
    await show(scenes.normal());
    let silent = ['far'];
    world.answer = async (type, p) => {
      if (type !== 'piece:correct') return answerPlan(scenes.normal(), type, p);
      if (silent.includes(String(p.hostKey))) throw { code: 'timeout', message: 'timed out' };
      return { hostKey: p.hostKey, set: p.belongs === null ? null : { part: p.part, piece: p.piece, belongs: p.belongs, at: 1, version: 'v1' }, removed: [] };
    };
    const move = ['near', 'far'].map((hostKey) => ({ hostKey, hostLabel: hostKey, project: 'k', piece: 'branch:y', part: 'pr:4', belongs: true, seen: null }));
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    expect(pieceCorrections.undoable).toMatchObject({ can: true, text: expect.stringMatching(/^Moved\. No answer came from .*far.*, so Undo leaves that as it is\.$/) });
    expect(await pieceCorrections.undo()).toBe(true);
    expect(pieceCorrections.said).toMatch(/except perhaps on .*far/);
    // Nobody answered: there is nothing to undo, and it is still said.
    silent = ['near', 'far'];
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    await settle();
    expect(words(at('correct-undo-bar'))).toContain('it is not known whether the change was made there.');
    expect(one(id('correct-undo'))).toBeNull();
  });

  /** Hosts that do what is asked, but for `silent` steps, which get no answer. */
  const hosts = (silent: Set<string>) => {
    let n = 0;
    world.answer = async (type, p) => {
      if (type !== 'piece:correct') return answerPlan(scenes.normal(), type, p);
      if (silent.has(`${p.hostKey} ${p.piece}`)) throw { code: 'timeout', message: 'timed out' };
      const set = p.belongs === null ? null : { part: p.part, piece: p.piece, belongs: p.belongs, at: 1, version: `v${++n}` };
      return { hostKey: p.hostKey, set, removed: set ? [] : [{ part: p.part, piece: p.piece, belongs: true, at: 1, version: p.seen }] };
    };
  };
  const step = (hostKey: string, piece: string, belongs: boolean, project = 'k') => ({ hostKey, hostLabel: hostKey, project, piece, part: 'task:k', belongs, seen: null });

  it('is not taken out anywhere while no host has it where it was to go', async () => {
    await show(scenes.normal());
    const silent = new Set(['near branch:y']);
    hosts(silent);
    const move = [step('near', 'branch:y', true), step('near', 'branch:x', false), step('far', 'branch:x', false)];
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    expect(changes().map((c) => `${c.hostKey} ${c.piece}`)).toEqual(['near branch:y']);
    silent.clear();
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(true);
    expect(changes().slice(1).map((c) => `${c.hostKey} ${c.piece}`)).toEqual(['near branch:y', 'near branch:x', 'far branch:x']);
  });

  it('is not taken from where it was put while it may have been taken out where it was', async () => {
    await show(scenes.normal());
    hosts(new Set(['near branch:x']));
    expect(await pieceCorrections.correct('x', [step('near', 'branch:y', true), step('near', 'branch:x', false)], [], 'Moved.')).toBe(false);
    expect(pieceCorrections.undoable).toMatchObject({ can: false, text: expect.stringMatching(/^Moved\. An answer from .*near.* did not come, so it is not known whether it was taken out there\. Take back by hand what should not hold\.$/) });
    world.asked = [];
    expect(await pieceCorrections.undo()).toBe(false);
    expect(changes()).toEqual([]);
    // The second try is answered: all of it has a way back now.
    hosts(new Set());
    expect(await pieceCorrections.correct('x', [step('near', 'branch:y', true), step('near', 'branch:x', false)], [], 'Moved.')).toBe(true);
    expect(pieceCorrections.undoable).toEqual({ can: true, text: 'Moved.' });
  });

  it('goes on being undone where it was left, once one host has it back', async () => {
    await show(scenes.normal());
    const silent = new Set<string>();
    hosts(silent);
    // Two have the piece it leaves, a third the piece it goes to.
    await pieceCorrections.correct('x', [step('third', 'branch:y', true), step('near', 'branch:x', false), step('far', 'branch:x', false)], [], 'Moved.');
    silent.add('far branch:x').add('third branch:y');
    expect(await pieceCorrections.undo()).toBe(false);
    silent.delete('third branch:y');
    world.asked = [];
    expect(await pieceCorrections.undo()).toBe(false);
    expect(changes().map((c) => `${c.hostKey} ${c.piece}`)).toEqual(['far branch:x', 'third branch:y']);
    silent.clear();
    expect(await pieceCorrections.undo()).toBe(true);
    expect(pieceCorrections.undoable).toBeNull();
  });

  it('is not taken from where it was put while no host has it back where it was', async () => {
    await show(scenes.normal());
    const silent = new Set<string>();
    hosts(silent);
    // One host has the piece it goes to, another the one it leaves.
    expect(await pieceCorrections.correct('x', [step('near', 'branch:y', true), step('far', 'branch:x', false)], [], 'Moved.')).toBe(true);
    world.asked = [];
    silent.add('far branch:x');
    expect(await pieceCorrections.undo()).toBe(false);
    expect(changes().map((c) => `${c.hostKey} ${c.piece}`)).toEqual(['far branch:x']);
    expect(pieceCorrections.undoable?.can).toBe(true);
    silent.clear();
    expect(await pieceCorrections.undo()).toBe(true);
    expect(changes().slice(1).map((c) => `${c.hostKey} ${c.piece}`)).toEqual(['far branch:x', 'near branch:y']);
    expect(pieceCorrections.undoable).toBeNull();
  });

  it('on one more host at a second try is undone in one go', async () => {
    await show(scenes.normal());
    const silent = new Set(['far branch:y']);
    hosts(silent);
    // Both have the piece it goes to, one the piece it leaves.
    const move = [step('far', 'branch:y', true), step('near', 'branch:y', true), step('near', 'branch:x', false)];
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    silent.clear();
    const answer = world.answer!;
    // The one that had done it has nothing to write.
    world.answer = async (type, p) => (type === 'piece:correct' && p.hostKey === 'near' && p.belongs !== null ? { hostKey: 'near', set: null, removed: [] } : answer(type, p));
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(true);
    world.asked = [];
    expect(await pieceCorrections.undo()).toBe(true);
    expect(changes().map((c) => `${c.hostKey} ${c.piece}`)).toEqual(['near branch:x', 'far branch:y', 'near branch:y']);
    expect(pieceCorrections.said).toBe('It is as it was before.');
  });

  it('made again after half of it was undone is undone as a whole', async () => {
    await show(scenes.normal());
    const silent = new Set<string>();
    hosts(silent);
    const move = [step('near', 'branch:y', true), step('near', 'branch:x', false)];
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(true);
    // Back where it was, and still where it was put.
    silent.add('near branch:y');
    expect(await pieceCorrections.undo()).toBe(false);
    silent.clear();
    const answer = world.answer!;
    // It is there already, so only taking it out is written.
    world.answer = async (type, p) => (type === 'piece:correct' && p.belongs === true ? { hostKey: 'near', set: null, removed: [] } : answer(type, p));
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(true);
    world.asked = [];
    expect(await pieceCorrections.undo()).toBe(true);
    expect(changes().map((c) => `${c.hostKey} ${c.piece} ${c.belongs}`)).toEqual(['near branch:x null', 'near branch:y null']);
    expect(pieceCorrections.undoable).toBeNull();
  });

  it('put there by a request whose answer was lost is not said to be as before once the rest is undone', async () => {
    await show(scenes.normal());
    let lost = true;
    world.answer = async (type, p) => {
      if (type !== 'piece:correct') return answerPlan(scenes.normal(), type, p);
      if (p.belongs === true) {
        if (lost) throw { code: 'timeout', message: 'timed out' };
        return { hostKey: p.hostKey, set: null, removed: [] };
      }
      const set = p.belongs === null ? null : { part: p.part, piece: p.piece, belongs: false, at: 1, version: 'v2' };
      return { hostKey: p.hostKey, set, removed: set ? [] : [{ part: p.part, piece: p.piece, belongs: false, at: 1, version: 'v2' }] };
    };
    const move = [step('near', 'branch:y', true), step('near', 'branch:x', false)];
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(false);
    lost = false;
    expect(await pieceCorrections.correct('x', move, [], 'Moved.')).toBe(true);
    expect(pieceCorrections.undoable).toMatchObject({ can: true, text: expect.stringMatching(/An answer from .*near.* did not come, so Undo may not put everything back there\.$/) });
    expect(await pieceCorrections.undo()).toBe(true);
    expect(pieceCorrections.said).toMatch(/except perhaps on .*near/);
  });

  it('in one project is not undone with the same change in another', async () => {
    await show(scenes.normal());
    hosts(new Set());
    await pieceCorrections.correct('one x', [step('far', 'branch:y', true, 'one')], [], 'First.');
    await pieceCorrections.correct('two x', [step('near', 'branch:y', true, 'two')], [], 'Second.');
    world.asked = [];
    expect(await pieceCorrections.undo()).toBe(true);
    expect(changes().map((c) => c.project)).toEqual(['two']);
    expect(pieceCorrections.said).toBe('It is as it was before.');
  });

  it('that was taken back elsewhere already is not said to be as before', async () => {
    await show(scenes.normal());
    hosts(new Set());
    await pieceCorrections.correct('x', [step('near', 'branch:y', true)], [], 'Moved.');
    world.answer = async (type, p) => (type === 'piece:correct' ? { hostKey: p.hostKey, set: null, removed: [] } : answerPlan(scenes.normal(), type, p));
    expect(await pieceCorrections.undo()).toBe(true);
    expect(pieceCorrections.said).toBe('The change had been taken back already.');
  });

  it('is known once a host that gave no answer says that it was made', async () => {
    await show(scenes.normal());
    hosts(new Set(['near branch:y']));
    await pieceCorrections.correct('x', [step('near', 'branch:y', true)], [], 'Moved.');
    expect(pieceCorrections.undoable?.can).toBe(false);
    world.answer = async (type, p) => (type === 'piece:correct' ? { hostKey: p.hostKey, set: null, removed: [] } : answerPlan(scenes.normal(), type, p));
    expect(await pieceCorrections.correct('x', [step('near', 'branch:y', true)], [], 'Moved.')).toBe(true);
    expect(pieceCorrections.undoable).toBeNull();
  });

  it('that somebody was faster with says so there, and changes nothing', async () => {
    await show(scenes.normal());
    await openPiece('Rate limits per customer');
    const answer = world.answer!;
    world.answer = async (t, p) => { if (t === 'piece:correct') throw refusal('changed', 'What belongs to this work was changed meanwhile'); return answer(t, p); };
    press(at('piece-correct-open'));
    pressIn(part('Agent limits'), 'Does not belong');
    await settle();
    expect(words(at('piece-correct-fault'))).toBe('What belongs to this work was changed meanwhile. Look at it as it is now, and choose again.');
    expect(one(id('correct-undo-bar'))).toBeNull();
  });

  it('is only shown on a paired device', async () => {
    planAccess.ofDevice(true, true);
    planGroup.set('project');
    await show(withCorrection());
    await openPiece('Rate limits per customer');
    expect(words(at('piece-said'))).toBe('“limits”: you said it does not belong here.');
    expect(at('piece-correct').querySelector('button')).toBeNull();
  });
});
