// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL row; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ activity: new Map<string, Record<string, unknown>>(), places: new Map<string, unknown>(), pending: true }));

vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: (id: string) => h.activity.get(id), notification: () => undefined, telemetryCell: () => undefined, nameOf: () => undefined, placeOf: (id: string) => h.places?.get(id), placesPending: () => h.pending }
}));
vi.mock('$lib/stores/interruptions.svelte', () => ({ interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {} } }));

import { mount, unmount, tick } from 'svelte';
import NodeRow from './NodeRow.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { RailNode } from '$lib/utils/rail-nodes';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const node = {
  kind: 'process', key: 'process:p2', desktopId: 'd1', hostKey: 'local', hostLabel: null,
  title: 'C:/Users/me/AppData/Local/Temp/fakes/claude.cmd', detail: 'C:/Users/me/AppData/Local/Temp/fakes/claude.cmd',
  status: 'quiet', facts: {}, project: { repoPath: null },
  activate: { to: 'process', desktopId: 'd1', processId: 'p2' },
  processId: 'p2', tile: true, activityId: 'd2'
} as unknown as RailNode;

const claude = {
  id: 'p2', name: node.title, type: 'pty', state: 'running', daemonProcessId: 'd2',
  command: 'C:/Users/me/AppData/Local/Temp/fakes/claude.cmd', startCwd: '/src/alpha-proj',
  startRepo: { state: 'repo', root: '/src/alpha-proj', mainRoot: '/src/alpha-proj', branch: 'feat/alpha' },
  startedAt: new Date(0).toISOString()
};

function render(over: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(NodeRow, {
    target: host,
    props: {
      node, now: Date.now(), tabStop: true, posinset: 1, setsize: 1, onActivate: () => {},
      processId: 'p2', processType: 'pty', process: claude, desktopName: 'Desktop 1',
      onPressDrag: () => {}, onContextMenu: () => {},
      ...over
    }
  } as never) as Record<string, unknown>;
}

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}

const row = () => host!.querySelector('[data-testid="process-row"]') as HTMLElement;
const tip = () => document.querySelector('[data-testid="dock-hover"]') as HTMLElement | null;
const enter = (el: Element) => el.dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'mouse' }));
const leave = (el: Element) => el.dispatchEvent(new PointerEvent('pointerleave', { pointerType: 'mouse' }));

beforeEach(() => { h.activity.clear(); h.places.clear(); h.pending = true; });

afterEach(() => {
  vi.useRealTimers();
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  document.querySelectorAll('[data-testid="dock-hover"]').forEach((n) => n.remove());
});

describe('NodeRow status badges', () => {
  it('shows what this terminal\'s program set, inert inside the treeitem and named in its label', async () => {
    render({ badges: [{ key: 'post', value: 'crossing-out', processId: 'd2' }, { key: 'mode', value: 'split', processId: 'd2' }] });
    await settle();
    expect([...row().querySelectorAll('[data-testid="activity-badge"]')].map((b) => b.textContent)).toEqual(['post=crossing-out', 'mode=split']);
    expect(row().querySelector('[data-testid="activity-badges"] button')).toBeNull();
    expect(row().getAttribute('aria-label')).toContain('post=crossing-out, mode=split');
  });

  it('has no badge line without any', async () => {
    render();
    await settle();
    expect(row().querySelector('[data-testid="activity-badges"]')).toBeNull();
  });
});

