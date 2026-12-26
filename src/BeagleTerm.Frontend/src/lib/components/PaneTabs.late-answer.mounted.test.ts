// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * A panel's answer that arrives after the user switched tabs belongs to the panel that asked. Its view is gone by then,
 * and props read from a view that is gone name the panel drawn in its place: a rebase preview's answer once replaced the
 * status panel's contents, which then said the branch was "unknown" and clean.
 */
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

type Widget = { widget: { kind: string }; onData: (data: Record<string, unknown>) => void };
const h = vi.hoisted(() => ({ panels: [] as unknown[], widgets: [] as unknown[], applyData: vi.fn() }));

vi.mock('$lib/stores/messages', () => ({ send: () => {}, on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {}, getConnectionStatus: () => 'connected' }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { get desktops() { return [{ id: 'd1', processes: [{ id: 'tile-1', name: 'shell', type: 'pty' }] }]; } }
}));
vi.mock('$lib/stores/panel-views.svelte', () => ({ panelsOfPane: () => h.panels, closePanelView: vi.fn() }));
vi.mock('$lib/stores/widget-panels.svelte', () => ({
  widgetPanelStore: { applyData: h.applyData },
  repoLabel: (path: string) => path
}));
// The props as the widget gets them: read when used, as a component's are.
vi.mock('./widgets/WidgetRenderer.svelte', () => ({ default: (_: unknown, props: unknown) => { h.widgets.push(props); } }));
vi.mock('./surfaces/SurfaceCard.svelte', () => ({ default: () => {} }));
vi.mock('./BrowserHost.svelte', () => ({ default: () => {} }));
vi.mock('./ViewerHost.svelte', () => ({ default: () => {} }));
vi.mock('./AgentHost.svelte', () => ({ default: () => {} }));

import { createRawSnippet, mount, unmount, flushSync } from 'svelte';
import PaneTabs from './PaneTabs.svelte';
import { paneTabs } from '$lib/stores/pane-tabs.svelte';
import { widgetTabKey } from '$lib/utils/pane-tabs';

const view = (id: string, kind: string) => ({
  kind: 'widget', key: widgetTabKey(id), title: id, desktopId: 'd1',
  panel: {
    id, kind, target: { sessionManagerId: 's', repoPath: '/repo' }, data: {}, client: {}, connected: true, wantsConnection: true,
    ownerProcessId: 'proc-1', stale: false, loadError: null, args: null
  }
});

let target: HTMLElement;
let mounted: Record<string, unknown>;

beforeEach(() => {
  paneTabs.reset();
  h.panels = [view('preview', 'gitHistory'), view('status', 'gitStatus')];
  h.widgets = [];
  h.applyData.mockClear();
  target = document.createElement('div');
  document.body.appendChild(target);
  const children = createRawSnippet(() => ({ render: () => '<div>cli</div>' }));
  mounted = mount(PaneTabs, { target, props: { desktopId: 'd1', hostId: 'tile-1', owners: ['proc-1'], children } });
  flushSync();
});

afterEach(async () => {
  await unmount(mounted);
  target.remove();
});

function show(key: string) {
  target.querySelector<HTMLElement>(`[data-testid="pane-tab"][data-tab-key="${key}"]`)!.click();
  flushSync();
}

describe("a widget panel's late answer", () => {
  it.each([['another panel', widgetTabKey('status')], ['the command line', 'cli']])('goes to the panel that asked when %s is shown', (_, key) => {
    show(widgetTabKey('preview'));
    const preview = h.widgets.at(-1) as Widget;
    expect(preview.widget.kind).toBe('gitHistory');
    show(key);
    preview.onData({ rows: [] });
    expect(h.applyData.mock.calls.map(([desktop, panel]) => [desktop, panel])).toEqual([['d1', 'preview']]);
  });
});
