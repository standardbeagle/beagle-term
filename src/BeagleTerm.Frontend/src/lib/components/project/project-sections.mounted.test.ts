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

// Where a terminal is, and putting it on a desktop, is show-terminal.test.ts's; here only what a section asks and says.
const { where } = vi.hoisted(() => ({ where: { place: null as string | null, on: null as string | null, reason: 'No desktop here shows it.' } }));
vi.mock('$lib/stores/show-terminal', () => ({
  pressShowTerminal: async (_id: string, show: () => boolean) => (show() ? null : where.reason),
  wouldPlaceOn: () => where.place,
  shownOn: () => where.on
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import ProjectMore from '../plan/ProjectMore.svelte';
import '$lib/stores/plan-shell-window';
import ProjectDockLines from './ProjectDockLines.svelte';
import ProjectPromptsSection from './ProjectPromptsSection.svelte';
import ProjectResourcesSection from './ProjectResourcesSection.svelte';
import { fixtureReply, NOW } from './project-fixtures';
import { projectWithTerminal, projectSummaryStore } from '$lib/stores/project-summary.svelte';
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
function detailAnswer(payload: Record<string, unknown>, reply = fixtureReply()) {
  const hosts = payload.hostKey ? reply.hosts.filter((h) => h.hostKey === payload.hostKey) : reply.hosts;
  return Promise.resolve({ ok: true, value: { hosts } });
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: NOW });
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  answers['project:summary'] = detailAnswer;
  projectSummaryStore.reset();
  where.place = where.on = null;
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  vi.useRealTimers();
});

describe('ProjectDockLines', () => {
  it('draws a line per project with its ring, host, badges and sparkline, and opens the project on a click', () => {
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
    expect(lines[0].getAttribute('aria-label')).toContain('Needs you, Trust this folder?');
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

describe('ProjectMore', () => {
  const open = (reply = fixtureReply()) => {
    answers['project:summary'] = (payload) => detailAnswer(payload, reply);
    projectSummaryStore.apply(parseSummaryHosts(reply));
    render(ProjectMore, { view: projectSummaryStore.byKey('origin:github.com/acme/web')!, now: NOW });
    return settle();
  };

  it('asks each host the project lives on for it in detail, and draws every section from the merge', async () => {
    await open();
    expect(asked.filter((a) => a.type === 'project:summary').map((a) => [a.payload.hostKey, a.payload.key])).toEqual([
      ['local', 'origin:github.com/acme/web'], ['wsl:Ubuntu', 'origin:github.com/acme/web']
    ]);
    expect(all('section h3').map((h) => h.textContent)).toEqual(['Prompts', 'Each check in full', 'Folders and branches', 'Time', 'Resources']);
    expect(all('[data-testid="project-resource-row"]')).toHaveLength(3);
    expect(q('[data-testid="project-trend"]').dataset.direction).toBe('improving');
    expect(q('[data-testid="project-flaky"]').textContent).toContain('Login.retries');
    expect(all('[data-testid="project-feature"]').map((f) => f.textContent)).toEqual(
      [expect.stringContaining('fix login'), expect.stringContaining('worktree')]);
    expect(all('[data-testid="project-turn"]').map((t) => t.dataset.turnId)).toEqual(['turn-2', 'turn-1']);
  });

  it('lists the same check of two hosts twice, each with its host', async () => {
    const reply = fixtureReply();
    const { recent, trends, flaky } = reply.hosts[0].summary!.projects[0].checks;
    Object.assign(reply.hosts[1].summary!.projects[0].checks, { recent: recent.slice(1, 2), trends, flaky });
    await open(reply);
    expect(all('[data-testid="project-trend"] .what').map((t) => t.textContent!.replace(/\s+/g, ' ').trim())).toEqual(['test (vitest)', expect.stringMatching(/^test \(vitest\) .*Ubuntu/)]);
    expect(all('[data-testid="project-flaky"]').map((f) => f.textContent!.includes('Ubuntu'))).toEqual([false, true]);
    expect(all('[data-testid="project-run"]').filter((r) => r.dataset.runId === 'r2').map((r) => r.textContent!.includes('Ubuntu'))).toEqual([false, true]);
  });

  it('offers a linked worktree\'s actions on its row, as its host says, and runs one there', async () => {
    uiActionsStore.reset();
    const removeWt = { id: 'remove-worktree', title: 'Remove this worktree', targets: ['worktree'], when: 'worktree', source: 'bundled' };
    for (const [host, daemon] of [['local', 'd1'], ['wsl:Ubuntu', 'd2']]) {
      uiActionsStore.changed({ sessionManagerId: `host:${host}`, daemonInstanceId: daemon, actions: [removeWt] });
    }
    answers['action:list'] = async (p) => ({ ok: true, value: { daemonInstanceId: 'x', actions: [{ ...removeWt, applicable: p.target === 'worktree' }] } });
    answers['action:run'] = async () => ({ ok: true, value: { runId: 'r1', processId: 'p1' } });
    await open();

    expect(asked.filter((a) => a.type === 'action:list').map((a) => [a.payload.sessionManagerId, a.payload.target, a.payload.path]))
      .toEqual([['host:wsl:Ubuntu', 'worktree', '/home/u/web-wt']]);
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
});

describe('ProjectPromptsSection', () => {
  const web = () => mergeProjects(parseSummaryHosts(fixtureReply()))[0];

  it('expands a prompt into its output summary and jumps to its terminal', async () => {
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
    detail.querySelector<HTMLButtonElement>('[data-testid="show-terminal"]')!.click();
    await settle();
    expect(onFocusTerminal).toHaveBeenCalledWith('claude-1', 'local');
    expect(detail.textContent).toContain('No desktop here shows it.');
  });

  it('names the host that sent no text of its prompts, on any device, and no host that did', () => {
    const reply = fixtureReply();
    reply.hosts[1].summary!.promptsShown = false;
    reply.hosts[1].summary!.projects[0].turns = [{ ...reply.hosts[0].summary!.projects[0].turns[0], id: 'turn-9', prompt: null }] as never;
    render(ProjectPromptsSection, { project: mergeProjects(parseSummaryHosts(reply))[0], now: NOW });
    expect(q('[data-testid="project-prompts-held"]').textContent).toBe('Ubuntu did not send the text of its prompts.');
  });

  it('says a prompt was withheld rather than showing nothing', () => {
    render(ProjectPromptsSection, { project: mergeProjects(parseSummaryHosts(fixtureReply({ prompts: false })))[0], now: NOW });
    expect(host!.textContent).toContain('This PC did not send the text of its prompts.');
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

describe('projectWithTerminal', () => {
  it('names the project a terminal belongs to, and none for an unknown one', () => {
    projectSummaryStore.apply(parseSummaryHosts(fixtureReply()));
    expect(projectWithTerminal((id) => id === 'claude-1')).toBe('origin:github.com/acme/web');
    expect(projectWithTerminal((id) => id === 'nobody')).toBeNull();
  });
});