describe('NodeRow in a narrow list', () => {
  const line = { lead: 'standardbeagle-tools', leadIsProject: true, about: 'Fix the flaky login test', branch: null };
  const needs = { word: 'needs you', age: '4m', tone: 'needs', estimate: 'starts in ~9m' };
  const q = (id: string) => row().querySelector<HTMLElement>(`[data-testid="${id}"]`);

  it('puts the state on the name\'s line while there is room for both', async () => {
    render({ line, stateSaid: needs });
    await settle();
    expect(q('rail-lead')?.textContent).toBe('standardbeagle-tools');
    // A long name can leave the state's words no room here either.
    expect(q('rail-lead')?.title).toBe('standardbeagle-tools — needs you 4m · starts in ~9m');
    expect(row().querySelector('.l1 [data-testid="rail-state"]')?.textContent).toBe('needs you 4m');
  });

  it('leaves the first line to the name, and says the rest in the hover and in its accessible name', async () => {
    for (const room of ['name', 'tall']) {
      render({ line, stateSaid: needs, room, badges: [{ key: 'mode', value: 'split', processId: 'd2' }] });
      await settle();
      expect(q('rail-lead')?.textContent).toBe('standardbeagle-tools');
      expect(row().querySelector('.l1 [data-testid="rail-state"]')).toBeNull();
      expect(row().querySelector('.d2 [data-testid="rail-state"]')?.textContent).toBe('needs you 4m');
      expect(q('rail-lead')?.title).toBe('standardbeagle-tools — needs you 4m · starts in ~9m · mode=split');
      expect(q('activity-badges')).toBeNull();
      expect(row().getAttribute('aria-label')).toContain('needs you 4m');
      expect(row().getAttribute('aria-label')).toContain('mode=split');
      unmount(mounted!);
      mounted = null;
      host?.remove();
    }
  });

  it('an ended row gains no line, and its folder is in the hover', async () => {
    render({ line, stateSaid: { word: 'failed', tone: 'error' }, room: 'tall', node: { ...node, status: 'exited' } });
    await settle();
    expect(row().querySelector('.m')).toBeNull();
    expect(q('rail-lead')?.title).toMatch(/^standardbeagle-tools — failed · .*alpha-proj/);
  });

  it('keeps its second line when the list is out of height', async () => {
    render({ line, stateSaid: needs, room: 'name', oneLine: true });
    await settle();
    expect(row().querySelector('.d2 [data-testid="rail-state"]')?.textContent).toBe('needs you 4m');
  });
});

