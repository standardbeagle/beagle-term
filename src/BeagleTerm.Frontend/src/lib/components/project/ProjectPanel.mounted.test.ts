// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL components against a typed reply; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { asked, answers } = vi.hoisted(() => ({
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, (payload: Record<string, unknown>) => Promise<unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))(payload);
  }
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import ProjectPanel from './ProjectPanel.svelte';
import { askNavView } from '$lib/stores/view-nav';
import ProjectDockLines from './ProjectDockLines.svelte';
import ProjectPromptsSection from './ProjectPromptsSection.svelte';
import ProjectResourcesSection from './ProjectResourcesSection.svelte';
import { fixtureReply, NOW } from './project-fixtures';
import { projectWithTerminal, projectPanel, projectSummaryStore } from '$lib/stores/project-summary.svelte';
import { mergeProjects, parseSummaryHosts } from '$lib/utils/project-summary';
import { uiActionsStore } from '$lib/stores/ui-actions.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

const settle = async () => {
  for (let i = 0; i < 4; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  }
};

const all = (sel: string) => [...host!.querySelectorAll<HTMLElement>(sel)];
function q<T extends Element = HTMLElement>(sel: string): T {
  const el = host!.querySelector<T>(sel);
  if (!el) throw new Error(`no ${sel}`);
  return el;
}

/** A detail ask answers with the asked host's part only, as the backend does. */
function detailAnswer(payload: Record<string, unknown>) {
  const reply = fixtureReply();
  const hosts = payload.hostKey ? reply.hosts.filter((h) => h.hostKey === payload.hostKey) : reply.hosts;
  return Promise.resolve({ ok: true, value: { hosts } });
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: NOW });
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  answers['project:summary'] = detailAnswer;
  projectSummaryStore.reset();
  projectPanel.close();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  vi.useRealTimers();
});

describe('ProjectDockLines', () => {
  it('draws a line per project with its ring, host, badges and sparkline, and opens the panel on a click', () => {
    const onOpen = vi.fn();
    render(ProjectDockLines, { projects: mergeProjects(parseSummaryHosts(fixtureReply())), onOpen });
    const lines = all('[data-testid="dock-project-line"]');
    expect(lines.map((l) => l.dataset.key)).toEqual(['origin:github.com/acme/web', 'local:local|/w/api']);
    expect(lines[0].dataset.state).toBe('needs-input');
    expect(lines[1].dataset.state).toBe('ready');
    expect(lines[0].querySelector('.host')?.textContent).toContain('Ubuntu');
    expect([...lines[0].querySelectorAll<HTMLElement>('[data-badge]')].map((b) => b.dataset.badge))
      .toEqual(['waiting', 'notices', 'agents', 'running', 'failed']);
    expect(lines[0].querySelectorAll('[data-testid="project-run-sparkline"] rect')).toHaveLength(4);
    expect(lines[0].getAttribute('aria-label')).toContain('Needs you');
    lines[0].click();
    expect(onOpen).toHaveBeenCalledWith('origin:github.com/acme/web');
  });

  it('folds lines past the limit behind "N more"', () => {
    render(ProjectDockLines, { projects: mergeProjects(parseSummaryHosts(fixtureReply())), onOpen: vi.fn(), limit: 1 });
    expect(all('[data-testid="dock-project-line"]')).toHaveLength(1);
    q('[data-testid="dock-projects-more"]').click();
    flushSync();
    expect(all('[data-testid="dock-project-line"]')).toHaveLength(2);
  });
});

