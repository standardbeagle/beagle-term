// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/** The backlog's lists, its Add work form and its trackers over the REAL stores: each control sends the right `backlog:*` request. */

// Force Svelte's client build (the server build's flushSync and reactivity notify nobody).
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

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

const { openTerminalOf, openPlanQuestion } = vi.hoisted(() => ({
  openTerminalOf: vi.fn(async (_id: string): Promise<string | null> => null),
  openPlanQuestion: vi.fn(async (_hostKey: string, _itemId: string): Promise<string | null> => null)
}));
vi.mock('$lib/stores/plan-open', async (orig) => ({ ...(await orig<typeof import('$lib/stores/plan-open')>()), openTerminalOf, openPlanQuestion }));

import axe from 'axe-core';
import { mount, unmount, tick, flushSync } from 'svelte';
import AddWork from './AddWork.svelte';
import AttentionList from './AttentionList.svelte';
import NextDays from './NextDays.svelte';
import ProjectPage from './ProjectPage.svelte';
import WorkSources from './WorkSources.svelte';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { addWork } from '$lib/stores/add-work.svelte';
import { backlogStore } from '$lib/stores/backlog.svelte';
import { planAccess } from '$lib/stores/plan-access.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { projectRegistry } from '$lib/stores/project-registry.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { workActs } from '$lib/stores/work-acts.svelte';
import { askNavView } from '$lib/stores/view-nav';
import { waiting } from './plan-fixtures';

const APP = 'origin:github.com/acme/app';
const WEB = 'origin:github.com/acme/web';
const NOW = Date.UTC(2026, 11, 8, 12);

let host: HTMLElement;
const mounted: Record<string, unknown>[] = [];
let confirmStub: ReturnType<typeof vi.fn>;

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}
async function settle() {
  for (let i = 0; i < 3; i++) { flushSync(); await tick(); await Promise.resolve(); }
}
const sent = (type: string) => mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
/** Answers the latest `type` request the way the relay does. */
async function answer(type: string, value: Record<string, unknown>) {
  const req = sent(type).at(-1);
  expect(req, `no ${type} was sent`).toBeDefined();
  emit(`${type}:result`, { correlationId: req!.correlationId, ...value });
  await settle();
}
const wire = (id: string, over: Record<string, unknown> = {}) => ({
  id, project: APP, projectName: 'app', agent: 'claude', prompt: `prompt ${id}`, title: `Task ${id}`,
  priority: 'normal', rank: 1024, state: 'queued', attempts: 0, createdAt: '2026-12-08T10:00:00Z', ...over
});
const PLAN = { summary: 'One line per request', touches: ['src/logging/'], commit: 'abc', checkedAt: NOW, needs: { cores: 4, memMb: 8192 }, questions: [] };
const ready = (id: string, over: Record<string, unknown> = {}) => wire(id, { state: 'ready', planning: { revision: 3, plan: PLAN }, ...over });
const entered = (id: string, code: string, text: string, over: Record<string, unknown> = {}, item: Record<string, unknown> = {}) =>
  wire(id, { state: 'entered', planning: { revision: 2, why: { code, text }, ...over }, ...item });

async function seed(items: unknown[], over: Record<string, unknown> = {}) {
  const listed = backlogStore.refresh('sm1');
  await settle();
  await answer('backlog:list', {
    items, paused: { global: false, projects: [] }, maxRunning: 3, running: 1, capacity: { provider: 'local', state: 'ok', text: '6 cores free' },
    daemonInstanceId: 'i1', persistent: true, ...over
  });
  await listed;
  await settle();
}
async function render() {
  planView.open('days');
  mounted.push(mount(NextDays, { target: host, props: { now: NOW } }) as Record<string, unknown>);
  await settle();
}
const one = <T extends HTMLElement = HTMLElement>(id: string, within: ParentNode = document) => within.querySelector<T>(`[data-testid="${id}"]`);
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const ids = (part: string) => [...(one(`work-${part}`)?.querySelectorAll<HTMLElement>('[data-item]') ?? [])].map((r) => r.dataset.item);
function row(id: string): HTMLElement {
  const r = host.querySelector<HTMLElement>(`[data-testid="work-row"][data-item="${id}"]`);
  expect(r, `row ${id}`).not.toBeNull();
  return r!;
}
const titleOf = (id: string) => row(id).querySelector<HTMLElement>('[data-work-key]')!;
async function click(el: Element | null | undefined) {
  expect(el).toBeTruthy();
  (el as HTMLElement).focus();
  (el as HTMLElement).click();
  await settle();
}
async function type(el: HTMLInputElement | HTMLTextAreaElement, text: string) {
  el.value = text;
  el.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}
async function choose(el: HTMLSelectElement, value: string) {
  [...el.options].forEach((o) => { o.selected = o.value === value; });
  el.dispatchEvent(new Event('change', { bubbles: true }));
  await settle();
}

beforeEach(() => {
  mockSend.mockReset();
  openTerminalOf.mockClear();
  openPlanQuestion.mockClear();
  backlogStore.reset();
  projectRegistry.reset();
  host = document.body.appendChild(document.createElement('div'));
  sessionManagerStore.adoptSessionManager({
    id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected'
  } as never);
  projectRegistry.changed({ sessionManagerId: 'sm1', project: { key: APP, name: 'Acme App', kind: 'git', checkouts: [] } });
  projectRegistry.changed({ sessionManagerId: 'sm1', project: { key: WEB, name: 'Acme Web', kind: 'git', checkouts: [] } });
  confirmStub = vi.fn(() => true);
  vi.stubGlobal('confirm', confirmStub);
});

