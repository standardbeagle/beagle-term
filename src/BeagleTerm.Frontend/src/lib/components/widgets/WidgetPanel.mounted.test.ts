// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL panel; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

// The panel's chrome is under test, not the widget inside it (WidgetRenderer.mounted.test.ts
// covers that): stand the renderer in with a component that records what it was handed.
const { rendererProps, sessionManagers } = vi.hoisted(() => ({
  rendererProps: [] as Record<string, unknown>[],
  sessionManagers: new Map<string, { connectionKind: string; connectionUri?: string; connectionKey?: string }>()
}));
vi.mock('./WidgetRenderer.svelte', () => ({
  default: (_anchor: Node, props: Record<string, unknown>) => { rendererProps.push(props); }
}));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: (id: string) => sessionManagers.get(id) }
}));

import { mount, unmount, tick } from 'svelte';
import WidgetPanel from './WidgetPanel.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  rendererProps.length = 0;
  sessionManagers.clear();
});

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

function panel(over: Record<string, unknown> = {}) {
  return {
    id: 'panel-1', kind: 'gitStatus', target: { sessionManagerId: 'sm-1', repoPath: '/home/me/src/web/' },
    ownerProcessId: 'proc-1', data: { Branch: 'main' }, connected: true, wantsConnection: true,
    stale: false, loadError: null, client: { tag: 'client' }, ...over
  };
}

function render(p: Record<string, unknown>, extra: Record<string, unknown> = {}) {
  const handlers = { onDisconnect: vi.fn(), onReconnect: vi.fn(), onClose: vi.fn(), onData: vi.fn() };
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(WidgetPanel as never, { target: host, props: { panel: p, ...handlers, ...extra } }) as Record<string, unknown>;
  return { el: host, ...handlers };
}

const button = (el: HTMLElement, label: string) =>
  el.querySelector(`button[aria-label="${label}"]`) as HTMLButtonElement | null;

describe('WidgetPanel', () => {
  it('a live local panel: kind and repo label, no host, Disconnect and Close call back with its id', async () => {
    sessionManagers.set('sm-1', { connectionKind: 'local' });
    const { el, onDisconnect, onClose, onData } = render(panel());
    await until(() => text(el).includes('git status'), 'the header');
    expect(el.querySelector('.panel-repo')?.textContent).toBe('web');
    expect(el.querySelector('.panel-host')).toBeNull();
    expect(el.querySelector('section')?.getAttribute('aria-label')).toBe('gitStatus · /home/me/src/web/');
    expect(button(el, 'Reconnect panel')).toBeNull();

    button(el, 'Disconnect panel')!.click();
    button(el, 'Close panel')!.click();
    expect(onDisconnect).toHaveBeenCalledWith('panel-1');
    expect(onClose).toHaveBeenCalledWith('panel-1');

    // The renderer gets the panel's binding, and a payload it fetched is routed back under the id.
    expect(rendererProps[0].connected).toBe(true);
    expect((rendererProps[0].client as Record<string, unknown>).tag).toBe('client');
    (rendererProps[0].onData as (d: Record<string, unknown>, r: unknown) => void)({ Branch: 'dev' }, { asked: 3 });
    expect(onData).toHaveBeenCalledWith('panel-1', { Branch: 'dev' }, { asked: 3 });
  });

  // Decision 3: by THE host-name rule, never the connection's URI.
  it('a remote panel names its host by the host-name rule', async () => {
    sessionManagers.set('sm-1', { connectionKind: 'ssh', connectionUri: 'ssh://me@box', connectionKey: 'me@box:22' });
    const { el } = render(panel());
    await until(() => el.querySelector('.panel-host') !== null, 'the host label');
    expect(el.querySelector('.panel-host')?.textContent).toBe('box');
    expect(el.querySelector('section')?.getAttribute('aria-label')).toContain(' on box');
    expect(text(el)).not.toContain('ssh://');
  });

  // Decision 7: a panel waiting for its host after a reload says so, muted, with Retry; red only once the connect failed.
  it('a panel waiting for its host says so and offers Retry, not frozen', async () => {
    const onRetryHost = vi.fn();
    const { el } = render(panel({ connected: false, wantsConnection: true, target: { sessionManagerId: '', repoPath: '/w/' } }),
      { ownerHostKey: 'me@box:22', onRetryHost });
    await until(() => el.querySelector('[data-testid="widget-panel-waiting"]') !== null, 'the waiting line');
    expect(el.querySelector('[data-testid="widget-panel-waiting"]')?.textContent?.trim()).toBe('Waiting for box…');
    expect(el.querySelector('.frozen-badge')).toBeNull();
    el.querySelector<HTMLButtonElement>('[data-testid="widget-panel-retry"]')!.click();
    expect(onRetryHost).toHaveBeenCalledWith('me@box:22');
  });

  it('a panel whose host failed to connect says it in red', async () => {
    const { el } = render(panel({ connected: false, wantsConnection: true, target: { sessionManagerId: '', repoPath: '/w/' } }),
      { ownerHostKey: 'me@box:22', ownerHostFailed: true, onRetryHost: vi.fn() });
    await until(() => el.querySelector('[data-testid="widget-panel-waiting"]') !== null, 'the waiting line');
    const line = el.querySelector('[data-testid="widget-panel-waiting"]')!;
    expect(line.textContent?.trim()).toBe('Could not reach box');
    expect(line.classList.contains('failed')).toBe(true);
  });

  it('a frozen panel shows the badge and offers Reconnect, not Disconnect', async () => {
    const { el, onReconnect } = render(panel({ connected: false, wantsConnection: false, stale: true }));
    await until(() => text(el).includes('frozen'), 'the frozen badge');
    expect(el.querySelector('.frozen-badge')?.textContent?.trim()).toBe('frozen · repo changed');
    expect(el.querySelector('section')?.classList.contains('frozen')).toBe(true);
    expect(button(el, 'Disconnect panel')).toBeNull();
    button(el, 'Reconnect panel')!.click();
    expect(onReconnect).toHaveBeenCalledWith('panel-1');
  });

  it('a failed load says so and offers a retry beside Disconnect', async () => {
    const { el, onReconnect } = render(panel({ loadError: 'not a git repository' }));
    await until(() => text(el).includes('could not load'), 'the error badge');
    expect(el.querySelector('.error-badge')?.getAttribute('title')).toBe('not a git repository');
    expect(button(el, 'Disconnect panel')).not.toBeNull();
    button(el, 'Retry panel')!.click();
    expect(onReconnect).toHaveBeenCalledWith('panel-1');
  });
});