describe('ProjectPanel', () => {
  it('asks each host the project lives on for it in detail, and draws all six sections from the merge', async () => {
    projectSummaryStore.apply(parseSummaryHosts(fixtureReply()));
    render(ProjectPanel, { projectKey: 'origin:github.com/acme/web', onClose: vi.fn() });
    await settle();

    const details = asked.filter((a) => a.type === 'project:summary' && a.payload.hostKey);
    expect(details.map((a) => [a.payload.hostKey, a.payload.key])).toEqual([
      ['local', 'origin:github.com/acme/web'], ['wsl:Ubuntu', 'origin:github.com/acme/web']
    ]);
    expect(q('#project-panel-title').textContent).toBe('web');
    expect(all('section h3').map((h) => h.textContent)).toEqual(['Timing', 'Agents', 'Resources', 'Tests & Builds', 'Features', 'Prompts']);
    expect(q('[data-testid="project-needs-input"]').textContent).toContain('now, for 4m');
    expect(all('[data-testid="project-terminal"]').map((t) => t.dataset.processId)).toEqual(['claude-1', 'sh-1', 'codex-1']);
    expect(all('[data-testid="project-resource-row"]')).toHaveLength(3);
    expect(q('[data-testid="project-trend"]').dataset.direction).toBe('improving');
    expect(q('[data-testid="project-flaky"]').textContent).toContain('Login.retries');
    expect(all('[data-testid="project-feature"]').map((f) => f.textContent)).toEqual(
      [expect.stringContaining('fix login'), expect.stringContaining('worktree')]);
    expect(all('[data-testid="project-turn"]').map((t) => t.dataset.turnId)).toEqual(['turn-2', 'turn-1']);
  });

  it('offers the project\'s actions at its root and a linked worktree\'s on its row, as each host says, and runs one there', async () => {
    uiActionsStore.reset();
    const newAgent = { id: 'new-agent', title: 'New agent here', targets: ['project', 'folder'], when: 'any', source: 'bundled' };
    const removeWt = { id: 'remove-worktree', title: 'Remove this worktree', targets: ['worktree'], when: 'worktree', source: 'bundled' };
    uiActionsStore.changed({ sessionManagerId: 'host:local', daemonInstanceId: 'd1', actions: [newAgent, removeWt] });
    uiActionsStore.changed({ sessionManagerId: 'host:wsl:Ubuntu', daemonInstanceId: 'd2', actions: [newAgent, removeWt] });
    answers['action:list'] = async (p) => ({ ok: true, value: { daemonInstanceId: 'x', actions: [
      { ...newAgent, applicable: p.target === 'project' }, { ...removeWt, applicable: p.target === 'worktree' }
    ] } });
    answers['action:run'] = async () => ({ ok: true, value: { runId: 'r1', processId: 'p1' } });
    projectSummaryStore.apply(parseSummaryHosts(fixtureReply()));
    render(ProjectPanel, { projectKey: 'origin:github.com/acme/web', onClose: vi.fn() });
    await settle();

    const lists = asked.filter((a) => a.type === 'action:list').map((a) => [a.payload.sessionManagerId, a.payload.target, a.payload.path]);
    // This computer's part is rooted at its main tree; the WSL part stands only in a linked worktree, so it has no root.
    expect(lists).toEqual(expect.arrayContaining([['host:local', 'project', '/w/web'], ['host:wsl:Ubuntu', 'worktree', '/home/u/web-wt']]));
    expect(lists).toHaveLength(2);
    expect(all('[data-testid="project-panel-actions"] [data-testid="ui-action-button"]').map((b) => b.textContent)).toEqual(['New agent here']);
    const rows = all('[data-testid="project-feature"]');
    expect(rows[0].querySelector('[data-testid="ui-action-button"]')).toBeNull();
    const remove = rows[1].querySelector<HTMLButtonElement>('[data-testid="ui-action-button"]')!;
    expect(remove.textContent).toBe('Remove this worktree');
    remove.click();
    await settle();
    expect(asked.filter((a) => a.type === 'action:run').map((a) => a.payload)).toEqual([
      expect.objectContaining({ sessionManagerId: 'host:wsl:Ubuntu', id: 'remove-worktree', context: expect.objectContaining({ path: '/home/u/web-wt' }) })
    ]);
    uiActionsStore.reset();
  });

  it('closes on Esc and on the backdrop', async () => {
    projectSummaryStore.apply(parseSummaryHosts(fixtureReply()));
    const onClose = vi.fn();
    render(ProjectPanel, { projectKey: 'origin:github.com/acme/web', onClose });
    await settle();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    q<HTMLElement>('.backdrop').click();
    expect(onClose).toHaveBeenCalledTimes(2);
  });

  it('says so when no host has the project', async () => {
    answers['project:summary'] = async () => ({ ok: true, value: { hosts: [] } });
    render(ProjectPanel, { projectKey: 'origin:gone', onClose: vi.fn() });
    await settle();
    expect(q('[data-testid="project-panel-empty"]').textContent).toContain('nothing running');
  });
});