afterEach(async () => {
  for (const m of mounted.splice(0)) await unmount(m);
  addWork.close();
  addWork.prompt = '';
  addWork.files.clear();
  workActs.reset();
  planView.close();
  planAccess.reset();
  projectPlanStore.reset();
  host.remove();
  sessionManagerStore.cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

/** A second host with the same project. */
async function secondHost(id = 'sm2', key = 'me@box:22', over: Record<string, unknown> = {}) {
  sessionManagerStore.adoptSessionManager({
    id, connectionKind: 'ssh', connectionKey: key, connectionUri: `workspace://${key}`, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected'
  } as never);
  projectRegistry.changed({ sessionManagerId: id, project: { key: APP, name: 'Acme App', kind: 'git', checkouts: [] } });
  const listed = backlogStore.refresh(id);
  await settle();
  await answer('backlog:list', { items: [], paused: { global: false, projects: [] }, maxRunning: 2, running: 0, capacity: { provider: 'local', state: 'ok', text: '' }, daemonInstanceId: 'i2', persistent: true, ...over });
  await listed;
  await settle();
}
const fitOf = (hostKey: string, text: string, refusal: string | null = null) => ({ hostKey, label: hostKey, kind: 'ssh', error: null, unsupported: false, result: { refusal, hasPlace: refusal === null, load: 0.1, text } });

describe('the backlog on Next days', () => {
  it('says so when there is nothing in it', async () => {
    await seed([]);
    await render();
    expect(words(one('work-empty'))).toContain('The backlog is empty');
  });

  it('lists what runs, what is ready, what is entered with the reason, and keeps what ended behind a link', async () => {
    await seed([
      wire('run', { state: 'running', activity: 'working', processId: 'p9' }),
      ready('r2', { rank: 2 }), ready('r1', { rank: 1 }),
      entered('e1', 'overlaps', 'Changes src/logging/ as "Task r1" does'),
      wire('bad', { project: WEB, projectName: 'web', state: 'failed', reason: 'No such folder', attempts: 2 }),
      wire('done', { state: 'finished', exitCode: 0 })
    ]);
    await render();
    expect([ids('running'), ids('ready'), ids('entered')]).toEqual([['run'], ['r1', 'r2'], ['e1']]);
    expect(words(one('work-hosts'))).toContain('1 of 3 agents running, 6 cores free');
    expect(words(row('r1'))).toContain('Claude, 4 cores, 8 GB. Plan fits main as of');
    expect(words(row('e1'))).toContain('Changes src/logging/ as "Task r1" does');
    expect(one('work-failed')).toBeNull();
    await click(one('work-show-failed'));
    expect(words(row('bad'))).toContain('No such folder');
    await click(titleOf('bad'));
    expect(words(one('work-detail'))).toContain('Started2 times');
  });

  it('starts a ready item on the plan that was seen, and shows why the host would not', async () => {
    await seed([ready('r1')]);
    await render();
    await click(one('work-start', row('r1')));
    expect(sent('backlog:start').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'r1', revision: 3 });
    expect(one<HTMLButtonElement>('work-start', row('r1'))!.disabled).toBe(true);
    emit('backlog:start:error', { correlationId: sent('backlog:start').at(-1)!.correlationId, error: 'Its plan has changed since you read it' });
    await settle();
    expect(words(one('work-refused'))).toBe('Couldn\'t start "Task r1" on this PC: Its plan has changed since you read it.×');
    expect(one<HTMLButtonElement>('work-start', row('r1'))!.disabled).toBe(false);
  });

  it('opens a plan\'s question where every question is answered, from the row and from the detail, and says why it cannot', async () => {
    await seed([entered('e1', 'question', 'The plan has a question for you', { plan: { ...PLAN, questions: ['Keep the old form?'] }, asks: true })]);
    await render();
    expect(words(row('e1'))).toContain('Question for you: Keep the old form?');
    await click(one('work-answer', row('e1')));
    expect(openPlanQuestion.mock.calls).toEqual([['local', 'e1']]);
    await click(titleOf('e1'));
    const asked = one('work-question')!;
    expect(words(asked)).toContain('Keep the old form?');
    expect(asked.querySelector('textarea, input, form')).toBeNull();
    openPlanQuestion.mockResolvedValueOnce('Its question has not come through.');
    await click(asked.querySelector('button'));
    expect(openPlanQuestion).toHaveBeenCalledTimes(2);
    expect(words(one('work-detail'))).toContain('Its question has not come through.');
  });

  it('asks nothing more once its host has the answer and the new plan is still to come', async () => {
    await seed([entered('e1', 'question', 'You answered; it waits for a new plan', {
      plan: { ...PLAN, questions: ['Keep it?'] }, asks: false, answered: true, answers: [{ question: 'Keep it?', answer: 'Yes' }]
    })]);
    await render();
    expect(one('work-answer', row('e1'))).toBeFalsy();
    await click(one('work-see-plan', row('e1')));
    expect(one('work-answer-form')).toBeFalsy();
    expect(words(one('work-detail'))).toContain('You answered; it waits for a new plan');
  });

  it('says why no new plan came after an answer, and plans again without another one', async () => {
    const plan = { ...PLAN, questions: ['Keep it?'] };
    await seed([entered('asks', 'question', 'x', { plan, asks: true }),
      entered('failed', 'question', 'x', { plan, problem: 'The plan could not be written', asks: false, answered: true, answers: [{ question: 'Keep it?', answer: 'Yes' }] })],
    { plans: { onItsOwn: true, writer: true } });
    await render();
    const again = () => [...one('work-detail')!.querySelectorAll<HTMLButtonElement>('.acts button')].find((b) => words(b) === 'Plan again');
    await click(titleOf('asks'));
    expect(again()).toBeUndefined();
    await click(titleOf('failed'));
    expect(one('work-question')).toBeNull();
    expect(words(one('work-detail'))).toContain('You answered. The last try at a new plan gave none: The plan could not be written');
    await click(again()!);
    expect(sent('backlog:planNow').at(-1)).toMatchObject({ id: 'failed' });
  });

  it('opens the item of an older host\'s question from "Needs you", on its project or on the page that lists it already', async () => {
    await seed([entered('e1', 'question', 'The plan has a question for you', { plan: { ...PLAN, questions: ['Keep it?'] } })]);
    const ask = { ...waiting('question', 'Keep it?', { itemId: 'e1', project: 'app', key: APP }), projectKey: APP, hostKey: 'local', hostLabel: 'this PC' };
    planView.open('overview');
    mounted.push(mount(AttentionList, { target: host, props: { items: [ask, { ...ask, itemId: 'gone' }], now: NOW, forUser: true } }) as Record<string, unknown>);
    await settle();
    const [here, gone] = host.querySelectorAll<HTMLElement>('[data-testid="plan-waits"]');
    await click(gone.querySelector('button'));
    expect([words(gone.querySelector('[role="alert"]')), planView.page]).toEqual(['It is not in the backlog any more.', 'overview']);
    await click(here.querySelector('button'));
    expect([planView.page, planView.projectKey, planView.pieceId]).toEqual(['project', APP, 'e1']);

    await render();
    await click(here.querySelector('button'));
    expect([planView.page, planView.pieceId]).toEqual(['days', 'e1']);
    expect(one('work-question')).not.toBeNull();
  });

  it('asks for a plan now, and lets an item that was put back go on', async () => {
    await seed([entered('none', 'no-plan', 'No plan yet'), entered('held', 'held', 'You put it back')], { plans: { onItsOwn: true, writer: true } });
    await render();
    await click(one('work-plan', row('none')));
    expect(sent('backlog:planNow').at(-1)).toMatchObject({ id: 'none' });
    await click(one('work-go-on', row('held')));
    expect(sent('backlog:hold').at(-1)).toMatchObject({ id: 'held', held: false });
  });

  it('opens a running item\'s terminal, says what it asks, and says it when no terminal could be shown', async () => {
    const why = { level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'Trust this folder?', ageStyle: 'headline', ageFrom: NOW };
    await seed([wire('run', { state: 'running', activity: 'needs-input', processId: 'p9', why })]);
    await render();
    expect(words(row('run'))).toContain('Asks you: Trust this folder?');
    await click(one('work-terminal', row('run')));
    expect(openTerminalOf).toHaveBeenCalledWith('p9');
    expect(one('work-refused')).toBeNull();
    openTerminalOf.mockResolvedValueOnce('It is on no desktop.');
    await click(one('work-terminal', row('run')));
    expect(words(one('work-refused'))).toContain('It is on no desktop.');
  });

  it('says calmly that a terminal is opening, takes a second press for the same one, and offers none for a start that failed', async () => {
    await seed([wire('run', { state: 'running', activity: 'working', processId: 'p9' }), wire('bad', { state: 'failed', processId: 'p8' })]);
    await render();
    await click(titleOf('run'));
    openTerminalOf.mockClear();
    let done!: (why: string | null) => void;
    openTerminalOf.mockReturnValueOnce(new Promise((r) => { done = r; }));
    const button = one<HTMLButtonElement>('work-detail-terminal')!;
    await click(button);
    expect(words(button)).toBe('Opening…');
    expect(button.disabled).toBe(true);
    await click(one('work-terminal', row('run')));
    expect(openTerminalOf).toHaveBeenCalledTimes(1);
    expect(one('work-refused')).toBeNull();
    done('It is on no desktop.');
    await settle();
    expect(words(button)).toBe('Terminal');
    expect(words(one('work-refused'))).toContain('It is on no desktop.');

    await click(one('work-show-failed'));
    await click(titleOf('bad'));
    expect(one('work-detail')!.dataset.item).toBe('bad');
    expect(one('work-detail-terminal')).toBeNull();
  });

  it('pauses and resumes the whole host', async () => {
    await seed([wire('a')]);
    await render();
    await click(one('work-pause-host'));
    expect(sent('backlog:pause').at(-1)!.project).toBeUndefined();
    await answer('backlog:pause', { paused: { global: true, projects: [] } });
    expect(words(one('work-hosts'))).toContain('paused, so nothing new starts');
    await click(one('work-pause-host'));
    expect(sent('backlog:resume').at(-1)).toMatchObject({ sessionManagerId: 'sm1' });
  });

  it('shows no number as the limit where none is set, and takes one', async () => {
    await seed([wire('a')], { limitSet: false, maxRunning: 16 });
    await render();
    const field = one<HTMLInputElement>('work-limit-host')!;
    expect([field.value, field.placeholder]).toEqual(['', 'auto']);
    expect(words(one('work-hosts'))).toContain('1 agent running');
    field.value = '16';
    field.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(sent('backlog:limit').at(-1)).toMatchObject({ most: 16 });
    await answer('backlog:limit', { maxRunning: 16 });
    expect(words(one('work-hosts'))).toContain('1 of 16 agents running');
  });

  it('sets how many agents a host runs at once, and shows what counts when it is refused', async () => {
    await seed([wire('a')], { settingsProblem: "backlog.kdl can't be used" });
    await render();
    expect(words(one('work-settings-problem'))).toContain("backlog.kdl can't be used");
    const field = one<HTMLInputElement>('work-limit-host')!;
    const set = async (value: string) => {
      field.value = value;
      field.dispatchEvent(new Event('change', { bubbles: true }));
      await settle();
    };
    await set('5');
    expect(sent('backlog:limit').at(-1)).toMatchObject({ sessionManagerId: 'sm1', most: 5 });
    await answer('backlog:limit', { maxRunning: 5 });
    expect(words(one('work-hosts'))).toContain('1 of 5 agents running');
    await set('0');
    expect(sent('backlog:limit')).toHaveLength(1);
    expect(field.value).toBe('5');
  });

  it('offers to finish the work of an agent that has stopped, with a plan or without, and not of one at work', async () => {
    const open = (id: string, maySettle: boolean, plan: unknown) =>
      wire(id, { state: 'running', processId: `p-${id}`, planning: { revision: 1, plan, landing: null, maySettle } });
    await seed([open('works', false, PLAN), open('stopped', true, PLAN), open('unplanned', true, null)]);
    await render();
    const offered = () => one('work-detail')!.textContent!.includes('It is on main');
    await click(titleOf('works'));
    expect(offered()).toBe(false);
    await click(titleOf('stopped'));
    expect(offered()).toBe(true);
    await click(titleOf('unplanned'));
    expect(offered()).toBe(true);
  });

  it('says that an item ended without closing, and lets the user say how it ended', async () => {
    await seed([wire('silent', { state: 'running', processId: 'p-silent', unclosed: 'ended without closing: its agent did not answer 2 reminders' })]);
    await render();
    await click(titleOf('silent'));
    expect(words(one('work-unclosed'))).toBe('Ended without closing: its agent did not answer 2 reminders.');
    expect(one('work-solved')).not.toBeNull();
    expect(one('work-not-solved')).not.toBeNull();
  });

  it('says of an item that changes nothing that it holds nobody\'s files, and offers only that it is not solved', async () => {
    const report = (id: string, over: object, changesNoFile = true, maySettle = true) => wire(id, { state: 'running', processId: `p-${id}`, ...over,
      planning: { revision: 1, plan: { ...PLAN, touches: [], changesNothing: true }, landing: null, maySettle, changesNoFile } });
    await seed([report('rests', {}), report('wrote', {}, false), report('said', { unsolved: true }, true, false)]);
    await render();
    const text = () => words(one('work-detail'));
    await click(titleOf('rests'));
    expect(text()).toContain("Its agent has stopped. Its plan changes nothing in the repository, so it holds nobody's files.");
    expect(text()).toContain('Not solved');
    expect(text()).not.toContain('on main');
    await click(titleOf('wrote'));
    expect(text()).toContain('nothing that changes many of the same files can start');
    expect(text()).toContain('It is on main');
    await click(titleOf('said'));
    expect(words(one('work-unsolved'))).toBe('It ends without solving its task, as was said.');
  });

  it('keeps what its agent said last readable once its terminal has closed itself', async () => {
    await seed([wire('shut', { state: 'finished', close: { step: 'closed', text: 'closed by itself' }, lastMessage: 'Merged as #7.', planning: { revision: 1, plan: PLAN, landing: 'waiting' } })]);
    await render();
    await click(one('work-show-finished'));
    await click(titleOf('shut'));
    expect(words(one('work-last-message'))).toBe('Merged as #7.');
  });

  it('reopens one that closed itself, from its row and from its detail, and says why it could not', async () => {
    const closed = (id: string) => wire(id, { state: 'finished', canReopen: true, close: { step: 'closed', text: 'closed by itself', at: '2026-12-08T10:00:00Z' } });
    await seed([closed('a'), closed('b')]);
    await render();
    await click(one('work-show-finished'));
    await click(one('work-reopen', row('a')));
    expect(sent('backlog:reopen').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'a' });
    await answer('backlog:reopen', { item: wire('a', { state: 'running', processId: 'p-a' }) });
    expect(ids('running')).toEqual(['a']);
    await click(titleOf('b'));
    expect(words(one('work-detail'))).toContain('closed by itself (');
    await click(one('work-reopen-detail'));
    emit('backlog:reopen:error', { correlationId: sent('backlog:reopen').at(-1)!.correlationId, error: 'Another agent works in its folder now' });
    await settle();
    expect(words(one('work-refused'))).toMatch(/^Couldn't reopen .*: Another agent works in its folder now\./);
  });

  it('lets the user say that a running item ends without solving its task, once', async () => {
    const works = (unsolved: boolean) => wire('works', { state: 'running', processId: 'p-works', unsolved, planning: { revision: 1, plan: PLAN, landing: null, maySettle: false } });
    await seed([works(false)]);
    await render();
    await click(titleOf('works'));
    await click(one('work-end-unsolved'));
    expect(sent('backlog:finish').at(-1)).toMatchObject({ id: 'works', landed: false });
    await answer('backlog:finish', { item: works(true) });
    expect(one('work-end-unsolved')).toBeNull();
    expect(one('work-unsolved')).not.toBeNull();
  });

  it('removes after asking, tries a failed one again, and forgets what has ended but what its host keeps', async () => {
    await seed([ready('a'), wire('bad', { state: 'failed', reason: 'no folder' }), wire('kept', { state: 'finished', planning: { revision: 3, plan: PLAN, landing: 'waiting' } })]);
    await render();
    await click(titleOf('a'));
    confirmStub.mockReturnValueOnce(false);
    await click(one('work-remove'));
    expect(sent('backlog:remove')).toEqual([]);
    await click(one('work-remove'));
    expect(sent('backlog:remove').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'a' });
    await answer('backlog:remove', { id: 'a', removed: true });
    expect(one('work-detail')).toBeNull();
    expect(ids('ready')).toEqual([]);
    await click(one('work-show-failed'));
    await click(one('work-retry', row('bad')));
    expect(sent('backlog:retry').at(-1)).toMatchObject({ id: 'bad' });
    await click(one('work-clear'));
    expect(sent('backlog:clear').at(-1)).toMatchObject({ sessionManagerId: 'sm1' });
    emit('backlog:removed', { sessionManagerId: 'sm1', id: 'bad' });
    await answer('backlog:clear', { removed: 1 });
    expect(one('work-show-failed')).toBeNull();
    await click(one('work-show-finished'));
    expect(ids('finished')).toEqual(['kept']);
    // Nothing is left that could be cleared, and the page says why.
    expect(one('work-clear')).toBeNull();
    expect(words(one('work-kept'))).toBe('1 stays until the work is on main or given up');
  });

  it('says in the open detail, once, what was refused, and puts the priority back', async () => {
    await seed([ready('r1')]);
    await render();
    await click(titleOf('r1'));
    const select = one<HTMLSelectElement>('work-priority')!;
    await choose(select, 'urgent');
    emit('backlog:update:error', { correlationId: sent('backlog:update').at(-1)!.correlationId, error: 'The item is gone' });
    await settle();
    expect(document.querySelectorAll('[data-testid="work-refused"]')).toHaveLength(1);
    expect(words(one('work-refused', one('work-detail')!))).toContain('The item is gone');
    expect(select.value).toBe('normal');
  });

  it('keeps each refusal until its own item is acted on again or it is put away', async () => {
    await seed([ready('r1'), ready('r2', { rank: 2048 }), wire('bad', { state: 'failed', reason: 'no folder' })]);
    await render();
    const refuse = async (id: string, error: string) => {
      await click(one('work-start', row(id)));
      emit('backlog:start:error', { correlationId: sent('backlog:start').at(-1)!.correlationId, error });
      await settle();
    };
    const said = () => [...document.querySelectorAll('[data-testid="work-refused"]')].map((e) => words(e as HTMLElement));
    await refuse('r1', 'First');
    await refuse('r2', 'Second');
    expect(said()).toEqual([expect.stringContaining('First'), expect.stringContaining('Second')]);
    await click(one('work-start', row('r1')));
    expect(said()).toEqual([expect.stringContaining('Second')]);
    await click(one('work-refused')!.querySelector('button'));
    expect(said()).toEqual([]);
  });

  it('orders entered items from the detail, one act at a time, and says what was refused', async () => {
    await seed([entered('e1', 'no-plan', 'No plan', { }), wire('e2', { state: 'entered', rank: 2048, planning: { revision: 1, why: { code: 'no-plan', text: 'No plan' } } })]);
    await render();
    await click(titleOf('e1'));
    expect(one<HTMLButtonElement>('work-earlier')!.disabled).toBe(true);
    await click(one('work-later'));
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'e1', position: 'bottom' });
    expect(one<HTMLButtonElement>('work-later')!.disabled).toBe(true);
    emit('backlog:reorder:error', { correlationId: sent('backlog:reorder').at(-1)!.correlationId, error: 'It has begun' });
    await settle();
    expect(words(one('work-refused'))).toContain('It has begun');
  });

  it('never changes a priority by moving an item, and offers no move without the times it would change', async () => {
    await seed([entered('n1', 'no-plan', 'No plan'), entered('n2', 'no-plan', 'No plan', {}, { rank: 2048 }), entered('low', 'no-plan', 'No plan', {}, { priority: 'low' }), ready('r1'), ready('r2', { rank: 2048 })]);
    await render();
    await click(titleOf('n2'));
    expect(one<HTMLButtonElement>('work-later')!.disabled).toBe(true);
    await click(one('work-earlier'));
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'n2', beforeId: 'n1' });
    await click(titleOf('low'));
    expect(one('work-earlier')).toBeNull();
    await click(titleOf('r1'));
    expect(one('work-detail')!.dataset.item).toBe('r1');
    expect(one('work-later')).toBeNull();
  });

  it('gives the keyboard to the next row when the item in the detail is removed', async () => {
    await seed([ready('r1', { rank: 1 }), ready('r2', { rank: 2 })]);
    await render();
    await click(titleOf('r1'));
    await click(one('work-remove'));
    await answer('backlog:remove', { id: 'r1', removed: true });
    expect(document.activeElement).toBe(titleOf('r2'));
  });

  it('a removal that ends late leaves the detail opened meanwhile alone', async () => {
    await seed([ready('r1', { rank: 1 }), ready('r2', { rank: 2 })]);
    await render();
    await click(titleOf('r1'));
    await click(one('work-remove'));
    await click(titleOf('r2'));
    await answer('backlog:remove', { id: 'r1', removed: true });
    expect(one('work-detail')!.dataset.item).toBe('r2');
  });

  it('says that an item has no host and no agent, and gives it one of each', async () => {
    const item = entered('e1', 'no-host', 'Waits for a host', {}, { agent: null, unassignedHost: true });
    await seed([item], { takesUnassigned: true, agents: [{ agent: 'claude', models: ['opus'], efforts: [], effortInModel: false }] });
    await render();
    await click(titleOf('e1'));
    expect(words(one('work-host'))).toBe('Unassigned');
    expect(one<HTMLSelectElement>('work-agent')!.value).toBe('');
    await choose(one<HTMLSelectElement>('work-agent')!, 'claude');
    expect(sent('backlog:update').at(-1)).toMatchObject({ id: 'e1', agent: 'claude', model: null, effort: null });
    await answer('backlog:update', { item: { ...item, agent: 'claude' } });
    expect(one('work-model')).not.toBeNull();
    // With one host too: this one can take it.
    await click(one('work-other-host'));
    await answer('plan:fit', { hosts: [fitOf('local', '0 of 2 agents running')], suggested: 'local' });
    await click(one('work-go-to-host'));
    expect(sent('plan:rehost').at(-1)).toMatchObject({ hostKey: 'local', id: 'e1', to: 'local' });
    await answer('plan:rehost', { hostKey: 'local', id: 'e1' });
    expect(one('work-detail')).not.toBeNull();
  });

  it('shows the agent again that is so when a change of it is refused', async () => {
    await seed([entered('e1', 'no-plan', 'No plan yet')], { takesUnassigned: true });
    await render();
    await click(titleOf('e1'));
    await choose(one<HTMLSelectElement>('work-agent')!, 'agy');
    emit('backlog:update:error', { correlationId: sent('backlog:update').at(-1)!.correlationId, error: 'It has started' });
    await settle();
    expect(one<HTMLSelectElement>('work-agent')!.value).toBe('claude');
    expect(words(one('work-refused'))).toContain('It has started');
  });

  it('sends an item to another host, the one with most room first in line, and says why it could not', async () => {
    await seed([entered('e1', 'no-plan', 'No plan yet'), entered('e2', 'no-plan', 'No plan yet', {}, { cwd: '/w/here' })]);
    await secondHost();
    await render();
    await click(titleOf('e1'));
    await click(one('work-other-host'));
    expect(sent('plan:fit').at(-1)).toMatchObject({ project: APP, agent: 'claude', hostKey: 'local' });
    await answer('plan:fit', { hosts: [fitOf('local', '2 of 2 agents running'), fitOf('me@box:22', '0 of 2 agents running'), fitOf('me@old:22', 'claude isn\'t installed on this host', 'no-agent')], suggested: 'me@box:22' });
    const list = one('work-other-hosts')!;
    expect(words(list)).toContain('0 of 2 agents running. Suggested');
    expect(words(list)).toContain('claude isn\'t installed on this host');
    expect(words(list)).not.toContain('2 of 2 agents');
    expect(list.querySelectorAll('[data-testid="work-go-to-host"]')).toHaveLength(1);
    await click(one('work-go-to-host'));
    expect(sent('plan:rehost').at(-1)).toMatchObject({ hostKey: 'local', id: 'e1', to: 'me@box:22' });
    emit('plan:rehost:error', { correlationId: sent('plan:rehost').at(-1)!.correlationId, error: 'It has begun here' });
    await settle();
    expect(words(one('work-refused'))).toContain('It has begun here');
    expect(one('work-detail')).not.toBeNull();

    // The other host has it, and did not hear that it may go on.
    await click(one('work-go-to-host'));
    expect(one('work-refused')).toBeNull();
    await answer('plan:rehost', { hostKey: 'me@box:22', id: 'x1', heldThere: true });
    expect(words(one('work-refused'))).toMatch(/^"Task e1" is on .* now, and is still held back there: open it and press "Let it go on"\./);
    // Of the item it is there, so that letting that one go on takes it away.
    expect(workActs.refused.map((r) => r.about)).toEqual(['me@box:22 x1']);

    // One that names a folder of its host stays there.
    await click(titleOf('e2'));
    expect(one('work-detail')!.dataset.item).toBe('e2');
    expect(one('work-other-host')).toBeNull();
  });

  it('offers no Remove for a planned item whose agent is at work: only the item says which files it holds', async () => {
    const run = { state: 'running', activity: 'working', processId: 'p9' };
    await seed([wire('planned', { ...run, planning: { revision: 3, plan: PLAN } }), wire('old', run)]);
    await render();
    await click(titleOf('planned'));
    expect(one('work-remove')).toBeNull();
    await click(titleOf('old'));
    expect(one('work-remove')).not.toBeNull();
  });

  it('says which model an item runs on, and whether it asks for permissions', async () => {
    await seed([wire('m', { state: 'running', agent: 'agy', model: 'gemini-helium-high', permissions: { skipped: false, text: 'asks: no worktree could be made for it' } })]);
    await render();
    expect(words(one('work-row'))).toContain('Antigravity, gemini-helium-high');
    await click(titleOf('m'));
    expect(words(one('work-permissions'))).toBe('Asks: no worktree could be made for it');
  });

  it('says where an imported item came from, its lease and the folder it works in', async () => {
    await seed([wire('t', {
      state: 'running', activity: 'working', processId: 'p9', worktree: { path: '/w/app-t', branch: 'bl/t', state: 'active' },
      source: { kind: 'worktrack', ref: 'T1', url: 'https://track.example/ui/t/T1', sourceId: 'src_1' }, lease: { state: 'held', expiresAt: '2026-12-09T15:00:00Z', note: null }
    })]);
    await render();
    await click(titleOf('t'));
    for (const s of ['worktrack T1', 'lease held', 'worktree bl/t']) expect(words(one('work-detail'))).toContain(s);
  });

  it('on a device that may not start agents: shows the plans, and has nothing to start or change', async () => {
    planAccess.ofDevice(false);
    await seed([ready('r1'), entered('e1', 'overlaps', 'Overlaps', { plan: PLAN }), wire('bad', { state: 'failed' })], { plans: { onItsOwn: true, writer: true } });
    await render();
    await click(one('work-show-failed'));
    for (const act of ['start', 'plan', 'retry', 'clear', 'pause-host']) expect(one(`work-${act}`), act).toBeNull();
    await click(one('work-see-plan', row('e1')));
    expect(words(one('work-detail'))).toContain('One line per request');
    for (const id of ['work-remove', 'work-priority', 'work-earlier', 'days-add']) expect(one(id), id).toBeNull();
    expect(words(one('work-may-not'))).toContain('may not start agents');
  });

  it('has no fault a screen reader would meet', async () => {
    await seed([wire('run', { state: 'running', activity: 'working', processId: 'p9' }), ready('r1'), entered('e1', 'question', 'q', { plan: { ...PLAN, questions: ['Which?'] } }), wire('bad', { state: 'failed' })]);
    await render();
    await click(one('work-show-failed'));
    await click(titleOf('e1'));
    const r = await axe.run(one('plan-frame')!, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'heading-order': { enabled: false } } });
    expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
  });
});

