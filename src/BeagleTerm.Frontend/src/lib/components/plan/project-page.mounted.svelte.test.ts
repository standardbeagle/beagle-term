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

const { world, opened } = vi.hoisted(() => ({
  world: { asked: [] as string[], answer: null as null | ((type: string, payload: Record<string, unknown>) => unknown) },
  opened: { pages: [] as unknown[], terminals: [] as string[], refuse: null as string | null }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push(type);
    try { return { ok: true, value: world.answer!(type, payload) }; } catch (error) { return { ok: false, error }; }
  }
}));
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: async () => true }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: async (r: unknown) => { opened.pages.push(r); return null; } }));
vi.mock('$lib/stores/show-terminal', () => ({
  showTerminal: (id: string) => { opened.terminals.push(id); return true; },
  pressShowTerminal: async (_id: string, show: () => boolean) => { if (opened.refuse) return opened.refuse; show(); return null; }
}));
vi.mock('$lib/stores/unplaced.svelte', () => ({ unplacedStore: { start: () => () => {} } }));
vi.mock('$lib/stores/ui-actions-wiring', () => ({ actionRoute: () => null }));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import ProjectPage from './ProjectPage.svelte';
import { NOW, ORCHARD, PAPERKITE, TIDEPOOL, answerPlan, scenes, summaryFor, summaryOf, type PlanScene, type SceneName } from './plan-fixtures';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { projectPanel, projectSummaryStore } from '$lib/stores/project-summary.svelte';
import { windowKeyOf } from '$lib/utils/rail-projects';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = <T extends HTMLElement = HTMLElement>(q: string) => host.querySelector<T>(q);
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };
/** A scene's first project, by the window's key. */
const keyOf = (s: PlanScene) => windowKeyOf(s.overview[0].result!.projects[0].key, s.overview[0].hostKey);
const part = (id: string) => words(one(`[data-testid="project-${id}"]`));

async function settle() { for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(scene: SceneName | PlanScene, key: string, summary: unknown = { hosts: [] }) {
  const s = typeof scene === 'string' ? scenes[scene]() : scene;
  world.answer = (type, payload) => {
    if (type.startsWith('plan:')) return answerPlan(s, type, payload);
    if (type === 'project:summary') return summaryFor(summary, payload);
    throw new Error(`Not asked of: ${type}`);
  };
  planView.open('project', { projectKey: key });
  page = mount(ProjectPage, { target: host, props: { now: NOW } });
  await settle();
}

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  host = document.body.appendChild(document.createElement('div'));
  Object.assign(opened, { pages: [], terminals: [], refuse: null });
  world.asked = [];
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planView.close();
  projectPanel.close();
  projectPlanStore.reset();
  await projectSummaryStore.refresh();
  host.remove();
  useFormats(resolveFormats());
});

