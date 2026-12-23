// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, onTestFinished } from 'vitest';

// Mounts the REAL block; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

// The store keeps SvelteMaps: they must be the client build too, or nothing re-renders on a change.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

// The terminal itself drags in xterm, which no unit test may import (AGENTS.md); the header is what
// is under test here, so the children render nothing.
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));
vi.mock('./PaneInterruptionMarker.svelte', () => ({ default: () => {} }));
vi.mock('./ObjectTable.svelte', () => ({ default: () => {} }));
vi.mock('./OutputBlock.svelte', () => ({ default: () => {} }));
vi.mock('./SlotStartAgain.svelte', () => ({ default: () => {} }));
const sm = vi.hoisted(() => ({ current: undefined as unknown, all: new Map<string, unknown>() }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: () => sm.current, get sessionManagers() { return sm.all; } }
}));
import { mount, unmount, tick, createRawSnippet } from 'svelte';
import ExecutionBlock from './ExecutionBlock.svelte';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import { terminalPlaces } from '$lib/stores/terminal-places.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';

/**
 * The header of a terminal block: a PTY tile's block carries its desktop process's placement
 * controls (Split / Move / Dock, docked or not).
 */

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(props: Record<string, unknown>, executionOver: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  const execution = {
    id: 'e1', command: 'claude', sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(),
    outputs: [{ type: 'pty', command: 'claude', args: [], attachSessionId: 'p-1', sessionManagerId: 'sm-1' }],
    ...executionOver
  };
  mounted = mount(ExecutionBlock, {
    target: host, props: { execution, isFullscreen: false, liveSessionId: 'p-1', onDock: vi.fn(), ...props }
  } as never) as Record<string, unknown>;
}

const q = (sel: string) => host?.querySelector(sel) as HTMLElement | null;

afterEach(() => {
  settingsStore.setTileTitle('terminal', '');
  sm.current = undefined;
  sm.all = new Map();
  hostIdentity.reset();
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
});