describe('the backlog from the keyboard', () => {
  const onRow = () => (document.activeElement as HTMLElement | null)?.closest<HTMLElement>('[data-item]')?.dataset.item ?? null;
  const ask = async (command: string, fromSearch = false) => {
    const said = await askNavView('backlog', command, { fromSearch });
    await settle();
    return said;
  };
  const three = () => seed([
    wire('run', { state: 'running', activity: 'working', processId: 'p9' }), wire('q1', { rank: 1024 }), wire('q2', { rank: 2048 })
  ]);

  it('next and previous walk the items, and stop at the ends', async () => {
    await three();
    await render();
    await ask('next');
    expect(onRow()).toBe('run');
    expect(await ask('prev')).toBe('This is the first item');
    for (const id of ['q1', 'q2']) { await ask('next'); expect(onRow()).toBe(id); }
    expect(await ask('next')).toBe('This is the last item');
  });

  it('acts only on a row the user can see selected; a command picked in Go to counts as from the list', async () => {
    await three();
    await render();
    expect(await ask('remove')).toContain('Selected "Task run"');
    expect(confirmStub).not.toHaveBeenCalled();
    const dialog = document.body.appendChild(document.createElement('div'));
    dialog.setAttribute('role', 'dialog');
    dialog.innerHTML = '<input />';
    const elsewhere = document.body.appendChild(document.createElement('input'));
    try {
      titleOf('q1').focus();
      dialog.querySelector('input')!.focus();
      await ask('down', true);
      expect(sent('backlog:reorder')).toHaveLength(1);
      titleOf('q2').focus();
      elsewhere.focus();
      expect(await ask('up', true)).toContain('Selected');
      expect(sent('backlog:reorder')).toHaveLength(1);
    } finally {
      dialog.remove();
      elsewhere.remove();
    }
  });

  it('moves and pauses the selected item, and says why when it cannot', async () => {
    await three();
    await render();
    titleOf('run').focus();
    expect(await ask('down')).toContain('cannot move further down');
    expect(await ask('retry')).toContain('nothing to try again');
    titleOf('q1').focus();
    expect(await ask('up')).toContain('cannot move further up');
    expect(await ask('terminal')).toContain('has no terminal');
    await ask('down');
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'q1', position: 'bottom' });
    await ask('pauseProject');
    expect(sent('backlog:pause').at(-1)).toMatchObject({ project: APP });
    await ask('pauseHost');
    expect(sent('backlog:pause').at(-1)!.project).toBeUndefined();
  });

  it('on a device that may only start work: says why an item without a time cannot be moved there', async () => {
    planAccess.ofDevice(true);
    await seed([entered('e1', 'no-plan', 'No plan yet', {}, { rank: 1 }), entered('e2', 'no-plan', 'No plan yet', {}, { rank: 2 })]);
    await render();
    titleOf('e1').focus();
    expect(await ask('down')).toBe('Only the window on your computer can do that');
    titleOf('e1').dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', altKey: true, bubbles: true, cancelable: true }));
    await settle();
    expect(words(one('work-refused'))).toContain('Couldn\'t move "Task e1" on this PC: Only the window on your computer can do that.');
    expect(sent('backlog:reorder')).toEqual([]);
  });

  it('keeps the keyboard on the list when the selected item goes', async () => {
    await three();
    await render();
    titleOf('q1').focus();
    await seed([wire('q2', { rank: 2048 }), wire('q3', { rank: 4096 })]);
    await settle();
    expect(onRow()).toBe('q2');
  });

  it('arrows move between rows, and leave a row\'s own buttons alone', async () => {
    await three();
    await render();
    const press = (el: Element, key: string) => el.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    titleOf('run').focus();
    press(titleOf('run'), 'ArrowDown');
    await settle();
    expect(onRow()).toBe('q1');
    const button = one('work-terminal', row('run'))!;
    button.focus();
    press(button, 'ArrowDown');
    await settle();
    expect(document.activeElement).toBe(button);
  });

  it('goes only through the rows on screen, and on through the others once they are shown', async () => {
    await seed([...Array.from({ length: 20 }, (_, n) => ready(`r${n}`, { rank: n + 1 })), entered('e1', 'no-plan', 'No plan')]);
    await render();
    const shown = ids('ready');
    expect(shown.length).toBeLessThan(20);
    titleOf(shown.at(-1)!).focus();
    await ask('next');
    expect(onRow()).toBe('e1');
    await click([...one('work-ready')!.querySelectorAll('button')].find((b) => /^Show \d+ more/.test(words(b))));
    titleOf(shown.at(-1)!).focus();
    await ask('next');
    expect(onRow()).toBe(`r${shown.length}`);
  });

  it('an empty backlog says so', async () => {
    await render();
    for (const command of ['open', 'next', 'prev', 'remove', 'pauseHost']) expect(await ask(command)).toBe('Nothing in the backlog');
  });
});