describe('a project', () => {
  it('says the next step first, then what waits, its pieces, and what each source has', async () => {
    await show('normal', ORCHARD);
    expect(words(one('.title'))).toBe('orchard-api');
    expect(part('next')).toBe('You: Keep password sign-in for old accounts?');
    expect(all('[data-testid="plan-waits"] .t').map(words)).toEqual(['Keep password sign-in for old accounts?', 'Faster first sign-in']);
    expect(all('[data-testid="plan-piece"] .title').map(words)).toEqual(['Move sign-in to passkeys', 'Rate limits per customer', 'Load test the new sign-in', 'Faster first sign-in']);
    expect(part('pull-requests')).toContain('#41 Rate limits per customer2 checks running: unit tests and browser tests, 7 passed');
    expect(part('issues')).toContain('Worked on in "Rate limits per customer"');
    expect(part('issues')).toContain('1 more is not listed here.');
    expect(part('tasks')).toContain('Ask the bank for a test account');
    expect(part('runs')).toContain('Unit tests');
    expect(words(one('[data-testid="project-backlog"]'))).toMatch(/1 running.*Passkey sign-in/);
    expect(part('merged')).toContain('took 6 h');
    expect(part('terminals')).toContain('auth Needs you');
    expect(part('checks')).toContain('No runs seen yet.');
  });

  it('is one quiet line where a source is not there', async () => {
    await show('noSources', windowKeyOf(PAPERKITE, 'local'));
    expect(part('pull-requests')).toContain('The GitHub command line tool is not on this host.');
    expect(part('tasks')).toContain('No task tracker is connected');
    expect(part('runs')).toContain('No build or test run of this project');
    expect(words(one('[data-testid="project-backlog"]'))).toContain('Nothing waits or runs');
    expect(host.querySelectorAll('[role="alert"]')).toHaveLength(0);
  });

  it('says "at least" where not everything was counted, and what it could not place', async () => {
    const s = scenes.cutShort();
    for (const w of Object.values(s.work)) { w.github.partial = true; w.tasks.more = true; }
    await show(s, ORCHARD);
    expect(words(one('[aria-labelledby="project-agents"]'))).toContain('At least 12. Nothing for you to do');
    expect(words(one('[aria-label="Pieces of work"]'))).toMatch(/At least \d+ more are not listed here\./);
    expect(part('pull-requests')).toContain('Pull requestsat least 420');
    expect(part('pull-requests')).toContain('#7 Shorter start page2 checks failed, read up to 10 min before the others');
    expect(part('pull-requests')).toMatch(/#8 Say what the search looked at.*read 8 min ago/);
    expect(part('issues')).toContain('Issuesat least 3');
    expect(part('tasks')).toContain('At least 3 more are not listed here.');
    expect(all('[data-testid="plan-caution"]').map(words)).toEqual(['The folder of 1 terminal did not answer, so it is not known which project it is in.']);
  });

  it('names what is next to finish without a time', async () => {
    await show('cutShort', TIDEPOOL);
    expect(words(host)).toContain('Next to finish: Compress old snapshots, with no basis for a time yet.');
  });

  it('says the same of a piece and its pull request where they stand still', async () => {
    await show('standsStill', TIDEPOOL);
    expect(words(one('[aria-label="Pieces of work"]'))).toContain('Merge queue stands still, 3 h');
    expect(part('pull-requests')).toContain('place 2 in the merge queue, which stands still');
    expect(words(host)).not.toContain('Next to finish: Compress old snapshots');
  });

  it('keeps what was read while GitHub is held back, and says when it is read again', async () => {
    await show('heldBack', ORCHARD);
    expect(part('pull-requests')).toContain('As read 3 h ago. Read less often for now, so your GitHub login keeps requests for your own use, it is read again from 16:10');
    expect(part('pull-requests')).toContain('#41 Rate limits per customer');
  });

  it('says which first commit is still being read', async () => {
    await show('lateUnread', ORCHARD);
    expect(part('late')).toBe('At least 2 pieces are late.');
    expect(words(all('[data-testid="plan-piece"]')[2])).toContain('Not read yet');
  });

  it('opens a piece beside it, with how each link is known and which are missing', async () => {
    await show('lateWork', ORCHARD);
    const row = all('[data-testid="plan-piece"]')[1];
    expect(words(row.querySelector('[data-testid="plan-late"]'))).toBe('Late since 11 Mar, by the date of Spring release, holds up Spring release and issue #12');
    expect(part('late')).toBe('2 pieces are late.');
    press(row);
    await settle();
    const detail = words(one('[data-testid="plan-detail"]'));
    expect(detail).toContain('it is on this branch');
    expect(detail).toContain('its pull request closes it');
    expect(words(one('[data-testid="plan-missing"]'))).toContain('BacklogNot from the backlog');
    expect(words(one('[data-testid="plan-late-detail"]'))).toBe('Late since 11 Mar, by the date of Spring release.');
    press(one('[aria-label="Close the detail"]')!);
    await settle();
    expect(one('[data-testid="plan-detail"]')).toBeNull();
    expect(document.activeElement).toBe(row);
  });

  it('goes to another project, and back to all of them', async () => {
    await show('normal', ORCHARD);
    const pick = one<HTMLSelectElement>('[data-testid="project-picker"]')!;
    expect([...pick.options].map((o) => o.text)).toEqual(['orchard-api', 'paperkite', 'tidepool']);
    pick.value = TIDEPOOL;
    pick.dispatchEvent(new Event('change', { bubbles: true }));
    expect(planView.projectKey).toBe(TIDEPOOL);
    press(one('.back')!);
    expect(planView.page).toBe('overview');
  });

  it('opens a terminal, and says beside it why it could not', async () => {
    await show('normal', ORCHARD);
    opened.refuse = 'It has just ended.';
    press(one('[aria-label="Show the terminal auth"]')!);
    await settle();
    expect(part('terminals')).toContain('It has just ended.');
    opened.refuse = null;
    press(one('[aria-label="Show the terminal auth"]')!);
    await settle();
    expect(opened.terminals).toContain('t-auth');
    expect(planView.isOpen).toBe(false);
  });

  it('answers what the terminal itself asks in place, beside its own row only', async () => {
    const s = scenes.normal();
    const o = s.overview[0].result!;
    o.attention.needsYou[0] = { ...o.attention.needsYou[0], kind: 'permission', surfaceId: null, noticeId: null };
    const summary = summaryOf(s) as { hosts: Array<{ summary: { projects: Array<{ terminals: Array<Record<string, unknown>> }> } }> };
    summary.hosts[0].summary.projects[0].terminals[0].prompt = {
      id: 'p-1', question: 'Do you want to proceed?', detail: ['npm test'], choices: [{ index: 1, label: 'Yes', title: 'Yes' }, { index: 2, label: 'No', title: 'No' }]
    };
    await show(s, ORCHARD, summary);
    const waits = all('[data-testid="plan-waits"]');
    expect(waits[0].querySelectorAll('[data-testid="prompt-choice"]')).toHaveLength(2);
    expect(waits[1].querySelector('[data-testid="prompt-choice"]')).toBeNull();
    expect([...new Set(world.asked)].filter((t) => !t.startsWith('plan:'))).toEqual(['project:summary']);
  });

  it('lists the same check of two hosts twice, each with its host', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    expect(part('checks').match(/Test, vitest/g)).toHaveLength(2);
    expect(part('checks')).toContain('on cellar');
  });

  it('keeps the earlier panel in its menu, and asks for the detail only while that part is open', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    expect(part('checks')).toContain('Test, vitest');
    const asks = () => world.asked.filter((t) => t === 'project:summary').length;
    const before = asks();
    press(one('[data-testid="project-more"]')!);
    await settle();
    expect(asks()).toBeGreaterThan(before);
    press(one('[data-testid="project-menu"]')!);
    await settle();
    press(one('[data-testid="open-earlier-panel"]')!);
    expect(projectPanel.key).toBe(ORCHARD);
  });

  it('goes with "Read again" once no computer has it any more', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    expect(one('[data-testid="project-not-here"]')).toBeNull();
    world.answer = (type, payload) => (type === 'project:summary' ? summaryFor(summaryOf(scenes.empty()), payload) : answerPlan(scenes.empty(), type, payload));
    press([...host.querySelectorAll<HTMLElement>('button')].find((b) => words(b) === 'Read again')!);
    await settle();
    expect(part('not-here')).toContain('No connected computer has this project now');
  });

  it('says that no connected computer has it, and that a read failed', async () => {
    await show('normal', 'origin:github.com/acme/gone');
    expect(part('not-here')).toContain('No connected computer has this project now');
  });

  it.each((Object.keys(scenes) as SceneName[]).filter((n) => n !== 'empty'))('has no fault a screen reader would meet: %s', async (name) => {
    const s = scenes[name]();
    const key = keyOf(s);
    await show(s, key, summaryOf(s));
    const row = one('[data-testid="plan-piece"]');
    if (row) { press(row); await settle(); }
    press(one('[data-testid="project-more"]')!);
    await settle();
    const r = await axe.run(one('[data-testid="plan-frame"]')!, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'heading-order': { enabled: false } } });
    expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
  });
});
