// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL table; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest, executeOn, setInputOf } = vi.hoisted(() => ({
  tryRequest: vi.fn(), executeOn: vi.fn(() => true), setInputOf: vi.fn()
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    desktops: [{ id: 'd1', processes: [{ id: 'p1', sessionManagerId: 'sm-1' }] }],
    activeDesktop: { id: 'd1', processes: [{ id: 'p1', sessionManagerId: 'sm-1' }] },
    activeDesktopId: 'd1', activeForegroundProcess: null, captureExecutionTarget: () => null,
    executeOn, setInputOf, execute: vi.fn(), setInput: vi.fn()
  }
}));
vi.mock('$lib/stores/console.svelte', () => ({ consoleStore: { machineShellsOf: () => [], machinesOf: () => [], targetOf: () => null } }));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: { request: vi.fn() } }));
vi.mock('$lib/stores/transfer.svelte', () => ({
  transferStore: { get: () => undefined, run: vi.fn() },
  formatBytes: () => '',
  calculateSpeed: () => 0,
  formatSpeed: () => ''
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';
import ObjectTable from '../ObjectTable.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  tryRequest.mockReset();
  executeOn.mockClear();
  setInputOf.mockClear();
  vi.useRealTimers();
});

const columns = [{ name: 'Name', label: 'Name' }, { name: 'StartType', label: 'StartType' }];
const svc = (id: string, name: string, start: string) => ({
  id, typeName: 'System.ServiceProcess.ServiceController', displayName: name, kind: 'generic',
  properties: { Name: name, StartType: start }, columns, columnValues: [name, start]
});
const rows = [svc('r1', 'Spooler', 'Automatic'), svc('r2', 'Audio', 'Manual'), svc('r3', 'Wsearch', 'Automatic')];

function mountTable(props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ObjectTable as never, { target: host, props: { objects: rows, sessionManagerId: 'sm-1', ...props } }) as Record<string, unknown>;
}

const rowNames = () => [...host!.querySelectorAll('[data-tree-row]')].map(r => r.querySelectorAll('.cell')[1]?.textContent?.trim());