const AGENTS = [
  { agent: 'claude', models: ['opus', 'sonnet'], efforts: ['low', 'high'], effortInModel: false },
  { agent: 'agy', models: ['gemini-helium-high', 'gemini-4-neon-high'], efforts: ['low'], effortInModel: true }
];

describe('adding work', () => {
  const field = <T extends HTMLElement>(name: string) => one<T>(`add-work-${name}`)!;
  async function open(at?: { hostKey?: string; project?: string }) {
    addWork.open(at);
    mounted.push(mount(AddWork, { target: host }) as Record<string, unknown>);
    await settle();
  }
  const pickProject = async (key: string) => {
    await click(one('project-picker-button'));
    await click(document.querySelector(`[data-testid="project-picker-option"][data-project="${key}"]`));
  };

  it('says how busy the chosen host is, and offers the one with more room', async () => {
    await seed([]);
    await secondHost();
    await open({ hostKey: 'local', project: APP });
    expect(sent('plan:fit').at(-1)).toMatchObject({ project: APP, agent: 'claude', hostKey: 'local' });
    await answer('plan:fit', { hosts: [fitOf('local', '2 of 2 agents running'), fitOf('me@box:22', '0 of 2 agents running')], suggested: 'me@box:22' });
    expect(words(one('add-work-fit'))).toContain('2 of 2 agents running');
    await click(one('add-work-use-host'));
    expect(addWork.place).toEqual({ hostKey: 'me@box:22', project: APP });
    await answer('plan:fit', { hosts: [fitOf('me@box:22', '0 of 2 agents running')], suggested: 'me@box:22' });
    expect(one('add-work-use-host')).toBeNull();
    // What was said for one agent says nothing of another.
    await choose(field<HTMLSelectElement>('agent'), 'agy');
    expect(sent('plan:fit').at(-1)).toMatchObject({ agent: 'agy' });
    expect(one('add-work-fit')).toBeNull();
  });

  it('asks how busy the hosts are anew when one connects, not for each change in a backlog', async () => {
    await seed([]);
    await secondHost();
    await open({ hostKey: 'local', project: APP });
    const asked = sent('plan:fit').length;
    backlogStore.changed({ sessionManagerId: 'sm1', item: wire('n1') });
    await settle();
    expect(sent('plan:fit')).toHaveLength(asked);
    await secondHost('sm3', 'me@third:22');
    expect(sent('plan:fit')).toHaveLength(asked + 1);
  });

  it('adds to the project it was opened from, with the agent and priority chosen', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    expect(document.activeElement).toBe(field('prompt'));
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix the login bug');
    await choose(field<HTMLSelectElement>('agent'), 'agy');
    await choose(field<HTMLSelectElement>('priority'), 'urgent');
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).toMatchObject({ sessionManagerId: 'sm1', project: APP, prompt: 'Fix the login bug', agent: 'agy', priority: 'urgent' });
    await answer('backlog:add', { item: wire('new') });
    expect(addWork.isOpen).toBe(false);
    expect(addWork.prompt).toBe('');
  });

  it('sends what proof was chosen for it, only where the host can be told', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    expect(one('add-work-choose-proof'), 'a host from before it would leave it out').toBeNull();
    backlogStore.stateChanged({ sessionManagerId: 'sm1', takesProof: true });
    await settle();
    await click(one('add-work-choose-proof'));
    await choose(field<HTMLSelectElement>('proof-video'), 'never');
    await choose(field<HTMLSelectElement>('proof-report'), 'always');
    await choose(field<HTMLSelectElement>('proof-report'), '');
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix the login bug');
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).toMatchObject({ proof: 'video=never' });
    // Its answer: the form is every test's, and stays busy until it has one.
    await answer('backlog:add', { item: wire('p1') });
  });

  it('asks for a plan at once and a notice only when that is ticked, and only where a host plans', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    expect(one('add-work-plan-now')).toBeNull();
    const plans = { onItsOwn: true, writer: true, accountShort: false, usedItems: 0 };
    backlogStore.stateChanged({ sessionManagerId: 'sm1', plans });
    await settle();
    expect(one('add-work-plan-now'), 'a host from before it would leave it out').toBeNull();
    backlogStore.stateChanged({ sessionManagerId: 'sm1', plans: { ...plans, tellsWhenPlanned: true } });
    await settle();
    const box = field<HTMLInputElement>('plan-now');
    expect(box.checked).toBe(false);
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix the login bug');
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).not.toHaveProperty('planNow');
    expect(sent('backlog:add').at(-1)).not.toHaveProperty('notifyOnPlan');
    emit('backlog:add:error', { correlationId: sent('backlog:add').at(-1)!.correlationId, message: 'No' });
    await settle();
    await click(box);
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).toMatchObject({ planNow: true, notifyOnPlan: true });
    await answer('backlog:add', { item: wire('new') });
    expect(addWork.planNow).toBe(false);
  });

  it('offers the models and efforts the host names for the agent, and none where it names none', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    expect(one('add-work-model')).toBeNull();
    backlogStore.stateChanged({ sessionManagerId: 'sm1', agents: AGENTS });
    await settle();
    await choose(field<HTMLSelectElement>('model'), 'opus');
    await choose(field<HTMLSelectElement>('effort'), 'high');
    // Another agent has other models.
    await choose(field<HTMLSelectElement>('agent'), 'agy');
    expect(field<HTMLSelectElement>('model').value).toBe('');
    await choose(field<HTMLSelectElement>('effort'), 'low');
    // An agy model's name says its effort.
    await choose(field<HTMLSelectElement>('model'), 'gemini-helium-high');
    expect(one('add-work-effort')).toBeNull();
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix it');
    await click(field('submit'));
    const add = sent('backlog:add').at(-1)!;
    expect(add).toMatchObject({ agent: 'agy', model: 'gemini-helium-high' });
    expect(add).not.toHaveProperty('effort');
    await answer('backlog:add', { item: wire('new') });
    expect(addWork.start).toMatchObject({ model: null, effort: null });
  });

  it('on a host that must be told an agent starts as the user last chose, and another project brings its own until one is chosen by hand', async () => {
    await seed([]);
    backlogStore.stateChanged({ sessionManagerId: 'sm1', choices: {
      projects: [
        { project: APP, agent: 'claude', priority: 'low', at: '2026-12-08T09:00:00Z' },
        { project: WEB, agent: 'agy', priority: 'high', at: '2026-12-08T10:00:00Z' }
      ],
      host: { host: 'local', at: '2026-12-08T10:00:00Z' }
    } });
    await open();
    const chosen = () => [field<HTMLSelectElement>('agent').value, field<HTMLSelectElement>('priority').value];
    expect(words(one('project-picker-button'))).toContain('Acme Web');
    expect(chosen()).toEqual(['agy', 'high']);
    await pickProject(APP);
    expect(chosen()).toEqual(['claude', 'low']);
    await choose(field<HTMLSelectElement>('priority'), 'urgent');
    await pickProject(WEB);
    expect(chosen()).toEqual(['agy', 'urgent']);
  });

  it('opens with no host and no agent, and with the project and priority last chosen on any host', async () => {
    await seed([], { takesUnassigned: true, agents: AGENTS });
    await secondHost();
    backlogStore.stateChanged({ sessionManagerId: 'sm2', choices: { projects: [{ project: APP, agent: 'agy', priority: 'high', at: '2026-12-08T10:00:00Z' }], host: null } });
    await open({ hostKey: 'me@box:22', project: APP });
    expect(addWork.place).toEqual({ hostKey: '', project: APP });
    expect([field<HTMLSelectElement>('agent').value, field<HTMLSelectElement>('priority').value]).toEqual(['', 'high']);
    expect(words(field<HTMLSelectElement>('agent').selectedOptions[0])).toBe('Unassigned');
    expect([one('add-work-model'), one('add-work-effort')]).toEqual([null, null]);
    expect(words(field('note'))).toContain('waits until a connected host that has the project has room');
    // Nothing to compare while no host is chosen.
    expect(sent('plan:fit')).toEqual([]);
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix it');
    await click(field('submit'));
    const add = sent('backlog:add').at(-1)!;
    expect(add).toMatchObject({ sessionManagerId: 'sm1', project: APP, projectName: 'Acme App', unassignedHost: true, priority: 'high', prompt: 'Fix it' });
    expect(add).not.toHaveProperty('agent');
    await answer('backlog:add', { item: wire('new', { agent: null, unassignedHost: true }) });
    // It was added to no host, so there is none to remember.
    expect(sent('backlog:choseHost')).toEqual([]);
  });

  it('shows the models once an agent is chosen, below the priority, and opens unassigned again after the add', async () => {
    await seed([], { takesUnassigned: true, agents: AGENTS });
    await open({ project: APP });
    const row = () => field('priority').closest('.pair');
    expect(row()!.contains(field('agent'))).toBe(false);
    await choose(field<HTMLSelectElement>('agent'), 'claude');
    expect(field('model')).not.toBeNull();
    expect(row()!.contains(field('model'))).toBe(false);
    await choose(field<HTMLSelectElement>('model'), 'opus');
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix it');
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).toMatchObject({ agent: 'claude', model: 'opus', unassignedHost: true });
    await answer('backlog:add', { item: wire('new') });
    addWork.open();
    expect(addWork.start).toEqual({ agent: null, model: null, effort: null });
  });

  it('on a chosen host leaves the agent open only where the host can pick one', async () => {
    await seed([], { takesUnassigned: true });
    await secondHost();
    await open({ project: APP });
    addWork.choose({ hostKey: 'local', project: APP });
    await settle();
    expect(addWork.agent).toBeNull();
    addWork.choose({ hostKey: 'me@box:22', project: APP });
    await settle();
    expect(addWork.agent).toBe('claude');
    expect([...field<HTMLSelectElement>('agent').options].map((o) => o.value)).toEqual(['claude', 'agy']);
  });

  it('forgets a priority chosen by hand when it was closed empty, and keeps it with a text', async () => {
    await seed([]);
    backlogStore.stateChanged({ sessionManagerId: 'sm1', choices: {
      projects: [{ project: APP, agent: 'claude', priority: 'low', at: '2026-12-08T09:00:00Z' }], host: { host: 'local', at: '2026-12-08T09:00:00Z' }
    } });
    addWork.open();
    addWork.setPriority('urgent');
    addWork.close();
    addWork.open();
    expect(addWork.priority).toBe('low');
    addWork.setPriority('urgent');
    addWork.prompt = 'Fix the import';
    addWork.close();
    addWork.open({ hostKey: 'local', project: APP });
    expect(addWork.priority).toBe('urgent');
  });

  it('does not start on a project its host no longer offers, but on the one chosen before it', async () => {
    await seed([]);
    projectRegistry.changed({ sessionManagerId: 'sm1', project: { key: WEB, name: 'Acme Web', kind: 'git', checkouts: [], offered: false } });
    backlogStore.stateChanged({ sessionManagerId: 'sm1', choices: {
      projects: [
        { project: APP, agent: 'claude', priority: 'low', at: '2026-12-08T09:00:00Z' },
        { project: WEB, agent: 'agy', priority: 'high', at: '2026-12-08T10:00:00Z' }
      ],
      host: { host: 'local', at: '2026-12-08T10:00:00Z' }
    } });
    await open();
    expect(addWork.place).toEqual({ hostKey: 'local', project: APP });
    expect(field<HTMLSelectElement>('priority').value).toBe('low');
  });

  it('sends nothing without a text, says what the host refused, and keeps the text when it is closed', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    await click(field('submit'));
    expect(words(field('error'))).toBe('Write what the agent should do, or attach files that say it.');
    expect(sent('backlog:add')).toEqual([]);
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix it');
    field('prompt').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true, cancelable: true }));
    await settle();
    emit('backlog:add:error', { correlationId: sent('backlog:add').at(-1)!.correlationId, error: 'The backlog is full' });
    await settle();
    expect(words(field('error'))).toBe('The backlog is full');
    field('prompt').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await settle();
    expect(addWork.isOpen).toBe(false);
    addWork.open();
    expect(addWork.prompt).toBe('Fix it');
  });

  it('keeps what is typed while the last one is on its way', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    await type(field<HTMLTextAreaElement>('prompt'), 'First');
    await click(field('submit'));
    await type(field<HTMLTextAreaElement>('prompt'), 'Second');
    await answer('backlog:add', { item: wire('new') });
    expect([addWork.prompt, addWork.isOpen]).toEqual(['Second', true]);
    expect(words(field('told'))).toContain('“First” was added');
  });

  it('says that a priority chosen while the last one was on its way came too late', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix it');
    await click(field('submit'));
    await choose(field<HTMLSelectElement>('priority'), 'urgent');
    await answer('backlog:add', { item: wire('new') });
    expect([addWork.isOpen, addWork.prompt, addWork.priority]).toEqual([true, 'Fix it', 'urgent']);
    expect(words(field('told'))).toBe('“Fix it” was added as it was when you pressed Add. What the form says now was not.');
  });

  it('says a refusal that came while it was closed when it is opened again', async () => {
    await seed([]);
    await open({ hostKey: 'local', project: APP });
    await type(field<HTMLTextAreaElement>('prompt'), 'Fix it');
    await click(field('submit'));
    addWork.close();
    emit('backlog:add:error', { correlationId: sent('backlog:add').at(-1)!.correlationId, error: 'The backlog is full' });
    await settle();
    addWork.open();
    expect([addWork.prompt, addWork.error]).toEqual(['Fix it', '“Fix it” was not added: The backlog is full']);
  });

  /** The host takes every upload at once. */
  function takeUploads() {
    let ids = 0;
    mockSend.mockImplementation((type: string, payload: Record<string, unknown>) => {
      if (!type.startsWith('files:upload')) return;
      const value = type === 'files:uploadBegin' ? { uploadId: `u${++ids}`, forAnswer: true } : type === 'files:uploadEnd' ? { path: `/h/${payload.uploadId}`, bytes: 2 } : {};
      queueMicrotask(() => emit(`${type}:result`, { correlationId: payload.correlationId, ...value }));
    });
  }
  async function attach(name: string) {
    const input = one<HTMLInputElement>('question-attach-input')!;
    Object.defineProperty(input, 'files', { configurable: true, value: [new File(['ab'], name)] });
    input.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
  }
  const states = () => [...document.querySelectorAll<HTMLElement>('[data-testid="chat-attachment"]')].map((e) => e.dataset.state);
  const arrived = (n: number) => vi.waitFor(async () => { await settle(); expect(states()).toEqual(Array(n).fill('complete')); });

  it('adds files alone, which are the work, by the ids of their uploads', async () => {
    takeUploads();
    await seed([], { takesFiles: true });
    await open({ hostKey: 'local', project: APP });
    await attach('shot.png');
    await arrived(1);
    expect(sent('files:uploadBegin').at(-1)).toMatchObject({ sessionManagerId: 'sm1', name: 'shot.png', for: 'backlog:add' });
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).toMatchObject({ project: APP, files: [{ uploadId: 'u1' }] });
    await answer('backlog:add', { item: wire('new') });
    expect([addWork.isOpen, addWork.files.items.length]).toEqual([false, 0]);
    expect(sent('files:uploadAbort')).toEqual([]);
  });

  it('keeps files when it is closed or refused, and sends them to another host once that is chosen', async () => {
    takeUploads();
    await seed([], { takesFiles: true });
    await secondHost('sm2', 'me@box:22', { takesFiles: true });
    await open({ hostKey: 'local', project: APP });
    await attach('a.txt');
    await arrived(1);
    addWork.close();
    addWork.open();
    expect(addWork.files.items.map((i) => i.name)).toEqual(['a.txt']);
    addWork.choose({ hostKey: 'me@box:22', project: APP });
    await arrived(1);
    expect(sent('files:uploadAbort').at(-1)).toMatchObject({ sessionManagerId: 'sm1', uploadId: 'u1' });
    await click(field('submit'));
    expect(sent('backlog:add').at(-1)).toMatchObject({ sessionManagerId: 'sm2', files: [{ uploadId: 'u2' }] });
    emit('backlog:add:error', { correlationId: sent('backlog:add').at(-1)!.correlationId, error: 'The backlog is full' });
    await settle();
    expect(addWork.files.uploads()).toEqual(['u2']);
  });

  it('gives no upload up while the item that names it is being added, whatever is chosen meanwhile', async () => {
    takeUploads();
    await seed([], { takesFiles: true });
    await secondHost('sm2', 'me@box:22', { takesFiles: true });
    await open({ hostKey: 'local', project: APP });
    await attach('a.txt');
    await arrived(1);
    await click(field('submit'));
    addWork.choose({ hostKey: 'me@box:22', project: APP });
    await settle();
    expect(sent('files:uploadAbort')).toEqual([]);
    emit('backlog:add:error', { correlationId: sent('backlog:add').at(-1)!.correlationId, error: 'The backlog is full' });
    await arrived(1);
    expect(sent('files:uploadAbort').at(-1)).toMatchObject({ sessionManagerId: 'sm1', uploadId: 'u1' });
    expect(sent('files:uploadBegin').at(-1)).toMatchObject({ sessionManagerId: 'sm2' });
  });

  it('keeps a file that came while the item was being added, and says that it did not go', async () => {
    takeUploads();
    await seed([], { takesFiles: true });
    await open({ hostKey: 'local', project: APP });
    await attach('a.txt');
    await arrived(1);
    await click(field('submit'));
    addWork.files.add([new File(['ab'], 'b.txt')]);
    await answer('backlog:add', { item: wire('n1') });
    expect(addWork.isOpen).toBe(true);
    expect(addWork.files.items.map((i) => i.name)).toEqual(['b.txt']);
    expect(words(one('add-work-told'))).toContain('What the form says now was not.');
  });

  it('waits for a file on its way, and says so', async () => {
    await seed([], { takesFiles: true });
    await open({ hostKey: 'local', project: APP });
    await type(field<HTMLTextAreaElement>('prompt'), 'Look');
    await attach('a.txt');
    await click(field('submit'));
    expect(sent('backlog:add')).toEqual([]);
    expect(words(one('chat-attachment-note'))).toBe('Waiting for a file to arrive.');
  });

  it('offers no files where they would be lost, and adds nothing without those that are there', async () => {
    takeUploads();
    await seed([], { takesFiles: true });
    await secondHost();
    await open({ hostKey: 'me@box:22', project: APP });
    expect(one('question-attach')).toBeNull();
    addWork.choose({ hostKey: 'local', project: APP });
    await settle();
    await attach('a.txt');
    await arrived(1);
    addWork.choose({ hostKey: 'me@box:22', project: APP });
    await arrived(1);
    await click(field('submit'));
    expect(sent('backlog:add')).toEqual([]);
    expect(words(field('error'))).toContain('is older and takes no files with work');
  });

  it('attaches nothing from a device that may not send files', async () => {
    await seed([], { takesFiles: true });
    planAccess.ofDevice(true, true);
    await open({ hostKey: 'local', project: APP });
    expect(one('question-attach')).toBeNull();
    planAccess.ofDevice(true, true, true);
    await settle();
    expect(one('question-attach')).not.toBeNull();
  });

  it('shows what is attached with the item', async () => {
    await seed([entered('e1', 'no-plan', 'No plan yet', {}, { files: [{ name: 'shot.png', path: '/h/shot.png', bytes: 2048 }] })]);
    await render();
    await click(titleOf('e1'));
    expect(words(one('work-files'))).toMatch(/^shot\.png 2/);
  });

  it('has no fault a screen reader would meet', async () => {
    await seed([], { takesFiles: true });
    await open({ hostKey: 'local', project: APP });
    const r = await axe.run(one('add-work')!, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } });
    expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
  });
});