describe('terminal block header', () => {
  it("draws a tile's placement controls in place of its own Dock button", async () => {
    const controls = createRawSnippet(() => ({ render: () => '<span data-testid="pane-controls">split</span>' }));
    render({ placementControls: controls });
    await tick();
    expect(q('[data-testid="pane-controls"]')).not.toBeNull();
    expect(q('[data-testid="execution-dock"]')).toBeNull();
  });

  it('a running terminal inline in a shell carries its grip, Dock, ⋯ and × beside Stop and Fullscreen', async () => {
    // Terminal.svelte passes an inline block both snippets while its terminal is live.
    const controls = createRawSnippet(() => ({
      render: () => '<span data-testid="pane-controls"><span data-testid="pane-drag-handle"></span><button data-testid="pane-dock"></button><button data-testid="pane-more"></button></span>'
    }));
    const close = createRawSnippet(() => ({ render: () => '<button data-testid="pane-close">x</button>' }));
    render({ placementControls: controls, closeControl: close, onStop: vi.fn() });
    await tick();
    for (const id of ['pane-drag-handle', 'pane-dock', 'pane-more', 'pane-close']) {
      expect(q(`[data-testid="${id}"]`), id).not.toBeNull();
    }
    expect(q('[data-action="fullscreen"]')).not.toBeNull();
    expect([...(host?.querySelectorAll('button') ?? [])].some((b) => /Stop/.test(b.textContent ?? ''))).toBe(true);
  });

  it("an exited tile's block shows what is left to do with it — Resume and Dismiss — and nothing to place", async () => {
    // Terminal.svelte passes a tile all three; which show follows whether its program has ended.
    const controls = createRawSnippet(() => ({ render: () => '<span data-testid="pane-controls">split</span>' }));
    const close = createRawSnippet(() => ({ render: () => '<button data-testid="pane-close">x</button>' }));
    const ended = createRawSnippet(() => ({
      render: () => '<span data-testid="ended-tile-actions"><button data-testid="ended-tile-resume">Resume</button><button data-testid="ended-tile-dismiss">x</button></span>'
    }));
    render({ placementControls: controls, closeControl: close, endedControls: ended, liveSessionId: undefined },
      { endTime: new Date(), exitCode: -1 });
    await tick();
    expect(q('[data-testid="ended-tile-resume"]')).not.toBeNull();
    expect(q('[data-testid="ended-tile-dismiss"]')).not.toBeNull();
    expect(q('[data-testid="pane-controls"]')).toBeNull();
    expect(q('[data-testid="pane-close"]')).toBeNull();
  });

  it('a running tile shows its placement controls and ×, never the ended ones', async () => {
    const controls = createRawSnippet(() => ({ render: () => '<span data-testid="pane-controls">split</span>' }));
    const close = createRawSnippet(() => ({ render: () => '<button data-testid="pane-close">x</button>' }));
    const ended = createRawSnippet(() => ({ render: () => '<span data-testid="ended-tile-actions"></span>' }));
    render({ placementControls: controls, closeControl: close, endedControls: ended });
    await tick();
    expect(q('[data-testid="pane-controls"]')).not.toBeNull();
    expect(q('[data-testid="pane-close"]')).not.toBeNull();
    expect(q('[data-testid="ended-tile-actions"]')).toBeNull();
  });

  it('a terminal that ended with no known status says "ended", never a red ✗', async () => {
    render({ liveSessionId: undefined }, { endTime: new Date() });
    await tick();
    expect(q('[data-testid="exit-unknown"]')?.textContent).toBe('ended');
    expect(q('.badge.exit-code')).toBeNull();
  });

  it('a block read back from the saved record says "before restart", never "recovered"', async () => {
    render({ liveSessionId: undefined }, { endTime: new Date(), recovered: true });
    await tick();
    const badge = q('[data-testid="recovered-execution"]');
    expect(badge?.textContent).toBe('before restart');
    expect(badge?.getAttribute('title')).toBe('Ran before the background service restarted; this is the saved record.');
  });

  it('a command the machinery failed (the daemon says it alerts) is red with its code', async () => {
    render({ liveSessionId: undefined }, {
      endTime: new Date(), exitCode: 127, outcome: { outcome: 'infra-failed', cause: 'tool-missing', alerts: true }
    });
    await tick();
    expect(q('.badge.exit-code')?.textContent).toContain('127');
    expect(q('.badge.exit-code')?.getAttribute('title')).toBe('program not found');
    expect(q('[data-testid="exit-unknown"]')).toBeNull();
  });

  it('failing tests are a finding: the code is shown, never a red ✗', async () => {
    render({ liveSessionId: undefined }, {
      endTime: new Date(), exitCode: 1, outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false }
    });
    await tick();
    expect(q('.badge.exit-code')).toBeNull();
    const badge = q('.badge.exit-finding');
    expect(badge?.textContent).toBe('exit 1');
    expect(badge?.getAttribute('data-tone')).toBe('finding');
    expect(badge?.getAttribute('title')).toBe('tests failed');
  });

  it('a non-zero code with no outcome from the daemon (history, an older daemon) is shown plainly, never red', async () => {
    render({ liveSessionId: undefined }, { endTime: new Date(), exitCode: -1 });
    await tick();
    expect(q('.badge.exit-code')).toBeNull();
    expect(q('.badge.exit-finding')?.getAttribute('data-tone')).toBe('muted');
    expect(q('[data-testid="exit-unknown"]')).toBeNull();
  });

  it('without them (a block in a prompt) its Dock is in the header\'s ⋯ menu (controls recede, Decision 2)', async () => {
    render({});
    await tick();
    expect(q('[data-testid="pane-controls"]')).toBeNull();
    q('[data-testid="header-more"]')!.click();
    await tick();
    expect(document.querySelector('[data-testid="menu-dock"]')).not.toBeNull();
    expect(document.querySelector('[data-testid="menu-location"]')).not.toBeNull();
  });

  it('names a host reached at an address nothing names by the address, its computer in the tooltip', async () => {
    sm.current = {
      id: 'sm-1', connectionKind: 'ssh', connectionUri: 'workspace://beagle@100.64.0.12:22',
      connectionKey: 'beagle@100.64.0.12:22', hostLabel: '100.64.0.12', cwd: '', env: {}, shellPath: '', state: 'connected'
    };
    hostIdentity.learn('beagle@100.64.0.12:22', 'basehub');
    // The window also holds a session on this computer: the remote host is worth naming.
    sm.all = new Map([['sm-0', { id: 'sm-0', connectionKind: 'local', connectionKey: 'local' }], ['sm-1', sm.current]]);
    render({});
    await tick();
    const chip = q('[data-testid="pty-host"]');
    expect(chip?.textContent).toBe('100.64.0.12');
    expect(chip?.getAttribute('title')).toBe('100.64.0.12 (basehub) · beagle@100.64.0.12:22');
  });

  // Decision 3: every tile names its machine — plain muted text on the desktop's home machine, a chip anywhere else.
  it('names its machine as plain text on the desktop\'s home machine, a chip elsewhere', async () => {
    sm.current = {
      id: 'sm-1', connectionKind: 'ssh', connectionUri: 'workspace://beagle@buildhost2:22',
      connectionKey: 'beagle@buildhost2:22', hostLabel: 'buildhost2', cwd: '', env: {}, shellPath: '', state: 'connected'
    };
    sm.all = new Map([['sm-1', sm.current]]);
    render({ homeHost: 'buildhost2' });
    await tick();
    expect(q('[data-testid="pty-host"]')?.textContent).toBe('buildhost2');
    expect(q('[data-testid="pty-host"]')?.classList.contains('chip')).toBe(false);
    if (mounted) unmount(mounted);
    host?.remove();
    render({ homeHost: 'elsewhere' });
    await tick();
    expect(q('[data-testid="pty-host"]')?.classList.contains('chip')).toBe(true);
  });
});