describe('ProjectPromptsSection', () => {
  const web = () => mergeProjects(parseSummaryHosts(fixtureReply()))[0];

  it('expands a prompt into its output summary and jumps to its terminal', () => {
    const onFocusTerminal = vi.fn(() => false);
    render(ProjectPromptsSection, { project: web(), now: NOW, onFocusTerminal });
    const turn1 = all('[data-testid="project-turn"]')[1];
    expect(turn1.textContent).toContain('fix the login bug');
    expect(turn1.querySelector('[data-testid="project-turn-detail"]')).toBeNull();
    turn1.querySelector<HTMLButtonElement>('button.head')!.click();
    flushSync();
    const detail = q('[data-testid="project-turn-detail"]');
    expect(detail.textContent).toContain('/w/web/login.ts');
    expect(detail.textContent).toContain('test (vitest) failed 38/40');
    expect(detail.textContent).toContain('op-9');
    expect(detail.textContent).toContain('took 6m');
    detail.querySelector<HTMLButtonElement>('button.act')!.click();
    flushSync();
    expect(onFocusTerminal).toHaveBeenCalledWith('claude-1', 'local');
    expect(detail.textContent).toContain('not on a desktop in this window');
  });

  it('says a prompt was withheld rather than showing nothing', () => {
    render(ProjectPromptsSection, { project: mergeProjects(parseSummaryHosts(fixtureReply({ prompts: false })))[0], now: NOW });
    expect(host!.textContent).toContain('Prompt text is shown only in the BeagleTerm window');
    expect(all('[data-testid="project-turn"]')[0].textContent).toContain('(prompt not shown)');
  });
});

describe('ProjectResourcesSection', () => {
  it('shows a dash for what a host could not measure, never a zero', () => {
    const api = mergeProjects(parseSummaryHosts(fixtureReply()))[1];
    render(ProjectResourcesSection, { project: api });
    expect(host!.textContent).toContain('could not read');
  });
});

describe('ProjectPanel from the keyboard', () => {
  const heading = () => document.activeElement?.querySelector('h3')?.textContent ?? null;
  const open = async (onFocusTerminal = vi.fn(() => true)) => {
    projectSummaryStore.apply(parseSummaryHosts(fixtureReply()));
    const onClose = vi.fn();
    render(ProjectPanel, { projectKey: 'origin:github.com/acme/web', onClose, onFocusTerminal });
    await settle();
    return { onClose, onFocusTerminal };
  };

  it('moves between its sections and stops at the ends', async () => {
    await open();
    await askNavView('project', 'nextSection');
    expect(heading()).toBe('Timing');
    expect(await askNavView('project', 'prevSection')).toBe('This is the first section');
    for (let i = 0; i < 5; i++) await askNavView('project', 'nextSection');
    expect(heading()).toBe('Prompts');
    expect(await askNavView('project', 'nextSection')).toBe('This is the last section');
  });

  it('goes to the terminal of the row the keyboard is on, else to its first', async () => {
    const { onFocusTerminal } = await open();
    await askNavView('project', 'terminal');
    expect(onFocusTerminal).toHaveBeenLastCalledWith('claude-1', expect.any(String));
    q<HTMLButtonElement>('[data-testid="project-terminal"][data-process-id="codex-1"] button').focus();
    await askNavView('project', 'terminal');
    expect(onFocusTerminal).toHaveBeenLastCalledWith('codex-1', expect.any(String));
  });

  it('says when no desktop here shows its terminals', async () => {
    await open(vi.fn(() => false));
    expect(await askNavView('project', 'terminal')).toBe('Its terminal is not on a desktop in this window');
  });

  it('the Esc that put the leader menu away does not close it', async () => {
    const { onClose } = await open();
    const taken = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    taken.preventDefault();
    window.dispatchEvent(taken);
    expect(onClose).not.toHaveBeenCalled();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});

describe('stepping through projects', () => {
  it('follows the lists\' order and stops at the ends', () => {
    projectSummaryStore.apply(parseSummaryHosts(fixtureReply()));
    const [first, last] = projectSummaryStore.projects.map((p) => p.key);
    projectPanel.open(first);
    expect(projectPanel.step(-1)).toBe(false);
    expect(projectPanel.step(1)).toBe(true);
    expect(projectPanel.key).toBe(last);
    expect(projectPanel.step(1)).toBe(false);
    projectPanel.close();
    expect(projectPanel.last).toBe(last);
    expect(projectWithTerminal((id) => id === 'claude-1')).toBe('origin:github.com/acme/web');
    expect(projectWithTerminal((id) => id === 'nobody')).toBeNull();
  });
});
