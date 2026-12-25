// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: vi.fn(),
  isConnected: () => true, onMessage: () => () => {},
  getConnectionStatus: () => 'connected'
}));

import { NAV_GROUPS, navCommandHits } from './leader-entry';
import { layoutTree } from '$lib/leader/assign';
import { contributedRun, leaderGroups } from '$lib/leader/tree';
import { addWork } from '$lib/stores/add-work.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectPanel, projectSummaryStore } from '$lib/stores/project-summary.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import type { ProjectView } from '$lib/types/project-summary';
import { askNavView, registerNavView, stepIndex } from '$lib/stores/view-nav';

const flush = () => new Promise((r) => setTimeout(r, 0));

beforeEach(() => { railStore.reset(); planView.close(); addWork.close(); });

describe('the inbox, backlog and project commands', () => {
  it('are in the leader tree with their own ids, and each can run', () => {
    const ids = leaderGroups().flatMap((g) => g.items.map((i) => i.id));
    expect(new Set(ids).size).toBe(ids.length);
    for (const g of NAV_GROUPS) for (const i of g.items) {
      expect(ids).toContain(i.id);
      expect(contributedRun(i.id)).toBeTypeOf('function');
    }
  });

  it('leave every built-in key at the top level where it was', () => {
    const mine = new Set(NAV_GROUPS.map((g) => g.id));
    const layout = (own: boolean) => layoutTree({ groups: leaderGroups().filter((g) => own || !mine.has(g.id)) });
    const theirs = (own: boolean) => layout(own).root.entries
      .map((e) => [e.code, e.kind === 'group' ? e.group.id : e.leaf.id] as const)
      .filter(([, id]) => !mine.has(id));
    expect(theirs(true)).toEqual(theirs(false));
    // Every one of ours has a key: none is left to Go to alone.
    const ours = layout(true).root.entries.flatMap((e) => (e.kind === 'group' && mine.has(e.group.id) ? [e] : []));
    expect(ours.map((e) => e.group.entries.length)).toEqual(ours.map((e) => NAV_GROUPS.find((g) => g.id === e.group.id)!.items.length));
  });

  it('are found in Go to by their plain names', () => {
    expect(navCommandHits('inbox next').map((h) => h.key)).toEqual(['inbox:next', 'inbox:next-needing']);
    expect(navCommandHits('project details')[0].key).toBe('project:open');
    expect(navCommandHits('')).toEqual([]);
  });

  it('stay on a project\'s page, which has its backlog, and add work from anywhere without a page', async () => {
    contributedRun('backlog:add')!();
    expect(addWork.isOpen).toBe(true);
    expect(planView.isOpen).toBe(false);
    const off = registerNavView('backlog', { next: () => null });
    planView.open('project', { projectKey: 'k' });
    contributedRun('backlog:next')!();
    await flush();
    expect(planView.page).toBe('project');
    planView.open('overview');
    contributedRun('backlog:next')!();
    await flush();
    expect(planView.page).toBe('days');
    off();
  });

  it('show the view, remember where the keyboard was, and say what the view answers', async () => {
    const from = document.createElement('textarea');
    document.body.append(from);
    from.focus();
    const next = vi.fn(() => 'This is the last item');
    const off = registerNavView('backlog', { next });
    const toast = vi.spyOn(notificationStore, 'showToast');
    contributedRun('backlog:next')!();
    await flush();
    expect(planView.page).toBe('days');
    expect(next).toHaveBeenCalledWith({ fromSearch: false });
    expect(toast).toHaveBeenCalledWith('This is the last item', '', 'info');
    toast.mockRestore();
    // The next command comes from the page itself: Esc still goes back to where the user came from.
    const list = document.body.appendChild(document.createElement('div'));
    list.tabIndex = -1;
    list.focus();
    contributedRun('backlog:next')!();
    await flush();
    expect(planView.cameFrom).toBe(from);
    list.remove();
    off();
    from.remove();
  });
});

describe('the project commands', () => {
  const project = (key: string) => ({ key, name: key, terminals: [], parts: [] }) as unknown as ProjectView;
  const run = async (id: string) => { contributedRun(id)!(); await flush(); await flush(); };
  let known: ProjectView[] = [];

  beforeEach(() => {
    known = [project('a'), project('b')];
    vi.spyOn(projectSummaryStore, 'refresh').mockResolvedValue();
    vi.spyOn(projectSummaryStore, 'projects', 'get').mockImplementation(() => known);
    vi.spyOn(notificationStore, 'showToast');
  });
  afterEach(() => { vi.restoreAllMocks(); });

  it('open the page, not the panel, and go back to the project shown last', async () => {
    await run('project:open');
    expect(planView.page).toBe('project');
    expect(projectPanel.isOpen).toBe(false);
    expect(notificationStore.showToast).toHaveBeenCalledWith('No project is known for this terminal: showing another one', '', 'info');
    planView.open('project', { projectKey: 'b' });
    planView.close();
    vi.spyOn(projectSummaryStore, 'byKey').mockImplementation((key) => known.find((p) => p.key === key));
    await run('project:open');
    expect(planView.projectKey).toBe('b');
  });

  it('ask the page that is open for the step, and say what it answers', async () => {
    const asked: string[] = [];
    const says = (name: string) => () => { asked.push(name); return name === 'nextProject' ? 'This is the last project' : null; };
    const off = registerNavView('project', Object.fromEntries(['nextProject', 'prevProject', 'nextSection', 'prevSection', 'terminal'].map((n) => [n, says(n)])));
    planView.open('project', { projectKey: 'a' });
    for (const id of ['next', 'prev', 'next-section', 'prev-section', 'terminal']) await run(`project:${id}`);
    expect(asked).toEqual(['nextProject', 'prevProject', 'nextSection', 'prevSection', 'terminal']);
    expect(notificationStore.showToast).toHaveBeenCalledWith('This is the last project', '', 'info');
    off();
  });

  it('say when no host has a project, and open nothing', async () => {
    known = [];
    await run('project:open');
    expect(planView.isOpen).toBe(false);
    expect(notificationStore.showToast).toHaveBeenCalledWith('No project has anything running now', '', 'info');
  });
});

describe('asking a view', () => {
  it('waits for one that is still being mounted', async () => {
    const asked = askNavView('projects', 'open');
    const off = registerNavView('projects', { open: () => 'here' });
    expect(await asked).toBe('here');
    off();
  });

  it('an earlier mount going away does not remove the later one', async () => {
    const first = registerNavView('projects', { open: () => 'first' });
    const second = registerNavView('projects', { open: () => 'second' });
    first();
    expect(await askNavView('projects', 'open')).toBe('second');
    second();
  });

  it('steps from nothing to an end, and never past one', () => {
    expect([stepIndex(-1, 1, 3), stepIndex(-1, -1, 3), stepIndex(2, 1, 3), stepIndex(0, -1, 3), stepIndex(0, 1, 0)])
      .toEqual([0, 2, null, null, null]);
  });
});
