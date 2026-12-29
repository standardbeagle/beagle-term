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


/** The planning pages on the phone: the ways between them, what they open there, and which hosts they ask. */
const { world } = vi.hoisted(() => ({
  world: { asked: [] as Array<{ type: string; payload: Record<string, unknown> }>, answer: null as null | ((type: string, payload: Record<string, unknown>) => unknown) }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push({ type, payload });
    try { return { ok: true, value: world.answer!(type, payload) }; } catch (error) { return { ok: false, error }; }
  }
}));

import { flushSync, mount, tick, unmount } from 'svelte';
import PlanScreen from './PlanScreen.svelte';
import { ORCHARD, TIDEPOOL, scenes, answerPlan, summaryFor, summaryOf } from '$lib/components/plan/plan-fixtures';
import { addWork } from '$lib/stores/add-work.svelte';
import { hostRoutes, type LinkedHost } from '$lib/stores/host-routes';
import { planAccess } from '$lib/stores/plan-access.svelte';
import { planShell } from '$lib/stores/plan-shell';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
import type { Post } from '$lib/stores/post-model';
import type { PlanAttentionItem } from '$lib/utils/project-plan';
import type { LinkStatus, MobileTransport } from '../transport';
import type { RemoteHost } from '../mobile-inbox.svelte';
import { updateHolds } from '../update-holds';

const CELLAR = 'dev@cellar:22';
const remote = (state: RemoteHost['state']): RemoteHost =>
  ({ sessionManagerId: `host:${CELLAR}`, connectionKey: CELLAR, hostLabel: 'cellar', computerName: null, state, why: null });

