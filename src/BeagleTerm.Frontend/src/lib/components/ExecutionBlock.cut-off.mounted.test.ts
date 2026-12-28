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
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: () => undefined } }));
import { mount, unmount, tick } from 'svelte';
import ExecutionBlock from './ExecutionBlock.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
const q = (id: string) => host!.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

async function render(execution: Record<string, unknown>, onRerun = vi.fn()) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ExecutionBlock, {
    target: host,
    props: {
      execution: { id: 'e1', command: 'npm run build', sessionId: 'sm-1', startTime: new Date(), outputs: [], recovered: true, ...execution },
      isFullscreen: false, fillsPane: false, onRerun
    }
  } as never) as Record<string, unknown>;
  await tick();
  return onRerun;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
});

describe('a command the session server took with it', () => {
  it('says it was cut off and not run again, neutrally, and offers Rerun', async () => {
    const onRerun = await render({ cutOff: true, cancelled: true });
    expect(q('execution-cut-off')?.textContent).toBe('cut off, not run again');
    // Not a failure, and not the user's own cancel.
    expect(host!.querySelector('.badge.exit-code, .badge.exit-finding, .badge.cancelled')).toBeNull();
    expect(onRerun).not.toHaveBeenCalled();
    q('execution-rerun')!.click();
    expect(onRerun).toHaveBeenCalledOnce();
  });

  it('a command that ended says nothing of it', async () => {
    await render({ endTime: new Date(), exitCode: 0 });
    expect(q('execution-cut-off')).toBeNull();
  });
});
