// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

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
const sm = vi.hoisted(() => ({ current: undefined as unknown }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: () => sm.current } }));
import { mount, unmount, tick, createRawSnippet } from 'svelte';
import ExecutionBlock from './ExecutionBlock.svelte';
import { hostIdentity } from '$lib/stores/host-identity.svelte';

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
  sm.current = undefined;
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

  it('a real -1 is still a failure with its code', async () => {
    render({ liveSessionId: undefined }, { endTime: new Date(), exitCode: -1 });
    await tick();
    expect(q('.badge.exit-code')?.textContent).toContain('-1');
    expect(q('[data-testid="exit-unknown"]')).toBeNull();
  });

  it('without them (a block in a prompt) keeps its Dock button', async () => {
    render({});
    await tick();
    expect(q('[data-testid="execution-dock"]')).not.toBeNull();
    expect(q('[data-testid="pane-controls"]')).toBeNull();
  });

  it('names the host by its computer, not the address the connection was made with', async () => {
    sm.current = {
      id: 'sm-1', connectionKind: 'ssh', connectionUri: 'workspace://beagle@100.69.135.95:22',
      connectionKey: 'beagle@100.69.135.95:22', hostLabel: '100.69.135.95', cwd: '', env: {}, shellPath: '', state: 'connected'
    };
    hostIdentity.learn('beagle@100.69.135.95:22', 'beagle-inspiron');
    render({});
    await tick();
    const chip = q('[data-testid="pty-host"]');
    expect(chip?.textContent).toBe('beagle-inspiron');
    expect(chip?.getAttribute('title')).toBe('Running on beagle-inspiron · beagle@100.69.135.95:22');
  });
});

describe('a tombstone\'s header', () => {
  const tombstone = {
    id: 'lost-1', command: 'cdsp -c', endTime: new Date(), lostSessionId: 'p-gone', sessionManagerId: 'sm-1',
    outputs: [{ type: 'error', message: 'lost its session when the session daemon restarted — cdsp -c' }],
    renderState: { cwd: '/home/beagle/work/client/tdo-2020' }
  };

  it('says where the lost terminal ran, home collapsed as the live block\'s header does', async () => {
    sm.current = {
      id: 'sm-1', connectionKind: 'local', connectionUri: null, connectionKey: 'local', cwd: '/home/beagle',
      env: { home: '/home/beagle', platform: 'Unix' }, shellPath: '', state: 'connected'
    };
    render({ liveSessionId: undefined }, tombstone);
    await tick();
    const cwd = q('[data-testid="pty-cwd"]');
    expect(cwd?.textContent).toBe('~/work/client/tdo-2020');
    expect(cwd?.getAttribute('title')).toBe('/home/beagle/work/client/tdo-2020');
  });

  it('a block that is neither a terminal nor a tombstone has no terminal context', async () => {
    render({ liveSessionId: undefined }, { ...tombstone, lostSessionId: undefined });
    await tick();
    expect(q('[data-testid="pty-context"]')).toBeNull();
  });
});