describe('two-way grid', () => {
  it('sorts by a header, filters and groups inline without asking the host', async () => {
    mountTable();
    await settle();
    expect(rowNames()).toEqual(['Spooler', 'Audio', 'Wsearch']);

    (host!.querySelector('.sort-btn') as HTMLButtonElement).click();
    await settle();
    expect(rowNames()).toEqual(['Audio', 'Spooler', 'Wsearch']);

    const filter = host!.querySelector('.grid-filter') as HTMLInputElement;
    filter.value = 'StartType:auto';
    filter.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    expect(rowNames()).toEqual(['Spooler', 'Wsearch']);
    expect(host!.querySelector('[data-testid="grid-count"]')?.textContent).toContain('2 of 3');

    filter.value = '';
    filter.dispatchEvent(new Event('input', { bubbles: true }));
    const group = host!.querySelector('.grid-group select') as HTMLSelectElement;
    group.value = 'StartType';
    group.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect([...host!.querySelectorAll('[data-testid="grid-group"] .group-key')].map(g => g.textContent)).toEqual(['Manual', 'Automatic']);
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('makes the selected rows $sel on the producing session and offers "Pipe to…"', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { count: 2, missing: [], variable: 'sel' } });
    mountTable();
    await settle();

    const boxes = host!.querySelectorAll<HTMLInputElement>('[data-tree-row] .row-select');
    boxes[0].click();
    boxes[2].click();
    await new Promise(r => setTimeout(r, 200));
    await settle();

    expect(tryRequest).toHaveBeenLastCalledWith('sm:grid-select', { sessionManagerId: 'sm-1', rowIds: ['r1', 'r3'] });
    expect(host!.querySelector('[data-testid="grid-selection"]')?.textContent).toContain('2 in $sel');

    const pipe = [...host!.querySelectorAll('button')].find(b => b.textContent?.includes('Pipe to'))!;
    pipe.click();
    await vi.waitFor(() => expect(setInputOf).toHaveBeenCalledWith('p1', '$sel | '), { timeout: 5_000, interval: 10 });
  });

  // Run sends through `runOnProducer`, which reaches the desktop store by a dynamic import: how many ticks that takes
  // is not the test's to count. On a one-worker run the close landed after settle()'s six, with the command already
  // sent. The 50 ms case is a slow producer, so the wait is for the outcome, never for a number of ticks.
  it.each([0, 50])('edits a cell only through the confirmed exact command (producer answers after %i ms)', async (replyMs) => {
    if (replyMs) executeOn.mockImplementationOnce(() => new Promise(r => setTimeout(() => r(true), replyMs)) as unknown as boolean);
    tryRequest.mockImplementation(async (type: string) => {
      if (type === 'sm:grid-editable') return { ok: true, value: { cells: { r1: [{ property: 'StartType', kind: 'enum', values: ['Automatic', 'Manual', 'Disabled'] }] } } };
      if (type === 'sm:grid-edit-plan') return { ok: true, value: { editable: true, command: "Set-Service -Name 'Spooler' -StartupType Disabled" } };
      return { ok: false, error: { message: 'unexpected' } };
    });
    mountTable();
    await settle();

    host!.querySelector('.object-grid')!.dispatchEvent(new Event('pointerenter'));
    await settle();
    const cell = host!.querySelector('[data-tree-row="r1"] .cell.editable') as HTMLElement;
    expect(cell?.textContent).toBe('Automatic');
    // Name is not in the map: not editable.
    expect(host!.querySelectorAll('[data-tree-row="r1"] .cell.editable')).toHaveLength(1);

    cell.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await settle();
    const editor = host!.querySelector('.cell-editor') as HTMLSelectElement;
    editor.value = 'Disabled';
    editor.dispatchEvent(new Event('change', { bubbles: true }));
    editor.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();

    expect(tryRequest).toHaveBeenCalledWith('sm:grid-edit-plan', { sessionManagerId: 'sm-1', rowId: 'r1', property: 'StartType', value: 'Disabled' });
    expect(host!.querySelector('[data-testid="edit-confirm-command"]')?.textContent).toBe("Set-Service -Name 'Spooler' -StartupType Disabled");
    expect(executeOn).not.toHaveBeenCalled();

    const run = [...host!.querySelectorAll('[data-testid="edit-confirm"] button')].find(b => b.textContent === 'Run') as HTMLButtonElement;
    run.click();
    await vi.waitFor(() => expect(host!.querySelector('[data-testid="edit-confirm"]')).toBeNull(), { timeout: 5_000, interval: 10 });
    expect(executeOn).toHaveBeenCalledWith({ desktopId: 'd1', processId: 'p1' }, "Set-Service -Name 'Spooler' -StartupType Disabled", false);
  });

  it('says why a refused edit was refused', async () => {
    tryRequest.mockImplementation(async (type: string) => {
      if (type === 'sm:grid-editable') return { ok: true, value: { cells: { r1: [{ property: 'StartType', kind: 'string' }] } } };
      return { ok: true, value: { editable: false, reason: "'x' is not one of: Automatic, Manual" } };
    });
    mountTable();
    await settle();
    host!.querySelector('.object-grid')!.dispatchEvent(new Event('pointerenter'));
    await settle();
    (host!.querySelector('[data-tree-row="r1"] .cell.editable') as HTMLElement).dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await settle();
    const editor = host!.querySelector('.cell-editor') as HTMLInputElement;
    editor.value = 'x';
    editor.dispatchEvent(new Event('input', { bubbles: true }));
    editor.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();

    expect(host!.querySelector('[data-testid="edit-error"]')?.textContent).toContain('is not one of');
    expect(host!.querySelector('[data-testid="edit-confirm"]')).toBeNull();
  });

  it('a read-only grid (an X-ray stage) offers no selection or edits', async () => {
    mountTable({ readOnly: true, markedIds: new Set(['r2']), markedLabel: 'Dropped' });
    await settle();
    host!.querySelector('.object-grid')!.dispatchEvent(new Event('pointerenter'));
    await settle();
    expect(host!.querySelector('.row-select')).toBeNull();
    expect(tryRequest).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-tree-row="r2"]')?.classList.contains('marked')).toBe(true);
  });
});
