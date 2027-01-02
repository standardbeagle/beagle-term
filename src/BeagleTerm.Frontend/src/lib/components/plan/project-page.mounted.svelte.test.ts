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
  opened: { pages: [] as unknown[], terminals: [] as string[], refuse: null as string | null, on: null as string | null, place: null as string | null, route: (_hostKey: string): string | null => null }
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
  pressShowTerminal: async (_id: string, show: () => boolean) => { if (opened.refuse) return opened.refuse; show(); return null; },
  shownOn: () => opened.on,
  wouldPlaceOn: () => opened.place
}));
vi.mock('$lib/stores/unplaced.svelte', () => ({ unplacedStore: { start: () => () => {} } }));
vi.mock('$lib/stores/ui-actions-wiring', () => ({ actionRoute: (hostKey: string) => opened.route(hostKey), runAt: vi.fn() }));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import ProjectPage from './ProjectPage.svelte';
import { needs, taskGraph } from './graph-fixtures';
import { withGoals, withoutGoals } from './goal-fixtures';
import { PROJECT_TABS } from '$lib/stores/project-tabs';
import { NOW, ORCHARD, PAPERKITE, TIDEPOOL, answerPlan, host as answered, scenes, summaryFor, summaryOf, type PlanScene, type SceneName } from './plan-fixtures';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { MAY_NOT_ANSWER, planAccess } from '$lib/stores/plan-access.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { taskGraphStore } from '$lib/stores/task-graph.svelte';
import { taskView } from '$lib/stores/task-view.svelte';
import { askNavView } from '$lib/stores/view-nav';
import { notices, parsePost } from '$lib/stores/posts.svelte';
import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
import { runAt } from '$lib/stores/ui-actions-wiring';
import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
import { windowKeyOf } from '$lib/utils/rail-projects';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

const NEW_AGENT = { id: 'new-agent', title: 'New agent here', targets: ['project'], when: 'any', source: 'bundled' };

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = <T extends HTMLElement = HTMLElement>(q: string) => host.querySelector<T>(q);
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };
/** A scene's first project, by the window's key. */
const keyOf = (s: PlanScene) => windowKeyOf(s.overview[0].result!.projects[0].key, s.overview[0].hostKey);
const part = (id: string) => words(one(`[data-testid="project-${id}"]`));

/** A `project:summary` reply, to change before it is shown. */
interface Reply { hosts: Array<{ hostKey: string; error: string | null; summary: { projects: Array<{ terminals: Array<Record<string, unknown>>; counts: Record<string, number> }> } | null }> }