describe('NodeRow identity', () => {
  it('leads an agent row with its mark, the project and branch · task, instead of the path', async () => {
    h.activity.set('d2', { state: 'idle', agent: 'claude', title: 'claude-task' });
    render();
    await settle();
    expect(row().dataset.agent).toBe('claude');
    expect(row().querySelector('[data-testid="rail-mark"]')?.getAttribute('data-mark')).toBe('Cl');
    expect(row().querySelector('[data-testid="rail-lead"]')?.textContent).toBe('alpha-proj');
    expect(row().textContent).toContain('feat/alpha · claude-task');
    expect(row().textContent).not.toContain('AppData');
    // The agent's colour drives the mark.
    expect(row().style.getPropertyValue('--agent-color')).toBe('#d97757');
    expect(row().getAttribute('aria-label')).toMatch(/^Claude Code: alpha-proj, feat\/alpha · claude-task — /);
    // The name stays reachable: it is the title tooltip.
    expect(row().querySelector('[data-testid="rail-lead"]')?.getAttribute('title')).toBe(node.title);
  });

  it('an agent launched by an alias (`cdsp -c` runs claude) leads with its project, not the line typed', async () => {
    // The live case: the row's command is what ran, `claude`; its name is the typed alias line.
    h.activity.set('d2', { state: 'working', agent: 'claude', title: 'Acme run-fast stage setup' });
    for (const nameSource of [undefined, 'auto'] as const) {
      render({ process: { ...claude, name: 'cdsp -c', command: 'claude', ...(nameSource ? { nameSource } : {}) },
        node: { ...node, title: 'cdsp -c', detail: 'claude' } });
      await settle();
      expect(row().querySelector('[data-testid="rail-lead"]')?.textContent).toBe('alpha-proj');
      expect(row().textContent).toContain('feat/alpha · Acme run-fast stage setup');
      unmount(mounted!);
      mounted = null;
      host?.remove();
    }
  });

  it('an alias-launched agent the user renamed keeps the name they chose', async () => {
    h.activity.set('d2', { state: 'working', agent: 'claude' });
    render({ process: { ...claude, name: 'opera', command: 'claude', nameSource: 'user' },
      node: { ...node, title: 'opera' } });
    await settle();
    expect(row().querySelector('[data-testid="rail-lead"]')?.textContent).toBe('opera');
  });

  it('an inline terminal (no process of its own) is named by the daemon\'s project, its command below', async () => {
    h.activity.set('d9', { state: 'idle', agent: 'claude', project: { key: 'k', name: 'track' } });
    // The daemon's place for it, which the store records from the same listing row (terminal-places).
    h.places.set('d9', { project: { key: 'k', name: 'track', branch: null }, folder: null });
    const inline = {
      kind: 'terminal', key: 'terminal:x', desktopId: 'd1', hostKey: 'local', hostLabel: null,
      title: 'claude --continue', status: 'quiet', facts: {}, project: { repoPath: null },
      activate: { to: 'process', desktopId: 'd1', processId: 'ps' },
      executionId: 'e1', ownerProcessId: 'ps', pty: true, activityId: 'd9'
    } as unknown as RailNode;
    render({ node: inline, process: undefined, processId: undefined, processType: undefined });
    await settle();
    expect(host!.textContent).toContain('track');
    expect(host!.textContent).toContain('claude --continue');
  });

  it('leaves a row with no agent as it was: its glyph, its name and its command', async () => {
    const shell = { ...claude, name: 'build-watch', command: 'npm', startRepo: undefined, startCwd: undefined };
    render({ process: shell, node: { ...node, title: 'build-watch', detail: 'npm' } });
    await settle();
    expect(row().dataset.agent).toBeUndefined();
    expect(row().querySelector('[data-testid="rail-mark"]')).toBeNull();
    expect(row().querySelector('.t')?.textContent).toBe('build-watch');
    enter(row());
    await new Promise((r) => setTimeout(r, 600));
    await settle();
    expect(tip()).toBeNull();
  });

  it('says where a row that is not an agent works: project ⎇ branch, from where the daemon says it is', async () => {
    const shell = { ...claude, name: 'build-watch', command: 'npm', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'build-watch', detail: 'npm' } as Record<string, unknown>;
    h.places.set(String(n.activityId), { project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    render({ process: shell, node: n });
    await settle();
    expect(row().textContent).toContain('acme-web ⎇ main');
  });

  it('leads with the state when it asks something of the user, so a narrow rail never drops it', async () => {
    const shell = { ...claude, name: 'build-watch', command: 'npm', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'build-watch', detail: 'npm', status: 'needs' } as Record<string, unknown>;
    h.places.set(String(n.activityId), { project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    h.activity.set(String(n.activityId), { state: 'needs-input', evidence: 'Allow edit?' });
    render({ process: shell, node: n });
    await settle();
    const phrases = [...row().querySelectorAll('.m .sg')].map((e) => e.textContent?.trim());
    expect(row().querySelector('.m .sg')?.classList.contains('needs')).toBe(true);
    expect(phrases.indexOf('acme-web ⎇ main')).toBeGreaterThan(0);
  });

  it('keeps the line its place will fill from the first paint, so the place landing adds no line', async () => {
    const shell = { ...claude, name: 'build-watch', command: 'npm', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'build-watch', detail: 'npm' } as Record<string, unknown>;
    render({ process: shell, node: n });
    await settle();
    // Not named yet: two lines already, the place a skeleton slot.
    expect(row().classList.contains('two')).toBe(true);
    expect(row().querySelector('[data-testid="meta-skeleton"]')).not.toBeNull();
    unmount(mounted!);
    host!.remove();
    h.places.set(String(n.activityId), { project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    render({ process: shell, node: n });
    await settle();
    // Named: the same two lines, the slot filled.
    expect(row().classList.contains('two')).toBe(true);
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
    expect(row().textContent).toContain('acme-web ⎇ main');
  });

  it('a row that will lead with its project keeps the second line until the project is known', async () => {
    const shell = { ...claude, name: 'pwsh', command: 'pwsh', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'pwsh', detail: 'pwsh' } as Record<string, unknown>;
    render({ process: shell, node: n, line: { lead: 'pwsh', leadIsProject: false, about: null, branch: null } });
    await settle();
    expect(row().classList.contains('two')).toBe(true);
    expect(row().querySelector('[data-testid="meta-skeleton"]')).not.toBeNull();
    unmount(mounted!);
    host!.remove();
    h.places.set(String(n.activityId), { project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    render({ process: shell, node: n, line: { lead: 'acme-web', leadIsProject: true, about: 'pwsh', branch: 'main' } });
    await settle();
    expect(row().classList.contains('two')).toBe(true);
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
    expect(row().querySelector('[data-testid="rail-about"]')?.textContent).toBe('pwsh');
  });

  it('a row that already leads with its project, or has one line only, keeps nothing', async () => {
    const shell = { ...claude, name: 'pwsh', command: 'pwsh', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'pwsh', detail: 'pwsh' } as Record<string, unknown>;
    render({ process: shell, node: n, line: { lead: 'acme-web', leadIsProject: true, about: 'pwsh', branch: null } });
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
    unmount(mounted!);
    host!.remove();
    render({ process: shell, node: n, oneLine: true, line: { lead: 'pwsh', leadIsProject: false, about: null, branch: null } });
    await settle();
    expect(row().classList.contains('two')).toBe(false);
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
  });

  it('a row whose terminal never gets a project is left with one line, never an empty second one', async () => {
    const shell = { ...claude, name: 'pwsh', command: 'pwsh', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'pwsh', detail: 'pwsh' } as Record<string, unknown>;
    const line = { lead: 'pwsh', leadIsProject: false, about: null, branch: null };
    const oneLine = async (when: string) => {
      await settle();
      expect(row().classList.contains('two'), when).toBe(false);
      expect(row().querySelector('[data-testid="meta-skeleton"]'), when).toBeNull();
      unmount(mounted!);
      host!.remove();
    };

    h.places.set(String(n.activityId), { project: null, folder: '/srv/notes' });
    render({ process: shell, node: n, line });
    await oneLine('its host answered, and it is in no project');
    h.places.clear();

    render({ process: { ...shell, type: 'powershell', sessionId: 's1' }, processType: 'powershell', node: { ...n, tile: false }, line });
    await oneLine('a connected PowerShell tab in no project');

    vi.useFakeTimers();
    render({ process: shell, node: n, line });
    await settle();
    expect(row().classList.contains('two')).toBe(true);
    vi.advanceTimersByTime(5000);
    await oneLine('its host never answered');
    vi.useRealTimers();

    h.pending = false;
    render({ process: shell, node: n, line });
    await oneLine('started after the listings answered');
    mounted = null;
  });

  it('gives the line back when no place comes, and never reserves one for a terminal that is not running', async () => {
    vi.useFakeTimers();
    const shell = { ...claude, name: 'build-watch', command: 'npm', startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'build-watch', detail: 'npm' } as Record<string, unknown>;
    render({ process: shell, node: n });
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).not.toBeNull();
    vi.advanceTimersByTime(5000);
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
    unmount(mounted!);
    host!.remove();
    vi.useRealTimers();
    render({ process: shell, node: { ...n, status: 'exited' } });
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
  });

  it('a PowerShell tab keeps the line until its session connects, whose reply carries the shell\'s place', async () => {
    const shell = { ...claude, name: 'PowerShell', type: 'powershell', command: undefined, startRepo: undefined, startCwd: undefined };
    const n = { ...node, title: 'PowerShell', detail: 'pwsh', tile: false };
    render({ process: shell, processType: 'powershell', node: n });
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).not.toBeNull();
    unmount(mounted!);
    host!.remove();
    // Connected: whatever the reply said is all that is coming; nothing is held for it.
    render({ process: { ...shell, sessionId: 's1' }, processType: 'powershell', node: n });
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
  });


  it('reserves nothing for a terminal started after the listings answered (no place is coming at load)', async () => {
    h.pending = false;
    const shell = { ...claude, name: 'build-watch', command: 'npm', startRepo: undefined, startCwd: undefined };
    render({ process: shell, node: { ...node, title: 'build-watch', detail: 'npm' } });
    await settle();
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
  });

  it('shows the dock details card on a rest, and closes it for a press or a menu', async () => {
    vi.useFakeTimers();
    h.activity.set('d2', { state: 'needs-input', agent: 'claude', evidence: 'Allow edit?' });
    render();
    await settle();

    enter(row());
    vi.advanceTimersByTime(100);
    leave(row());
    vi.advanceTimersByTime(1000);
    await settle();
    expect(tip()).toBeNull();

    enter(row());
    vi.advanceTimersByTime(500);
    await settle();
    expect(tip()).not.toBeNull();
    expect(row().getAttribute('aria-describedby')).toBe(tip()!.id);
    expect(tip()!.querySelector('[data-row="waiting"] .value')?.textContent).toBe('Allow edit?');
    expect(tip()!.querySelector('[data-row="project"] .value')?.textContent).toBe('alpha-proj · feat/alpha');
    expect(tip()!.querySelector('[data-row="desktop"] .value')?.textContent).toBe('Desktop 1');

    row().dispatchEvent(new PointerEvent('pointerdown', { pointerType: 'mouse', bubbles: true }));
    await settle();
    expect(tip()).toBeNull();

    // Away and back: the pointer comes onto the row from another place than the press was at.
    leave(row());
    window.dispatchEvent(new PointerEvent('pointermove', { pointerType: 'mouse', clientX: 300, clientY: 300 }));
    enter(row());
    vi.advanceTimersByTime(500);
    await settle();
    expect(tip()).not.toBeNull();
    row().dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true }));
    await settle();
    expect(tip()).toBeNull();
  });
});

describe('NodeRow — where a terminal that is not running ran', () => {
  const lostNode = {
    ...node, title: 'cdsp -c', detail: 'cdsp -c', status: 'lost',
    facts: { interruption: 'daemon-restarted' }, interruption: 'daemon-restarted'
  } as unknown as RailNode;
  const tdo = {
    ...claude, name: 'cdsp -c', command: 'cdsp', args: ['-c'],
    startRepo: { state: 'repo', root: '/home/dev/work/client/acme-2020', mainRoot: '/home/dev/work/client/acme-2020', branch: 'main' },
    startCwd: '/home/dev/work/client/acme-2020', sessionManagerId: 'sm-cwd'
  };

  beforeEach(() => {
    sessionManagerStore.adoptSessionManager({
      id: 'sm-cwd', connectionKind: 'local', connectionUri: null, connectionKey: 'local', cwd: '/home/dev',
      env: { home: '/home/dev', platform: 'Unix' }, shellPath: '/bin/bash', state: 'connected'
    } as never);
  });

  const cwdPhrase = () => [...row().querySelectorAll('.sg')].find((e) => e.textContent?.startsWith('~')) as HTMLElement | undefined;

  it('a lost tile says the directory it ran in, home collapsed, beside why it was lost', async () => {
    render({ process: tdo, node: lostNode });
    await settle();
    expect(row().textContent).toContain('lost');
    expect(row().textContent).toContain('daemon restarted');
    expect(cwdPhrase()?.textContent).toBe('~/work/client/acme-2020');
    expect(cwdPhrase()?.title).toBe('/home/dev/work/client/acme-2020');
  });

  it('an ended, a disconnected and an unverifiable row say it too', async () => {
    for (const status of ['exited', 'disconnected', 'unverified'] as const) {
      render({ process: tdo, node: { ...lostNode, status, interruption: undefined, facts: {} } });
      await settle();
      expect(cwdPhrase()?.textContent).toBe('~/work/client/acme-2020');
      unmount(mounted!);
      mounted = null;
      host?.remove();
    }
  });

  it('a host whose home is not known shows the whole path', async () => {
    render({ process: { ...tdo, sessionManagerId: 'gone', source: { kind: 'ssh', uri: 'ssh://elsewhere' } }, node: lostNode });
    await settle();
    expect(row().textContent).toContain('/home/dev/work/client/acme-2020');
  });

  it('a running row is left as it was: its pane shows where it is', async () => {
    render({ process: tdo, node: { ...lostNode, status: 'quiet', interruption: undefined, facts: {} } });
    await settle();
    expect(row().textContent).not.toContain('work/client/acme-2020');
  });
});
