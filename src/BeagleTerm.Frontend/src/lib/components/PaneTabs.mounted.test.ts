// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * A pane as a tab group (model `pane-tabs`): no panel, no bar — the pane is its CLI. A posted panel takes the
 * pane and the CLI becomes the tab beside it, kept mounted behind it (so its terminal keeps its rows). A tab's
 * × closes in one press; the console's CLI has none; ⇱ opens the move-out menu.
 */
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  panels: [] as unknown[],
  processes: [] as Record<string, unknown>[],
  closePanelView: vi.fn(async (): Promise<string | null> => null),
  toast: vi.fn(),
  closeCliTab: vi.fn(),
  peelTab: vi.fn(() => 'panel-1'),
  peelCli: vi.fn(),
  closeAct: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({ send: () => {}, on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/pane-header', () => ({
  processHeaderName: (p: { name?: string; cliRole?: string }) => (p.cliRole === 'cli' ? 'Console' : p.name ?? 'Terminal')
}));
vi.mock('$lib/stores/console-identity', () => ({
  isConsole: (p?: { cliRole?: string }) => p?.cliRole === 'cli', consoleConnecting: () => false
}));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: h.toast } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { get desktops() { return [{ id: 'd1', processes: h.processes }]; } }
}));
vi.mock('$lib/stores/panel-views.svelte', () => ({
  panelsOfPane: () => h.panels,
  closePanelView: h.closePanelView,
  opensBeside: (s: { carrier?: string }) => s.carrier === 'prompt'
}));
vi.mock('$lib/stores/pane-tab-peel', () => ({
  cliCanLeave: (id: string) => h.processes.find((p) => p.id === id)?.cliRole !== 'cli',
  closeCliTab: h.closeCliTab,
  peelCli: h.peelCli,
  peelTab: h.peelTab,
  putBack: vi.fn(),
  PEEL_TARGETS: [
    { id: 'pane-right', label: 'Pane right', key: 'r' },
    { id: 'dock', label: 'Dock', key: 'd' }
  ]
}));
vi.mock('$lib/stores/process-drag-live', () => ({
  processDrag: { current: null, press: vi.fn(), registerZone: () => () => {} }
}));
vi.mock('./surfaces/SurfaceCard.svelte', () => ({ default: () => {} }));
vi.mock('$lib/stores/process-close', () => ({ closeActFor: () => ({ label: 'Close', title: 'Close', run: h.closeAct }) }));
vi.mock('./BrowserHost.svelte', () => ({ default: () => {} }));
vi.mock('./ViewerHost.svelte', () => ({ default: () => {} }));
vi.mock('./AgentHost.svelte', () => ({ default: () => {} }));
vi.mock('./widgets/WidgetPanelView.svelte', () => ({ default: () => {} }));

import { createRawSnippet, mount, unmount, flushSync } from 'svelte';
import PaneTabs from './PaneTabs.svelte';
import { paneTabs } from '$lib/stores/pane-tabs.svelte';
import { processTabKey, surfaceTabKey } from '$lib/utils/pane-tabs';
import { moveInto, paneHeaderSlots } from '$lib/stores/pane-header-slots.svelte';

const usageKey = surfaceTabKey('proc-1', 'usage');
const usage = { kind: 'surface', key: usageKey, title: 'AI usage', surface: { id: 'usage', state: 'live' } };

let target: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const cli = createRawSnippet(() => ({ render: () => '<div data-testid="the-cli">cli</div>' }));

function render() {
  target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(PaneTabs, { target, props: { desktopId: 'd1', hostId: 'tile-1', owners: ['proc-1'], children: cli } });
  flushSync();
  return target;
}

const tabs = (el: HTMLElement) => [...el.querySelectorAll<HTMLElement>('[data-testid="pane-tab"]')];

beforeEach(() => {
  paneTabs.reset();
  h.panels = [];
  h.processes = [{ id: 'tile-1', name: 'ai-usage', type: 'pty' }];
  vi.clearAllMocks();
  h.closePanelView.mockImplementation(async () => null);
});

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  target?.remove();
  target = null;
});