describe('a terminal whose program is on another host', () => {
  const ssh = (over: Record<string, unknown> = {}) => ({
    command: '/ssh dev@prod', renderState: { cwd: '/home/dev/work' },
    outputs: [{ type: 'pty', command: 'ssh', args: ['-t', '--', 'dev@prod'], attachSessionId: 'p-1', sessionManagerId: 'sm-1', ...over }]
  });
  const local = {
    id: 'sm-1', connectionKind: 'local', connectionUri: null, connectionKey: 'local', cwd: '/home/dev',
    env: { home: '/home/dev', platform: 'Unix' }, shellPath: '', state: 'connected'
  };

  it('names that host, even from a tab on this computer, and not a directory here', async () => {
    sm.current = local;
    render({}, ssh());
    await tick();
    // Through ssh: `here › there`, a chip, with "reached via ssh" in its tooltip.
    expect(q('[data-testid="pty-host"]')?.textContent).toMatch(/ › prod$/);
    expect(q('[data-testid="pty-host"]')?.getAttribute('title')).toContain('prod, reached via ssh from ');
    // Never offers the local ssh client's directory: no place piece at all (nothing is known of the far side's).
    expect(q('[data-block-header] [data-path]')).toBeNull();
    expect(q('[data-testid="pane-project"]')).toBeNull();
  });

  it('never names it for a shell that only has the heading: the argv is what ran', async () => {
    sm.current = local;
    render({}, ssh({ command: '', args: [] }));
    await tick();
    expect(q('[data-testid="pty-host"]')?.textContent).not.toContain('prod');
  });
});

describe('a tombstone\'s header', () => {
  const tombstone = {
    id: 'lost-1', command: 'cdsp -c', endTime: new Date(), lostSessionId: 'p-gone', sessionManagerId: 'sm-1',
    outputs: [{ type: 'error', message: 'lost its session when the session daemon restarted — cdsp -c' }],
    renderState: { cwd: '/home/dev/work/client/acme-2020' }
  };

  it('says where the lost terminal ran, home collapsed as the live block\'s header does', async () => {
    sm.current = {
      id: 'sm-1', connectionKind: 'local', connectionUri: null, connectionKey: 'local', cwd: '/home/dev',
      env: { home: '/home/dev', platform: 'Unix' }, shellPath: '', state: 'connected'
    };
    render({ liveSessionId: undefined }, tombstone);
    await tick();
    const cwd = q('[data-testid="pty-cwd"]');
    // An ended terminal says where it was LAST (place rule 5); the full path is the slot's, for the place card.
    expect(cwd?.textContent).toBe('last in ~/work/client/acme-2020');
    expect(cwd?.getAttribute('data-path')).toBe('/home/dev/work/client/acme-2020');
  });

  it('a block that is neither a terminal nor a tombstone has no terminal context', async () => {
    render({ liveSessionId: undefined }, { ...tombstone, lostSessionId: undefined });
    await tick();
    expect(q('[data-testid="pty-context"]')).toBeNull();
  });
});