/** Opens a tab of the page. */
async function tab(id: string) { press(one(`[data-tab="${id}"]`)!); await settle(); }
async function settle() { for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(scene: SceneName | PlanScene, key: string, summary: unknown = { hosts: [] }) {
  const s = typeof scene === 'string' ? scenes[scene]() : scene;
  world.answer = (type, payload) => {
    if (type.startsWith('plan:') || type.startsWith('goal:')) return answerPlan(s, type, payload);
    if (type === 'project:summary') return summaryFor(summary, payload);
    if (type === 'action:list') return { daemonInstanceId: 'd', actions: [{ ...NEW_AGENT, applicable: payload.target === 'project' && payload.path === '/home/mira/orchard' }] };
    throw new Error(`Not asked of: ${type}`);
  };
  planView.open('project', { projectKey: key });
  page = mount(ProjectPage, { target: host, props: { now: NOW } });
  await settle();
}

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  host = document.body.appendChild(document.createElement('div'));
  Object.assign(opened, { pages: [], terminals: [], refuse: null, on: null, place: null, route: () => null });
  world.asked = [];
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planView.close();
  notices.closePanel();
  planAccess.reset();
  taskView.reset();
  taskGraphStore.reset();
  projectPlanStore.reset();
  projectGoalsStore.reset();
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
    expect(part('merged')).toContain('took 6 h');
    expect(part('terminals')).toContain('auth Needs you');
    await tab('pieces');
    expect(all('[data-testid="plan-piece"] .title').map(words)).toEqual(['Move sign-in to passkeys', 'Rate limits per customer', 'Load test the new sign-in', 'Faster first sign-in']);
    expect(part('issues')).toContain('Worked on in "Rate limits per customer"');
    expect(part('issues')).toContain('1 more is not listed here.');
    expect(part('tasks')).toContain('Ask the bank for a test account');
    await tab('checks');
    expect(part('runs')).toContain('Unit tests');
    expect(part('pull-requests')).toContain('#41 Rate limits per customer2 checks running: unit tests and browser tests, 7 passed');
    expect(part('checks')).toContain('No runs seen yet.');
    await tab('tasks');
    expect(words(one('[data-testid="project-backlog"]'))).toMatch(/1 running.*Passkey sign-in/);
  });

  it('has its pieces under their goals, by the day, and those without one last', async () => {
    await show(withGoals(), ORCHARD);
    await tab('pieces');
    const titles = (of: Element) => [...of.querySelectorAll('.title')].map(words);
    expect(all('[data-testid="goal-group"]').map((g) => [words(g.querySelector('h3')), titles(g)])).toEqual([
      ['Spring release', ['Load test the new sign-in']], ['Sign-in without passwords', ['Move sign-in to passkeys', 'Rate limits per customer']]]);
    expect(titles(one('[data-testid="goal-none"]')!)).toEqual(['Faster first sign-in']);
    // The other project's piece of that goal is not counted here.
    expect(words(one('[data-testid="goal-head"] p'))).toBe('11 Mar, 0 of 1 piece done');
  });

  it('is one list without a goal in it', async () => {
    await show(withoutGoals(), ORCHARD);
    await tab('pieces');
    expect(all('[data-testid="plan-piece"]')).toHaveLength(4);
    expect(one('[data-testid="goal-none"], [data-testid="goal-group"], [data-testid="piece-under"]')).toBeNull();
  });

  it('is one quiet line where a source is not there', async () => {
    await show('noSources', windowKeyOf(PAPERKITE, 'local'));
    await tab('checks');
    expect(part('pull-requests')).toContain('The GitHub command line tool is not on this host.');
    expect(part('runs')).toContain('No build or test run of this project');
    await tab('pieces');
    expect(part('tasks')).toContain('No task tracker is connected');
    expect(one('[data-tab="tasks"]')).toBeNull();
    expect(host.querySelectorAll('[role="alert"]')).toHaveLength(0);
  });

  it('says "at least" where not everything was counted, and what it could not place', async () => {
    const s = scenes.cutShort();
    for (const w of Object.values(s.work)) { w.github.partial = true; w.tasks.more = true; }
    await show(s, ORCHARD);
    expect(words(one('[aria-labelledby="project-agents"]'))).toContain('At least 12. Nothing for you to do');
    expect(all('[data-testid="plan-caution"]').map(words)).toEqual(['The folder of 1 terminal did not answer, so it is not known which project it is in.']);
    await tab('pieces');
    expect(words(one('[aria-label="Pieces of work"]'))).toMatch(/At least \d+ more are not listed here\./);
    expect(part('issues')).toContain('Issuesat least 3');
    expect(part('tasks')).toContain('At least 3 more are not listed here.');
    await tab('checks');
    expect(part('pull-requests')).toContain('Pull requestsat least 420');
    expect(part('pull-requests')).toContain('#7 Shorter start page2 checks failed, read up to 10 min before the others');
    expect(part('pull-requests')).toMatch(/#8 Say what the search looked at.*read 8 min ago/);
  });

  it('names what is next to finish without a time', async () => {
    await show('cutShort', TIDEPOOL);
    expect(words(host)).toContain('Next to finish: Compress old snapshots, with no basis for a time yet.');
  });

  it('says the same of a piece and its pull request where they stand still', async () => {
    await show('standsStill', TIDEPOOL);
    expect(words(host)).not.toContain('Next to finish: Compress old snapshots');
    await tab('pieces');
    expect(words(one('[aria-label="Pieces of work"]'))).toContain('Merge queue stands still, 3 h');
    await tab('checks');
    expect(part('pull-requests')).toContain('place 2 in the merge queue, which stands still');
  });

  it('keeps what was read while GitHub is held back, and says when it is read again', async () => {
    await show('heldBack', ORCHARD);
    await tab('checks');
    expect(part('pull-requests')).toContain('As read 3 h ago. Read less often for now, so your GitHub login keeps requests for your own use, it is read again from 16:10');
    expect(part('pull-requests')).toContain('#41 Rate limits per customer');
  });

  it('says which first commit is still being read', async () => {
    await show('lateUnread', ORCHARD);
    expect(part('late')).toBe('At least 2 pieces are late.');
    await tab('pieces');
    expect(words(all('[data-testid="plan-piece"]')[2])).toContain('Not read yet');
  });

  it('opens a piece beside it, with how each link is known and which are missing', async () => {
    await show('lateWork', ORCHARD);
    expect(part('late')).toBe('2 pieces are late.');
    await tab('pieces');
    const row = all('[data-testid="plan-piece"]')[1];
    expect(words(row.querySelector('[data-testid="plan-late"]'))).toBe('Late since 11 Mar, by the date of Spring release, holds up Spring release and issue #12');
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
    // The choices are the way to answer: the way to the terminal is the quieter one.
    expect(waits[0].querySelector('.plan-btn.primary')).toBeNull();
    expect([...new Set(world.asked)].filter((t) => !t.startsWith('plan:') && t !== 'goal:list').sort()).toEqual(['project:summary', 'proof:list']);
  });

  it('shows a question it may not answer with its choices to read, one sentence why, and the filled way to the terminal', async () => {
    const s = scenes.normal();
    const waits = s.overview[0].result!.attention.needsYou;
    waits[0] = { ...waits[0], kind: 'permission', surfaceId: null, noticeId: null };
    const summary = summaryOf(s) as Reply;
    summary.hosts[0].summary!.projects[0].terminals[0].prompt = {
      id: 'p-1', question: 'Do you want to proceed?', detail: ['npm test'], choices: [{ index: 1, label: 'Yes', title: 'Yes' }, { index: 2, label: 'No', title: 'No' }]
    };
    planAccess.ofDevice(false, true);
    await show(s, ORCHARD, summary);
    const row = () => all('[data-testid="plan-waits"]')[0];
    const choices = () => [...row().querySelectorAll<HTMLButtonElement>('[data-testid="prompt-choice"]')];
    const read = world.answer!;
    // The scope went after the page had asked: the device gate is the judge.
    world.answer = (type, payload) => {
      if (type !== 'project:answerPrompt') return read(type, payload);
      throw Object.assign(new Error('Not allowed'), { code: 'backend', payload: { code: 'forbidden' } });
    };
    await vi.waitFor(() => { flushSync(); expect(choices()[0]?.disabled).toBe(false); }, { timeout: 5_000 });
    press(choices()[0]);
    await vi.waitFor(() => { flushSync(); expect(choices()).toHaveLength(0); }, { timeout: 5_000 });
    expect(words(row().querySelector('[data-testid="prompt-result"]'))).toBe('Nothing was sent.');
    expect(words(row().querySelector('[data-testid="prompt-may-not"]'))).toBe(MAY_NOT_ANSWER);
    expect(words(row().querySelector('[data-testid="prompt-choices-read"]'))).toContain('Yes');
    expect(words(row())).toContain('npm test');
    expect(row().querySelector('.plan-btn.primary')).not.toBeNull();
  });

  it('keeps what came of a press in sight when the question changed meanwhile', async () => {
    const s = scenes.normal();
    const waits = s.overview[0].result!.attention.needsYou;
    waits[0] = { ...waits[0], kind: 'permission', surfaceId: null, noticeId: null };
    const summary = summaryOf(s) as Reply;
    const terminal = summary.hosts[0].summary!.projects[0].terminals[0];
    const asks = (id: string, question: string) => ({ id, question, detail: [], choices: [{ index: 1, label: 'Yes', title: 'Yes' }, { index: 2, label: 'No', title: 'No' }] });
    terminal.prompt = asks('p-1', 'Run the tests?');
    await show(s, ORCHARD, summary);
    const read = world.answer!;
    world.answer = (type, payload) => {
      if (type !== 'project:answerPrompt') return read(type, payload);
      terminal.prompt = asks('p-2', 'Delete the index?');
      waits[0] = { ...waits[0], title: 'Delete the index?', since: NOW };
      throw Object.assign(new Error('Nothing was sent. The question changed.'), { code: 'backend' });
    };
    const choice = () => all('[data-testid="plan-waits"]')[0].querySelector<HTMLButtonElement>('[data-testid="prompt-choice"]')!;
    await vi.waitFor(() => { flushSync(); expect(choice().disabled).toBe(false); }, { timeout: 5_000 });
    press(choice());
    const row = all('[data-testid="plan-waits"]')[0];
    await vi.waitFor(() => { flushSync(); expect(words(row.querySelector('.t'))).toBe('Delete the index?'); }, { timeout: 5_000 });
    expect(row.isConnected).toBe(true);
    expect(words(row.querySelector('[data-testid="prompt-result"]'))).toBe('Nothing was sent. The question changed.');
  });

  it('shows the question that its buttons answer, also while the list still tells of the one before', async () => {
    const s = scenes.normal();
    const waits = s.overview[0].result!.attention.needsYou;
    waits[0] = { ...waits[0], kind: 'permission', surfaceId: null, noticeId: null, title: 'Run the tests?' };
    const summary = summaryOf(s) as Reply;
    const question = `Delete the index? ${'It is large. '.repeat(40)}And it cannot be undone.`;
    summary.hosts[0].summary!.projects[0].terminals[0].prompt = {
      id: 'p-2', question, detail: [], choices: [{ index: 1, label: 'Yes', title: 'Yes' }, { index: 2, label: 'No', title: 'No' }]
    };
    await show(s, ORCHARD, summary);
    const row = all('[data-testid="plan-waits"]')[0];
    expect(row.querySelectorAll('[data-testid="prompt-choice"]')).toHaveLength(2);
    expect(words(row.querySelector('.t'))).toBe(question);
    expect(row.querySelector('.t')!.classList.contains('whole')).toBe(true);
    expect(words(row)).not.toContain('Run the tests?');
    // Nor does the line at the top, which names the first thing that waits.
    expect(words(host)).not.toContain('Run the tests?');
  });

  it('shows what a terminal asks where the overview does not have the project', async () => {
    const summary = summaryOf(scenes.normal()) as Reply;
    const [asking] = summary.hosts[0].summary!.projects[0].terminals;
    Object.assign(asking, { state: 'needs-input', stateSinceMs: NOW - 180_000, prompt: {
      id: 'p-1', question: 'Do you want to proceed?', detail: ['npm test'], choices: [{ index: 1, label: 'Yes', title: 'Yes' }, { index: 2, label: 'No', title: 'No' }]
    } });
    const s = scenes.empty();
    s.overview[0].result!.attention.needsYou = [{ ...scenes.normal().overview[0].result!.attention.needsYou[0], kind: 'question', title: 'Keep it?', key: ORCHARD, surfaceId: null, noticeId: null, owner: null, itemId: 'e1' }];
    await show(s, ORCHARD, summary);
    // What a plan asks is known to the overview only.
    expect(all('[data-testid="plan-waits"] .t').map(words)).toEqual(['Keep it?', 'Do you want to proceed?']);
    const row = all('[data-testid="plan-waits"]').find((r) => r.dataset.processId === asking.processId)!;
    expect(words(row.querySelector('.t'))).toBe('Do you want to proceed?');
    expect(words(row)).toContain('waiting 3 min');
    expect(row.querySelectorAll('[data-testid="prompt-choice"]')).toHaveLength(2);
    expect(part('next')).not.toContain('Nothing waits');
  });

  it('says among its sources when the terminals and checks were read, and that they are old once a read fails', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    const source = () => all('.sources li').find((li) => words(li).includes('Terminals and checks'))!;
    expect(words(source())).toContain('read just now');
    const read = world.answer!;
    world.answer = (type, payload) => {
      if (type === 'project:summary') throw Object.assign(new Error('The computer did not answer in time.'), { code: 'timeout' });
      return read(type, payload);
    };
    await projectSummaryStore.refresh();
    await settle();
    expect(source().dataset.state).toBe('old');
    expect(words(source())).toContain('The computer did not answer in time, last read just now');
  });

  it('lists the same check of two hosts twice, each with its host', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    await tab('checks');
    expect(part('checks').match(/Test, vitest/g)).toHaveLength(2);
    expect(part('checks')).toContain('on cellar');
  });

  it('asks for the detail only while a tab shows it, and its menu has no other view of the project', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    const asks = () => world.asked.filter((t) => t === 'project:summary').length;
    const before = asks();
    await tab('time');
    expect(asks()).toBeGreaterThan(before);
    press(one('[data-testid="project-menu"]')!);
    await settle();
    const items = [...document.querySelectorAll('[role="menuitem"]')].map(words);
    expect(items).toEqual(['Open the repository in your browser']);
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
    expect(part('host-faults')).toBe('');
  });

  it('names each host that did not answer, once, also where the overview was read', async () => {
    const s = scenes.normal();
    const summary = summaryOf(s) as Reply;
    summary.hosts[1] = { ...summary.hosts[1], error: 'The connection was lost.', summary: null };
    await show(s, 'origin:github.com/acme/gone', summary);
    expect(part('not-here')).toContain('No computer that answered has this project now');
    expect(part('host-faults')).toBe('cellar: The connection was lost.');
    const asks = world.asked.length;
    press([...host.querySelectorAll<HTMLElement>('[data-testid="project-not-here"] button')].find((b) => words(b) === 'Read again')!);
    await settle();
    expect(world.asked.slice(asks)).toContain('project:summary');
  });

  it('says how long each agent worked and waited, when it asked last, and how many do what', async () => {
    const s = scenes.normal();
    const summary = summaryOf(s) as Reply;
    const p = summary.hosts[0].summary!.projects[0];
    Object.assign(p.terminals[0], { lastNeedsInputAtMs: NOW - 12 * 60_000 });
    Object.assign(p.terminals[1], { workingMs: 0, needsInputMs: 0, idleMs: 0 });
    Object.assign(p.counts, { agentsWorking: 2, agentsUnknown: 1 });
    await show(s, ORCHARD, summary);
    const times = all('[data-testid="agent-times"]').map(words);
    expect(times).toContain('Worked 40 min, waited for you 5 min, last asked 12 min ago');
    expect(times).toContain('Its times are not measured yet');
    expect(part('terminals')).toContain('Agents: 2 working, 1 in a state that is not known');
  });

  it('says that the times are not known where only the pieces name the terminals', async () => {
    await show('normal', ORCHARD);
    expect(part('terminals')).toContain('How many work, and for how long, is not known now.');
    expect(all('[data-testid="agent-times"]')).toEqual([]);
    expect(one('[data-testid="project-counts"]')).toBeNull();
  });

  it('counts notices, checks and operations, leaves out what is 0, and leads to the lists there are', async () => {
    const s = scenes.normal();
    const summary = summaryOf(s) as Reply;
    Object.assign(summary.hosts[0].summary!.projects[0].counts, { unreadNotices: 2, checksRunning: 1, operationsFailed: 1, operationsWithFindings: 3 });
    await show(s, ORCHARD, summary);
    expect(all('[data-testid="project-counts"] li').map(words)).toEqual(['2 unread notices', '1 check running', '1 operation failed', '3 operations with findings']);
    const ways = all('[data-testid="project-counts"] button');
    expect(ways.map(words)).toEqual(['2 unread notices', '1 check running']);
    press(ways[0]);
    expect(notices.panel?.windowKey).toBe(ORCHARD);
    press(ways[1]);
    await settle();
    expect(document.activeElement).toBe(one('[data-testid="project-checks"]'));
  });

  it('names the computers it is on, and the one whose counts are missing', async () => {
    const s = scenes.normal();
    const summary = summaryOf(s) as Reply;
    summary.hosts[1] = { ...summary.hosts[1], error: 'The connection was lost.', summary: null };
    await show(s, ORCHARD, summary);
    expect(part('hosts')).toMatch(/^On .+ and cellar$/);
    expect(part('not-counted')).toBe('The agents, notices and checks of cellar are not known now: The connection was lost.');
  });

  it('says beside a question which program asks, on what branch, in which folder, and where it opens', async () => {
    const s = scenes.normal();
    const o = s.overview[0].result!;
    o.attention.needsYou[0] = { ...o.attention.needsYou[0], kind: 'permission', surfaceId: null, noticeId: null };
    const summary = summaryOf(s) as Reply;
    Object.assign(summary.hosts[0].summary!.projects[0].terminals[0], { agent: 'claude', branch: 'feat/passkeys', root: '/home/mira/orchard' });
    opened.place = 'Desktop 2';
    await show(s, ORCHARD, summary);
    const row = all('[data-testid="plan-waits"]')[0];
    const says = (id: string) => words(row.querySelector(`[data-testid="${id}"]`));
    expect(says('asked-by')).toBe('claude, on branch feat/passkeys');
    expect(says('asked-in')).toBe('Working in /home/mira/orchard');
    expect(says('asked-where')).toBe('Opens on Desktop 2.');
  });

  it("offers the project's actions at its root on each host that has one, and runs one there", async () => {
    uiActionsStore.reset();
    const s = scenes.normal();
    const summary = summaryOf(s) as Reply;
    const { hostKey } = summary.hosts[0];
    const tree = (root: string, isLinkedWorktree: boolean) => ({ root, branch: 'main', isLinkedWorktree, agents: 1, terminals: 1, lastCommit: null });
    // Only a host whose main tree is known has a root; a linked worktree alone is none.
    summary.hosts.forEach((h, i) => {
      for (const p of h.summary!.projects) Object.assign(p, { features: [tree('/home/mira/orchard-wt', true), ...(i === 0 ? [tree('/home/mira/orchard', false)] : [])] });
    });
    opened.route = (key) => `host:${key}`;
    for (const h of summary.hosts) uiActionsStore.changed({ sessionManagerId: `host:${h.hostKey}`, daemonInstanceId: `d ${h.hostKey}`, actions: [NEW_AGENT] });
    await show(s, ORCHARD, summary);
    await tab('folders');
    const buttons = all('.places [data-testid="ui-action-button"]');
    expect(buttons.map(words)).toEqual(['New agent here']);
    press(buttons[0]);
    expect(runAt).toHaveBeenCalledWith({ sessionManagerId: `host:${hostKey}`, target: 'project', path: '/home/mira/orchard' }, expect.objectContaining({ id: 'new-agent' }));
    uiActionsStore.reset();
  });

  it('lists the answers nobody has taken yet, in the window', async () => {
    const s = scenes.normal();
    const post = parsePost({ id: 'n-1', projectKey: s.overview[0].result!.projects[0].key, title: 'Ship it?', kind: 'action', from: { processId: 'p-1', name: 'neon' },
      answer: { actionId: 'answer', choices: [], text: 'yes', via: 'event', at: new Date(NOW).toISOString() }, untaken: true }, s.overview[0].hostKey, 'sm-1')!;
    const forProject = vi.spyOn(notices, 'forProject').mockImplementation((key) => (key === keyOf(s) ? [post] : []));
    await show(s, ORCHARD);
    expect(all('[data-testid="untaken-answer"]').map((e) => words(e.querySelector('b')))).toEqual(['Ship it?']);
    forProject.mockRestore();
  });

  it('opens on what goes on now each time, and says on a tab what waits or failed there', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    const tabs = () => all('[role="tab"]').map((t) => [words(t), t.getAttribute('aria-selected')]);
    expect(tabs()[0]).toEqual([expect.stringMatching(/^Now ?1 needs you/), 'true']);
    expect(words(one('[data-tab="checks"]'))).toMatch(/2 failed$/);
    await tab('checks');
    await unmount(page!);
    page = mount(ProjectPage, { target: host, props: { now: NOW } });
    await settle();
    expect(one('[role="tab"][aria-selected="true"]')!.dataset.tab).toBe('now');
  });

  it("leads to another project's task on that project's page, and to all tasks with the keyboard", async () => {
    const s = scenes.normal();
    const graph = taskGraph();
    graph.waits.push(needs('b-sync', 'b-prices'));
    s.graph = [answered(graph)];
    taskView.look = 'list';
    await show(s, ORCHARD, summaryOf(s));
    press(all('button.all')[0]);
    await settle();
    expect((document.activeElement as HTMLElement).id).toBe('project-tab-tasks');
    press(one('[data-task="b-sync"]')!);
    expect([planView.projectKey, planView.pieceId]).toEqual([windowKeyOf(graph.tasks.find((t) => t.id === 'b-sync')!.project, s.overview[0].hostKey), 'b-sync']);
  });

  it('moves between tabs with the arrow keys, and each names what it shows', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    const key = async (k: string) => { document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true })); await settle(); };
    const open = () => one('[role="tab"][aria-selected="true"]')!;
    open().focus();
    const seen: string[] = [];
    do { seen.push(open().dataset.tab!); await key('ArrowRight'); expect(document.activeElement).toBe(open()); } while (open().dataset.tab !== 'now' && seen.length < 20);
    expect(seen).toEqual(['now', 'tasks', 'pieces', 'checks', 'folders', 'time', 'prompts']);
    await key('End');
    expect(open().dataset.tab).toBe('prompts');
    const panel = one('[role="tabpanel"]')!;
    expect([panel.id, panel.getAttribute('aria-labelledby')]).toEqual([open().getAttribute('aria-controls'), open().id]);
    await key('Home');
    expect(open().dataset.tab).toBe('now');
    expect(all('[role="tab"][tabindex="0"]')).toHaveLength(1);
  });

  it.each(PROJECT_TABS.flatMap((t) => t.sections.map((section) => [section, t.id])))('a link to %s opens the tab %s', async (section, id) => {
    const s = scenes.tasks();
    planView.open('project', { projectKey: ORCHARD, section });
    world.answer = (type, payload) => (type.startsWith('plan:') || type.startsWith('goal:') ? answerPlan(s, type, payload) : summaryFor(summaryOf(s), payload));
    page = mount(ProjectPage, { target: host, props: { now: NOW } });
    await settle();
    expect(one('[role="tab"][aria-selected="true"]')!.dataset.tab).toBe(id);
    const there = one(`[data-plan-section="${section}"]`);
    if (there) expect(document.activeElement).toBe(there);
  });

  it('steps through its sections, on into the next tab', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    const at = () => (document.activeElement as HTMLElement).dataset.planSection;
    const step = (command: string) => askNavView('project', command);
    await step('nextSection');
    expect(at()).toBe('project-needs');
    expect(await step('prevSection')).toBe('This is the first section');
    const seen = [at()];
    while ((await step('nextSection')) === undefined) seen.push(at());
    expect(seen).toEqual(expect.arrayContaining(['project-terminals', 'project-backlog', 'project-work', 'project-pull-requests', 'more-time', 'more-prompts']));
    expect(seen.at(-1)).toBe('more-prompts');
    expect(at()).toBe('more-prompts');
    await step('prevSection');
    expect(at()).not.toBe('more-prompts');
  });

  it('goes to the next project and keeps the section, and stops at the ends of the list', async () => {
    const s = scenes.normal();
    await show(s, ORCHARD, summaryOf(s));
    const keys = projectSummaryStore.projects.map((p) => p.key);
    const from = keys.indexOf(ORCHARD);
    await tab('checks');
    const step = from < keys.length - 1 ? 1 : -1;
    one('[data-testid="project-checks"]')!.focus();
    await askNavView('project', step === 1 ? 'nextProject' : 'prevProject');
    expect(planView.projectKey).toBe(keys[from + step]);
    await unmount(page!);
    page = mount(ProjectPage, { target: host, props: { now: NOW } });
    await settle();
    expect(document.activeElement).toBe(one('[data-testid="project-checks"]'));
    planView.open('project', { projectKey: keys.at(-1)! });
    await unmount(page!);
    page = mount(ProjectPage, { target: host, props: { now: NOW } });
    await settle();
    expect(await askNavView('project', 'nextProject')).toBe('This is the last project');
  });

  it('goes to the terminal of the row the keyboard is on, else to the one that waits', async () => {
    await show('normal', ORCHARD, summaryOf(scenes.normal()));
    const rows = all('[data-testid="project-terminals"] [data-process-id]');
    rows[1].focus();
    opened.refuse = 'It has just ended.';
    expect(await askNavView('project', 'terminal')).toBe('It has just ended.');
    opened.refuse = null;
    await askNavView('project', 'terminal');
    expect(opened.terminals[0]).toBe(rows[1].dataset.processId);
    opened.terminals = [];
    planView.open('project', { projectKey: ORCHARD });
    one('.title')!.focus();
    await askNavView('project', 'terminal');
    expect(opened.terminals[0]).toBe(rows[0].dataset.processId);
  });

  it.each((Object.keys(scenes) as SceneName[]).filter((n) => n !== 'empty'))('has no fault a screen reader would meet: %s', async (name) => {
    const s = scenes[name]();
    const key = keyOf(s);
    await show(s, key, summaryOf(s));
    for (const { id } of PROJECT_TABS) {
    if (!one(`[data-tab="${id}"]`)) continue;
    await tab(id);
    const row = one('[data-testid="plan-piece"]');
    if (row) { press(row); await settle(); }
    const r = await axe.run(one('[data-testid="plan-frame"]')!, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'heading-order': { enabled: false } } });
    expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`), id).toEqual([]);
    }
  });
});