describe('PaneTabs', () => {
  it('with no panel there is no bar: the pane is its CLI', () => {
    const el = render();
    expect(el.querySelector('[data-testid="pane-tabs"]')).toBeNull();
    expect(el.querySelector('[data-testid="the-cli"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="pane-cli-view"]')!.hasAttribute('inert')).toBe(false);
  });

  it.each([['cli', true], ['extra-shell', false], [undefined, false]])('the tab of a %s host wears the console\'s icon: %s', (cliRole, is) => {
    h.panels = [usage];
    h.processes = [{ id: 'tile-1', name: 'pwsh', type: 'powershell', cliRole }];
    const [cliTab] = tabs(render());
    expect(!!cliTab.querySelector('[data-testid="console-icon"]')).toBe(is);
    expect(cliTab.textContent!.includes('Console')).toBe(is);
  });

  it('a posted panel takes the pane; the CLI is the tab beside it, kept mounted behind it', () => {
    h.panels = [usage];
    const el = render();
    const [cliTab, panelTab] = tabs(el);
    expect(cliTab.dataset.tabKey).toBe('cli');
    expect(cliTab.textContent).toContain('ai-usage');
    expect(panelTab.getAttribute('aria-selected')).toBe('true');
    expect(el.querySelector('[data-testid="pane-panel-view"]')!.getAttribute('data-tab-key')).toBe(usageKey);
    const cliView = el.querySelector('[data-testid="pane-cli-view"]')!;
    expect(cliView.hasAttribute('inert')).toBe(true);
    expect(cliView.querySelector('[data-testid="the-cli"]')).not.toBeNull();
  });

  it('a table made at the prompt gets a pane of its own beside it, once; narrow, it is a tab', async () => {
    const tableKey = surfaceTabKey('proc-1', 'tbl');
    h.panels = [{ kind: 'surface', key: tableKey, title: 'Get-Process', surface: { id: 'tbl', state: 'fresh', carrier: 'prompt' } }];
    const width = vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockReturnValue(900);
    try {
      render();
      await Promise.resolve();
      expect(h.peelTab).toHaveBeenCalledExactlyOnceWith('d1', 'tile-1', tableKey);

      // Put back as a tab, it stays one: it is not new to the pane.
      await unmount(mounted!);
      render();
      await Promise.resolve();
      expect(h.peelTab).toHaveBeenCalledTimes(1);

      await unmount(mounted!);
      paneTabs.reset();
      width.mockReturnValue(500);
      const el = render();
      await Promise.resolve();
      expect(h.peelTab).toHaveBeenCalledTimes(1);
      expect(tabs(el)[1].getAttribute('aria-selected')).toBe('true');
    } finally {
      width.mockRestore();
    }
  });

  it('one click switches; arrows move between tabs', () => {
    h.panels = [usage];
    const el = render();
    tabs(el)[0].click();
    flushSync();
    expect(tabs(el)[0].getAttribute('aria-selected')).toBe('true');
    expect(el.querySelector('[data-testid="pane-panel-view"]')).toBeNull();
    tabs(el)[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    flushSync();
    expect(tabs(el)[1].getAttribute('aria-selected')).toBe('true');
  });

  it("a panel tab's × closes the panel in one press, and nothing else", () => {
    h.panels = [usage];
    const el = render();
    tabs(el)[1].querySelector<HTMLElement>('[data-testid="pane-tab-close"]')!.click();
    expect(h.closePanelView).toHaveBeenCalledWith(usageKey, ['d1']);
    expect(h.closeCliTab).not.toHaveBeenCalled();
  });

  it('a host that does not answer keeps the panel a tab, behind the user\'s choice, and says why', async () => {
    h.panels = [usage];
    h.closePanelView.mockImplementation(async () => 'The host did not answer.');
    const el = render();
    tabs(el)[1].querySelector<HTMLElement>('[data-testid="pane-tab-close"]')!.click();
    await Promise.resolve(); await Promise.resolve();
    flushSync();
    expect(h.toast).toHaveBeenCalledWith('The panel is still open', 'The host did not answer.', 'warning');
    expect(tabs(el)).toHaveLength(2);
    expect(tabs(el)[1].getAttribute('aria-selected')).toBe('true');
  });

  it("the CLI tab's × closes its view through closeCliTab (the command runs on), never the panel", () => {
    h.panels = [usage];
    const el = render();
    const x = tabs(el)[0].querySelector<HTMLElement>('[data-testid="pane-tab-close"]')!;
    expect(x.hasAttribute('data-panel-close')).toBe(true);
    x.click();
    expect(h.closeCliTab).toHaveBeenCalledWith('d1', 'tile-1', [usageKey]);
    expect(h.closePanelView).not.toHaveBeenCalled();
  });

  it("the desktop console's CLI tab has no × and no ⇱: its panels leave instead", () => {
    h.processes = [{ id: 'tile-1', name: 'pwsh', type: 'powershell', cliRole: 'cli' }];
    h.panels = [usage];
    const el = render();
    expect(tabs(el)[0].textContent).toContain('Console');
    expect(tabs(el)[0].querySelector('[data-testid="pane-tab-close"]')).toBeNull();
    expect(tabs(el)[1].querySelector('[data-testid="pane-tab-peel"]')).not.toBeNull();
  });

  it('⇱ opens the move-out menu, and a target peels the tab there', () => {
    h.panels = [usage];
    const el = render();
    tabs(el)[1].querySelector<HTMLElement>('[data-testid="pane-tab-peel"]')!.click();
    flushSync();
    const item = document.querySelector<HTMLElement>('[data-testid="pane-tab-peel-dock"]');
    expect(item).not.toBeNull();
    item!.click();
    flushSync();
    expect(h.peelTab).toHaveBeenCalledWith('d1', 'tile-1', usageKey, 'dock');
  });

  it("a tile's own header IS its CLI tab: one row, one name, and Move then × as on every tab", () => {
    h.panels = [usage];
    const el = render();
    const slot = paneHeaderSlots.slotOf('tile-1');
    expect(slot, 'the tab row offers the tile its header slot').not.toBeNull();
    const header = document.createElement('div');
    header.dataset.testid = 'the-tile-header';
    header.textContent = 'beagle buildhost3';
    const home = document.createElement('div');
    home.append(header);
    document.body.append(home);
    const lent = moveInto(header, slot);
    flushSync();
    const cliTab = tabs(el)[0];
    expect(cliTab.querySelector('[data-testid="the-tile-header"]')).not.toBeNull();
    // The header brings the name and ⋯; the tab draws Move and × after it, in the order every tab has them.
    const order = [...cliTab.querySelectorAll('[data-testid="the-tile-header"], [data-testid="pane-tab-peel"], [data-testid="pane-tab-close"]')]
      .map((e) => (e as HTMLElement).dataset.testid);
    expect(order).toEqual(['the-tile-header', 'pane-tab-peel', 'pane-tab-close']);
    expect(el.querySelector('[data-testid="pane-cli-view"] [data-testid="the-tile-header"]')).toBeNull();
    lent.destroy();
    home.remove();
  });

  it('a page folded in is a tab: drawn by its own host, closed by its own Close in one press', () => {
    const key = processTabKey('browser-1');
    h.panels = [usage, { kind: 'process', key, title: 'app', processId: 'browser-1', type: 'browser' }];
    const el = render();
    const page = tabs(el)[2];
    expect(page.dataset.tabKind).toBe('process');
    expect(page.textContent).toContain('app');
    page.click();
    flushSync();
    expect(el.querySelector('[data-testid="pane-panel-view"]')!.getAttribute('data-tab-key')).toBe(key);
    page.querySelector<HTMLElement>('[data-testid="pane-tab-close"]')!.click();
    expect(h.closeAct).toHaveBeenCalledTimes(1);
    expect(h.closePanelView).not.toHaveBeenCalled();
  });

  it("the CLI tab's Move works with the CLI in front too: its panel keeps the pane", () => {
    h.panels = [usage];
    const el = render();
    tabs(el)[0].click();
    flushSync();
    tabs(el)[0].querySelector<HTMLElement>('[data-testid="pane-tab-peel"]')!.click();
    flushSync();
    document.querySelector<HTMLElement>('[data-testid="pane-tab-peel-dock"]')!.click();
    flushSync();
    expect(h.peelCli).toHaveBeenCalledWith('d1', 'tile-1', usageKey, 'dock');
  });
});