describe('a terminal header shows its running program\'s own place (terminalPlace)', () => {
  const local = {
    id: 'sm-1', connectionKind: 'local', connectionUri: null, connectionKey: 'local', cwd: '/home/dev/work/client/client-site',
    env: { home: '/home/dev', platform: 'Unix' }, shellPath: '', state: 'connected'
  };
  afterEach(() => terminalPlaces.clear());

  it('the daemon\'s foreground directory, not where the shell last reported or where it started', async () => {
    sm.current = local;
    terminalPlaces.note('p-1', {
      project: { key: 'k', name: 'beagle-term', branch: 'fix/inbox-reconnect' }, folder: null,
      cwd: '/home/dev/work/core/beagle-term', cwdSource: 'foreground', startedIn: '/home/dev/work/client/client-site'
    });
    render({}, { renderState: { cwd: '/home/dev/work/client/client-site' } });
    await tick();
    // The default title shows the project, which carries the place (and its card).
    const project = q('[data-testid="pane-project"]');
    expect(project?.textContent?.trim()).toBe('beagle-term');
    expect(project?.getAttribute('data-path')).toBe('/home/dev/work/core/beagle-term');
    expect(project?.getAttribute('data-source')).toBe('foreground');
    // A template that shows the directory shows this one, shortened.
    settingsStore.setTileTitle('terminal', '{project} {cwd}');
    await tick();
    expect(q('[data-testid="pty-cwd"]')?.textContent).toBe('~/work/core/beagle-term');
  });

  it('says where it runs in words after the title — "in ~/…" — when the template shows no directory', async () => {
    sm.current = local;
    terminalPlaces.note('p-1', {
      project: { key: 'k', name: 'agnt', branch: 'main' }, folder: null,
      cwd: '/home/dev/work/core/agnt', cwdSource: 'foreground', startedIn: '/home/dev/work/core/agnt'
    });
    render({}, { renderState: { cwd: '/home/dev/work/core/agnt' } });
    await tick();
    const where = q('[data-testid="pty-where"]');
    expect(where?.textContent).toBe('in ~/work/core/agnt');
    expect(where?.getAttribute('data-path')).toBe('/home/dev/work/core/agnt');
    // A template that already shows the directory is not told twice.
    settingsStore.setTileTitle('terminal', '{project} {cwd}');
    await tick();
    expect(q('[data-testid="pty-where"]')).toBeNull();
  });

  it('behind ssh with no report from the far side: `location unknown`, never the local directory', async () => {
    sm.current = local;
    terminalPlaces.note('p-1', { folder: null, cwd: null, cwdSource: 'unknown' });
    settingsStore.setTileTitle('terminal', '{project} {cwd} {host}');
    render({}, { renderState: { cwd: '/home/dev/work/client/client-site' } });
    await tick();
    expect(q('[data-testid="pty-cwd"]')?.textContent).toBe('location unknown');
    expect(q('[data-testid="pane-project"]')).toBeNull();
  });
});

describe('the one-row tile header (Decision 2)', () => {
  afterEach(() => terminalPlaces.clear());

  it('says needs you in amber words, with the amber bar, and nothing else is amber', async () => {
    const spy = vi.spyOn(processActivity, 'get').mockReturnValue({ state: 'needs-input', evidence: 'Proceed?' } as never);
    onTestFinished(() => spy.mockRestore());
    render({ focused: true });
    await tick();
    const header = q('[data-block-header]');
    expect(header?.classList.contains('needs')).toBe(true);
    expect(header?.classList.contains('focused')).toBe(true);
    expect(q('[data-testid="tile-state-word"]')?.textContent).toBe('needs you');
    expect(header?.getAttribute('aria-label')).toContain('needs you');
  });

  it('a failed tile says `failed · exit 1`; working is the orb alone', async () => {
    render({ endedControls: createRawSnippet(() => ({ render: () => '<span></span>' })), liveSessionId: undefined },
      { endTime: new Date(), exitCode: 1 });
    await tick();
    expect(q('[data-testid="tile-state-word"]')?.textContent).toBe('failed · exit 1');
  });

  it('a double-click on the header toggles Fullscreen; on a control it does not', async () => {
    const onToggleFullscreen = vi.fn();
    render({ onToggleFullscreen });
    await tick();
    q('[data-block-header]')!.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    expect(onToggleFullscreen).toHaveBeenCalledTimes(1);
    q('[data-action="fullscreen"]')!.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    expect(onToggleFullscreen).toHaveBeenCalledTimes(1);
  });

  // The terminal in front of a console pane is its own identity: its block header says ITS place, whatever the pane's
  // header (the shell's) says. It used to leave its place to the pane header, which then showed the program's place
  // in the shell's row.
  it('says its own place and project even when it is the live terminal in front of a console pane', async () => {
    terminalPlaces.note('p-1', {
      project: { key: 'k', name: 'tool', branch: 'fix/deploy' }, folder: null, cwd: '/w/tool/src', cwdSource: 'foreground'
    });
    render({ homeHost: 'This PC' });
    await tick();
    expect(q('[data-testid="pane-project"]')?.getAttribute('data-path')).toBe('/w/tool/src');
    expect(q('[data-testid="pane-project"]')?.textContent?.trim()).toBe('tool');
    expect(q('[data-testid="pane-branch"]')?.textContent).toContain('fix/deploy');
  });

  // Two kinds of container: a terminal in a shell's transcript is a card nested in the shell's frame; a terminal
  // tile's block IS its pane and is not nested.
  it('a terminal in a shell is an inset card of its own; a tile\'s block is not', async () => {
    render({ inShell: true });
    await tick();
    expect(q('.execution-block')?.classList.contains('xterm-card')).toBe(true);
    if (mounted) unmount(mounted);
    host?.remove();
    render({});
    await tick();
    expect(q('.execution-block')?.classList.contains('xterm-card')).toBe(false);
  });

  it('a plain command block in a shell is not a card', async () => {
    render({ inShell: true, liveSessionId: undefined }, {
      outputs: [{ type: 'text', block: { content: 'ok', stream: 'stdout', timestamp: '' } }], endTime: new Date(), exitCode: 0
    });
    await tick();
    expect(q('.execution-block')?.classList.contains('xterm-card')).toBe(false);
  });
});