describe('the page of a project that only a backlog knows', () => {
  it('has its name and its items', async () => {
    const gone = 'origin:github.com/acme/gone';
    await seed([entered('g1', 'no-plan', 'No plan yet', {}, { project: gone, projectName: 'orchard' })]);
    planView.open('project', { projectKey: gone, section: 'project-backlog' });
    mounted.push(mount(ProjectPage, { target: host, props: { now: NOW } }) as Record<string, unknown>);
    await settle();
    expect(one('project-not-here')).toBeNull();
    expect(words(host.querySelector('.title'))).toBe('orchard');
    expect(ids('entered')).toEqual(['g1']);
    await click(host.querySelector('[data-tab="now"]'));
    expect(words(one('project-next'))).toBe('In its backlog: 1 entered.');
    expect(words(one('project-little'))).toContain('only its backlog is known');
  });
});

describe('a branch that can not be fetched', () => {
  const trouble = { project: APP, branch: 'main', since: NOW - 3_600_000, failures: 4, nextAt: NOW + 480_000 };
  async function open(fetchTroubles: unknown) {
    await seed([wire('a')], { fetchTroubles });
    planView.open('project', { projectKey: APP, section: 'project-backlog' });
    mounted.push(mount(ProjectPage, { target: host, props: { now: NOW } }) as Record<string, unknown>);
    await settle();
  }

  it('is said on its project\'s page until it can be again', async () => {
    await open([trouble, { ...trouble, project: WEB, branch: 'other' }]);
    const said = words(one('project-unfetched'));
    expect(said).toContain('The branch main could not be fetched from its remote since');
    expect(said).toContain('4 tries failed. The next one is at');
    expect(host.querySelectorAll('[data-testid="project-unfetched"]')).toHaveLength(1);
    emit('backlog:state', { sessionManagerId: 'sm1', fetchTroubles: [] });
    await settle();
    expect(one('project-unfetched')).toBeNull();
  });

  it('is not said by a host that knows of none', async () => {
    await open(undefined);
    expect(one('project-unfetched')).toBeNull();
  });
});