let hosts = $state.raw<RemoteHost[]>([]);
const opened: string[] = [];
const rows: string[] = [];
const messages: unknown[] = [];
let link: ((status: LinkStatus, reconnected: boolean) => void) | null = null;
let mayMove = true;
let rounds: Post[] = [];
const transport = {
  scopes: async () => { planAccess.ofDevice(mayMove); return []; },
  onLink: (h: typeof link) => { link = h; return () => { if (link === h) link = null; }; }
} as unknown as MobileTransport;

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = (name: string) => document.querySelector<HTMLElement>(`[data-testid="${name}"]`);
const tab = (name: string) => document.querySelector<HTMLButtonElement>(`[data-testid="mobile-plan-tabs"] [data-page="${name}"]`)!;
async function settle() { for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(offline = false) {
  const places = { get remoteHosts() { return hosts; }, open: (id: string) => { opened.push(id); return id !== 'gone'; }, promptCache: () => undefined, planRound: (hostKey: string, itemId: string) => rounds.find((p) => p.hostKey === hostKey && p.itemId === itemId) };
  page = mount(PlanScreen, { target: host, props: { places, transport, offline, showRow: (ref: string) => rows.includes(ref), showMessages: (at: unknown) => { messages.push(at); } } });
  await settle();
}

beforeEach(() => {
  host = document.body.appendChild(document.createElement('div'));
  world.asked = [];
  world.answer = (type, payload) => answerPlan(scenes.busyLine(), type, payload);
  hosts = [];
  opened.length = rows.length = messages.length = 0;
  mayMove = true;
  rounds = [];
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planView.close();
  addWork.prompt = '';
  planAccess.reset();
  projectPlanStore.reset();
  projectSummaryStore.reset();
  host.remove();
});

describe('the planning pages on the phone', () => {
  it('has the three pages under the thumb and says which one is open', async () => {
    planView.open('overview');
    await show();
    expect(tab('overview').getAttribute('aria-current')).toBe('page');
    tab('days').click();
    await settle();
    expect(planView.page).toBe('days');
    expect(tab('days').getAttribute('aria-current')).toBe('page');
    expect(one('work-running')).not.toBeNull();
    tab('project').click();
    await settle();
    expect(planView.page).toBe('project');
    const first = planView.projectKey;
    expect(first).not.toBeNull();
    // "One project" goes back to the one that was looked at.
    tab('overview').click();
    await settle();
    tab('project').click();
    expect(planView.projectKey).toBe(first);
  });

  it('reaches a project that only the summary knows, and does not ask for the summary while the overview has them all', async () => {
    const asks = () => world.asked.filter((a) => a.type === 'project:summary').length;
    const answer = (scene: ReturnType<typeof scenes.normal>, failed: boolean) => {
      const summary = summaryOf(scenes.normal());
      world.answer = (type, payload) => {
        if (type === 'project:summary') return summaryFor(summary, payload);
        if (failed && type === 'plan:overview') throw Object.assign(new Error('The computer did not answer in time'), { code: 'timeout' });
        return answerPlan(scene, type, payload);
      };
    };
    answer(scenes.normal(), false);
    planView.open('days');
    await show();
    expect(tab('project').disabled).toBe(false);
    expect(asks()).toBe(0);
    await unmount(page!);
    projectPlanStore.reset();

    // The overview could not be read at all.
    answer(scenes.normal(), true);
    await show();
    expect(asks()).toBeGreaterThan(0);
    expect(tab('project').disabled).toBe(false);
    tab('project').click();
    await settle();
    expect(planView.projectKey).not.toBeNull();
    expect(document.querySelector('[data-testid="project-not-here"]')).toBeNull();
    const picks = [...document.querySelectorAll<HTMLOptionElement>('[data-testid="project-picker"] option')].map((x) => x.value);
    expect(picks).toEqual(expect.arrayContaining([ORCHARD, TIDEPOOL]));
  });

  it('opens a project’s messages on the host that has the most unread', async () => {
    const summary = summaryOf(scenes.normal()) as { hosts: Array<{ hostKey: string; summary: { projects: Array<{ key: string; counts: Record<string, number> }> } }> };
    const here = summary.hosts.filter((h) => h.summary.projects.some((p) => p.key === ORCHARD));
    here.at(-1)!.summary.projects.find((p) => p.key === ORCHARD)!.counts.unreadNotices = 2;
    world.answer = (type, payload) => (type === 'project:summary' ? summaryFor(summary, payload) : answerPlan(scenes.normal(), type, payload));
    planView.open('project', { projectKey: ORCHARD });
    await show();
    const line = [...document.querySelectorAll<HTMLButtonElement>('[data-testid="project-counts"] button')].find((b) => /notice/.test(b.textContent!))!;
    line.click();
    expect(messages).toEqual([{ hostKey: here.at(-1)!.hostKey, key: ORCHARD, name: 'orchard-api' }]);
    // The sheet lies over the page, which is there again when it is closed.
    expect(planView.isOpen).toBe(true);
  });

  it('asks again with every page what the device may do', async () => {
    planView.open('days');
    await show();
    expect(planAccess.mayMove).toBe(true);
    expect(planAccess.mayManage).toBe(false);
    mayMove = false;
    tab('overview').click();
    await settle();
    expect(planAccess.mayMove).toBe(false);
  });

  it('says that what is shown was read earlier while the computer is away', async () => {
    planView.open('days');
    await show(true);
    expect(document.querySelector('[role="status"]')?.textContent).toContain('last read');
  });

  it('tells the stores which hosts can be asked, as they come, go and come back', async () => {
    planView.open('days');
    await show();
    const seen: string[] = [];
    const off = [
      hostRoutes.onLinked((h: LinkedHost) => seen.push(`+${h.connectionKey} ${h.sessionManagerId ?? '-'}`)),
      hostRoutes.onGone((key) => seen.push(`-${key}`))
    ];
    expect(seen).toEqual(['+local -']);
    hosts = [remote('online')];
    await settle();
    expect(hostRoutes.reaches(CELLAR)).toBe(true);
    expect(hostRoutes.keyOf(`host:${CELLAR}`)).toBe(CELLAR);
    expect(hostRoutes.keyOf('sm-1')).toBe('local');
    expect(hostRoutes.keyOf(undefined)).toBeUndefined();
    hosts = [remote('offline')];
    await settle();
    expect(hostRoutes.reaches(CELLAR)).toBe(false);
    expect(seen).toEqual(['+local -', `+${CELLAR} host:${CELLAR}`, `-${CELLAR}`]);
    // What was pushed while the socket was down is lost, so each is listed again.
    link!('connected', true);
    expect(seen.at(-1)).toBe('+local -');
    expect(seen).toHaveLength(4);
    for (const stop of off) stop();
  });

  it('opens a terminal and a question where the phone has them, and says so when it has not', async () => {
    planView.open('days');
    await show();
    expect(await planShell.openTerminal('p-1')).toBeNull();
    expect(await planShell.openTerminal('gone')).toContain('does not list that terminal');
    expect(await planShell.openWebPage('javascript:alert(1)')).toContain('not a web address');
    const ask = { surfaceId: 's', noticeId: 'n-1', url: null, number: null, kind: 'question', owner: { processId: 'p-2' } } as unknown as PlanAttentionItem;
    expect(await planShell.openAttention(ask)).toBeNull();
    expect(opened).toEqual(['p-1', 'gone', 'p-2']);
    expect(planView.isOpen).toBe(true);
    rows.push('post:n-1');
    expect(await planShell.openAttention(ask)).toBeNull();
    expect(planView.isOpen).toBe(false);
  });

  it('opens a plan\'s question in the inbox, or among the messages when it was cleared there', async () => {
    planView.open('days');
    await show();
    expect(await planShell.openPlanQuestion('local', 'e1')).toContain('has not come through');
    rounds = [{ id: 'r1', hostKey: 'local', itemId: 'e1', projectKey: ORCHARD, projectName: 'orchard-api' } as Post];
    expect(await planShell.openPlanQuestion('local', 'e1')).toBeNull();
    expect(messages).toEqual([{ hostKey: 'local', key: ORCHARD, name: 'orchard-api' }]);
    rows.push('post:r1');
    planView.open('days');
    expect(await planShell.openPlanQuestion('local', 'e1')).toBeNull();
    expect(messages).toHaveLength(1);
    expect(planView.isOpen).toBe(false);
  });

  it('holds an app update back while the Add work form has text, also when it is closed', async () => {
    planView.open('days');
    await show();
    const before = updateHolds();
    addWork.prompt = 'Fix the import';
    flushSync();
    expect(updateHolds()).toBe(before + 1);
    addWork.prompt = '';
    flushSync();
    expect(updateHolds()).toBe(before);
  });
});