describe('the tile title (Settings → Tile titles)', () => {
  afterEach(() => terminalPlaces.clear());
  const placed = () => terminalPlaces.note('p-1', {
    project: { key: 'k', name: 'beagle-term', branch: 'fix/inbox-reconnect' }, folder: null,
    cwd: '/home/dev/work/core/beagle-term/src', cwdSource: 'foreground'
  });

  it('by default: the project first and strongest, then the branch, then the machine; the name in the tooltip', async () => {
    placed();
    render({ homeHost: 'This PC' }, { command: 'claude --resume' });
    await tick();
    const pieces = [...(host?.querySelectorAll<HTMLElement>('[data-testid="tile-title"] [data-piece]') ?? [])];
    expect(pieces.map((p) => p.dataset.piece)).toEqual(['project', 'branch', 'host']);
    expect(pieces[0].hasAttribute('data-primary')).toBe(true);
    expect(pieces[0].textContent?.trim()).toBe('beagle-term');
    expect(pieces[1].textContent).toContain('fix/inbox-reconnect');
    expect(q('[data-testid="tile-title"]')?.getAttribute('title')).toContain('claude --resume');
    // The accessible name reads the whole title, the state, and the name and directory it leaves out.
    const label = q('[data-block-header]')?.getAttribute('aria-label') ?? '';
    expect(label.startsWith('beagle-term fix/inbox-reconnect ')).toBe(true);
    expect(label).toContain('claude --resume');
    expect(label).toContain('/home/dev/work/core/beagle-term/src');
  });

  it('names what the agent is on and which agent it is, after the project', async () => {
    placed();
    const got = vi.spyOn(processActivity, 'get').mockReturnValue({ state: 'working', agent: 'claude' } as never);
    const named = vi.spyOn(processActivity, 'nameOf').mockReturnValue({ name: 'Fix the login flow', nameSource: 'title' });
    onTestFinished(() => { got.mockRestore(); named.mockRestore(); });
    render({ homeHost: 'This PC' }, { command: 'claude --resume' });
    await tick();
    expect(q('[data-testid="pane-title"]')?.textContent).toBe('Fix the login flow');
    expect(q('[data-testid="pane-agent"]')?.textContent).toBe('Claude Code');
    const pieces = [...(host?.querySelectorAll<HTMLElement>('[data-testid="tile-title"] [data-piece]') ?? [])];
    expect(pieces.map((p) => p.dataset.piece)).toEqual(['project', 'title', 'agent', 'branch', 'host']);
  });

  it('a custom template: its order, its separators, its marked primary — and it follows the setting live', async () => {
    placed();
    settingsStore.setTileTitle('terminal', '{name} · {*branch} · {dir}');
    render({}, { command: 'claude' });
    await tick();
    const title = q('[data-testid="tile-title"]');
    expect(title?.textContent?.replace(/\s+/g, ' ').trim()).toBe('claude · ⎇ fix/inbox-reconnect · src');
    expect(q('[data-primary]')?.dataset.piece).toBe('branch');
    settingsStore.setTileTitle('terminal', '{process} {state}');
    await tick();
    expect(q('[data-testid="tile-title"]')?.textContent?.trim()).toBe('claude');
  });

  it('no repository: the project slot shows the folder', async () => {
    terminalPlaces.note('p-1', { folder: 'scratch', cwd: '/work/scratch', cwdSource: 'foreground' });
    render({});
    await tick();
    expect(q('[data-testid="pane-project"]')?.textContent?.trim()).toBe('scratch');
  });
});