describe('changing work on the page of its project', () => {
  const planned = (id: string, over: Record<string, unknown> = {}) => entered(id, 'overlaps', 'It needs the same files', { plan: PLAN }, over);
  async function open(...items: unknown[]) {
    await seed(items);
    planView.open('project', { projectKey: `${APP}`, section: 'project-backlog' });
    mounted.push(mount(ProjectPage, { target: host, props: { now: NOW } }) as Record<string, unknown>);
    await settle();
  }

  it('gives an entered item another priority in its row, and puts back what was refused', async () => {
    await open(planned('e1'), planned('e2', { rank: 2048 }));
    const select = one<HTMLSelectElement>('row-priority', row('e1'))!;
    await choose(select, 'high');
    expect(sent('backlog:update').at(-1)).toMatchObject({ id: 'e1', priority: 'high' });
    emit('backlog:update:error', { correlationId: sent('backlog:update').at(-1)!.correlationId, message: 'No' });
    await settle();
    expect(one<HTMLSelectElement>('row-priority', row('e1'))!.value).toBe('normal');
  });

  it('moves an entered item with Up, Down and Alt with an arrow, once each', async () => {
    await open(planned('e1'), planned('e2', { rank: 2048 }), planned('e3', { rank: 3072 }));
    expect(one<HTMLButtonElement>('work-up', row('e1'))!.disabled).toBe(true);
    await click(one('work-down', row('e1')));
    expect(sent('backlog:reorder')).toHaveLength(1);
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'e1', beforeId: 'e3' });
    await answer('backlog:reorder', { item: planned('e1', { rank: 2500 }) });
    expect(ids('entered')).toEqual(['e2', 'e1', 'e3']);
    titleOf('e3').dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', altKey: true, bubbles: true, cancelable: true }));
    await settle();
    expect(sent('backlog:reorder')).toHaveLength(2);
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'e3', beforeId: 'e1' });
  });

  it('can be dragged where it waits, and not what runs', async () => {
    await open(planned('e1'), planned('e2', { rank: 2048 }), wire('r1', { state: 'running' }), wire('r2', { state: 'running' }));
    expect(one('work-entered')!.querySelectorAll('[data-testid="work-drag"]')).toHaveLength(2);
    expect(one('work-running')!.querySelector('[data-testid="work-drag"]')).toBeNull();
    expect(one('row-edit', row('r1'))).toBeNull();
  });

  it('changes the title and the prompt in the detail, sends only what was changed, and says when that has it planned again', async () => {
    await open(planned('e1'));
    await click(one('row-edit', row('e1')));
    const title = one<HTMLInputElement>('work-edit-title')!;
    await type(title, 'A better name');
    expect(one('work-edit-replans')).toBeNull();
    await click(one('work-edit-save'));
    const first = sent('backlog:update').at(-1)!;
    expect(first).toMatchObject({ id: 'e1', title: 'A better name' });
    expect(first).not.toHaveProperty('prompt');
    await answer('backlog:update', { item: planned('e1', { title: 'A better name' }) });
    expect(one('work-edit-form')).toBeNull();

    await click(one('work-edit'));
    await type(one<HTMLTextAreaElement>('work-edit-prompt')!, 'Something else');
    expect(words(one('work-edit-replans'))).toContain('planned again');
    await click(one('work-edit-save'));
    emit('backlog:update:error', { correlationId: sent('backlog:update').at(-1)!.correlationId, message: 'No room' });
    await settle();
    // Refused: what was written is still there.
    expect(one<HTMLTextAreaElement>('work-edit-prompt')!.value).toBe('Something else');
    await type(one<HTMLTextAreaElement>('work-edit-prompt')!, ' ');
    expect(one<HTMLButtonElement>('work-edit-save')!.disabled).toBe(true);
    await click(one('work-edit-cancel'));
    expect(one('work-edit-form')).toBeNull();
    expect(one('work-detail')).not.toBeNull();
  });

  it('leaves the rows of Next days as they are', async () => {
    await seed([planned('e1'), planned('e2', { rank: 2048 })]);
    await render();
    for (const id of ['row-priority', 'row-edit', 'work-up', 'work-drag']) expect(one(id), id).toBeNull();
    await click(titleOf('e1'));
    expect(one('work-edit')).toBeNull();
  });

  it('has no fault a screen reader would meet', async () => {
    await open(planned('e1'), planned('e2', { rank: 2048 }));
    await click(one('row-edit', row('e1')));
    const found = await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } });
    expect(found.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' ')}`)).toEqual([]);
  });
});

describe('the trackers a project imports from', () => {
  it('lists them with their last read, adds one with its settings, and stops one after asking', async () => {
    await seed([]);
    await answer('backlog:listSources', {
      sources: [{ id: 'src_1', kind: 'worktrack', project: APP, projectName: 'app', settings: { workspace: 'alpha' }, agent: 'claude', status: { lastPullAt: '2026-12-08T11:50:00Z', ready: 3, queued: 1 } }],
      kinds: [{ kind: 'worktrack', settings: [{ name: 'workspace', required: true, help: 'its workspace' }, { name: 'tag', required: false, help: 'tags' }] }]
    });
    mounted.push(mount(WorkSources, { target: host, props: { queues: [{ hostKey: 'local', project: APP }], name: 'app', now: NOW } }) as Record<string, unknown>);
    await settle();
    expect(words(one('work-source'))).toContain('Worktrack, workspace alpha');
    await click(one('work-source-add'));
    const form = one('work-source-form')!;
    await click(form.querySelector('button[type="submit"]'));
    expect(words(one('work-sources')!.querySelector('[role="alert"]'))).toBe('Fill in workspace.');
    await type(form.querySelector('input')!, ' beta ');
    await click(form.querySelector('button[type="submit"]'));
    expect(sent('backlog:addSource').at(-1)).toMatchObject({ project: APP, kind: 'worktrack', settings: { workspace: 'beta' }, agent: 'claude' });
    await answer('backlog:addSource', { source: { id: 'src_2', kind: 'worktrack', project: APP, projectName: 'app', settings: { workspace: 'beta' } } });
    expect(one('work-source-form')).toBeNull();
    expect(document.querySelectorAll('[data-testid="work-source"]')).toHaveLength(2);
    await click(one('work-source')!.querySelector('button'));
    expect(confirmStub).toHaveBeenCalled();
    expect(sent('backlog:removeSource').at(-1)).toMatchObject({ id: 'src_1' });
  });

  const TRACKER = { kind: 'worktrack', settings: [{ name: 'workspace', required: true, help: 'its workspace' }] };

  it('imports with a model of its own, other agents for a tag, and agy asking only before risky commands when that is ticked', async () => {
    await seed([]);
    backlogStore.stateChanged({ sessionManagerId: 'sm1', agents: AGENTS });
    await answer('backlog:listSources', { sources: [], kinds: [TRACKER] });
    mounted.push(mount(WorkSources, { target: host, props: { queues: [{ hostKey: 'local', project: APP }], name: 'app', now: NOW } }) as Record<string, unknown>);
    await settle();
    await click(one('work-source-add'));
    const form = one('work-source-form')!;
    const submit = () => click(form.querySelector('button[type="submit"]'));
    await type(form.querySelector('input')!, 'beta');
    await choose(one<HTMLSelectElement>('source-model')!, 'opus');
    expect(one('source-skip')).toBeNull();
    await click(one('source-rule-add'));
    await submit();
    expect(words(one('work-sources')!.querySelector('[role="alert"]'))).toBe('Fill in the tag of each rule, or remove it.');
    await type(one('source-rule')!.querySelector('input')!, ' neon ');
    await choose(one<HTMLSelectElement>('rule-model')!, 'gemini-4-neon-high');
    expect(one<HTMLInputElement>('source-skip')!.checked).toBe(true);
    expect(words(one('work-source-form'))).toContain('What a script does is not checked');
    await submit();
    const start = { agent: 'claude', model: 'opus', effort: null, rules: [{ tag: 'neon', agent: 'agy', model: 'gemini-4-neon-high', effort: null }], skipPermissions: true };
    expect(sent('backlog:addSource').at(-1)).toMatchObject(start);
    const source = { id: 'src_2', kind: 'worktrack', project: APP, projectName: 'app', settings: { workspace: 'beta' }, ...start };
    await answer('backlog:addSource', { source });
    expect(words(one('work-source'))).toContain('New ones run with Claude, opus');
    expect(words(one('work-source-rules'))).toBe('Tagged neon: Antigravity, gemini-4-neon-high. Antigravity asks only before risky commands, in a worktree of its own');

    // Changed later, with what it has filled in.
    await click(one('work-source-change'));
    expect(one('source-rule')!.querySelector('input')!.value).toBe('neon');
    await click(one('source-skip'));
    await click(one('work-source-form')!.querySelector('button[type="submit"]'));
    expect(sent('backlog:updateSource').at(-1)).toMatchObject({ id: 'src_2', ...start, skipPermissions: false });
    await answer('backlog:updateSource', { source: { ...source, skipPermissions: false } });
    expect(one('work-source-form')).toBeNull();
    expect(words(one('work-source-rules'))).toContain('Antigravity asks for permission');
  });

  it('keeps what is filled in when the host goes away, and says so when it is sent', async () => {
    await seed([]);
    await answer('backlog:listSources', { sources: [], kinds: [TRACKER] });
    mounted.push(mount(WorkSources, { target: host, props: { queues: [{ hostKey: 'local', project: APP }], name: 'app', now: NOW } }) as Record<string, unknown>);
    await settle();
    await click(one('work-source-add'));
    await type(one('work-source-form')!.querySelector('input')!, 'beta');
    backlogStore.reset();
    await settle();
    const form = one('work-source-form')!;
    expect(form.querySelector('input')!.value).toBe('beta');
    await click(form.querySelector('button[type="submit"]'));
    expect(words(one('work-sources')!.querySelector('[role="alert"]'))).toBe('The backlog on this PC cannot be reached now. What you filled in stays here.');
    expect(sent('backlog:addSource')).toEqual([]);
  });

  it('on Next days: shows one of a project its host no longer lists, where it can be stopped', async () => {
    await seed([]);
    const source = (id: string, project: string) => ({ id, kind: 'worktrack', project, projectName: 'orchard', settings: { workspace: id }, agent: 'claude', status: {} });
    await answer('backlog:listSources', { sources: [source('a', APP), source('b', 'origin:github.com/acme/gone')], kinds: [TRACKER] });
    await render();
    expect(document.querySelectorAll('[data-testid="work-source"]')).toHaveLength(1);
    expect(words(one('work-source'))).toContain('orchard Worktrack, workspace b, on this PC');
    expect(one('work-source-add')).toBeNull();
    await click(one('work-source')!.querySelector('button'));
    expect(sent('backlog:removeSource').at(-1)).toMatchObject({ id: 'b' });
  });
});
