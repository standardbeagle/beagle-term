// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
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

import { mount, unmount, tick } from 'svelte';
import Widget from './ProcessGridWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data } }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: textContent is empty right after mount, and a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

const bodyRows = (el: HTMLElement) => Array.from(el.querySelectorAll('tbody tr')) as HTMLElement[];
const cells = (row: HTMLElement) => Array.from(row.querySelectorAll('td')).map((td) => text(td));

// Field names of ProcessFunctions.ps1's BeagleProcess rows (ProcessObjectConverter), aggregated
// under Items — the shape the widget reads (see the review: no producer emits Items today).
const pwsh = {
  Name: 'pwsh', Id: 4242, CpuPercent: 12.345, MemoryResident: 52428800, ThreadCount: 21,
  HandleCount: 600, User: 'beagle', Uptime: '01:02:03', Status: 'Running'
};

describe('ProcessGridWidget', () => {
  it('renders a realistic row: CPU to one place, memory and uptime formatted', async () => {
    const el = render({ Items: [pwsh] });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(text(el)).toContain('1 processes');
    expect(cells(bodyRows(el)[0])).toEqual(['', 'pwsh', '4242', '12.3%', '50.0 MB', '21', '600', 'beagle', '1h 2m']);
    expect((el.querySelector('.cpu-bar-fill') as HTMLElement).style.width).toBe('12.345%');
  });

  // Failed before the fix: `item.CpuPercent.toFixed(1)` threw on a row with no CPU figure
  // (a PsBash `ps` row is PID/Command), and the mount took the whole grid down.
  it('a row with no CPU figure renders "-" instead of throwing', async () => {
    const el = render({ Items: [{ Name: 'bash', Id: 7, Status: 'Sleeping' }] });
    await until(() => bodyRows(el).length === 1, 'the row');
    const row = cells(bodyRows(el)[0]);
    expect(row[3]).toBe('-');
    expect(row[4]).toBe('0 B');
    expect(row[7]).toBe('-');
    expect(text(el)).not.toContain('NaN');
  });

  it('a row with threads expands on click and collapses again', async () => {
    const el = render({
      Items: [{ ...pwsh, Threads: [{ Id: 1, State: 'Wait', CpuTime: '00:00:01', Priority: 8, WaitReason: 'UserRequest' }] }]
    });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(el.querySelector('.expand-chevron')?.textContent).toBe('▶');
    bodyRows(el)[0].click();
    await until(() => el.querySelector('.thread-row') !== null, 'the thread row');
    expect(text(el.querySelector('.thread-row') as HTMLElement)).toContain('Wait (UserRequest)');
    bodyRows(el)[0].click();
    await until(() => el.querySelector('.thread-row') === null, 'the collapse');
  });

  it('sorts by CPU and pages at 50', async () => {
    const items = Array.from({ length: 55 }, (_, i) => ({ ...pwsh, Name: `p${i}`, Id: i, CpuPercent: i }));
    const el = render({ Items: items });
    await until(() => bodyRows(el).length === 50, 'the first page');
    expect(text(el)).toContain('Page 1 of 2');
    const cpuHeader = Array.from(el.querySelectorAll('th')).find((th) => th.textContent?.startsWith('CPU%'))!;
    cpuHeader.click(); cpuHeader.click();
    await until(() => cells(bodyRows(el)[0])[1] === 'p54', 'descending CPU order');
  });

  it('the status column does not sort', async () => {
    const el = render({ Items: [pwsh, { ...pwsh, Id: 1, Name: 'a' }] });
    await until(() => bodyRows(el).length === 2, 'the rows');
    (el.querySelector('th.status-col') as HTMLElement).click();
    await tick();
    expect(el.querySelector('th.status-col .sort-indicator')?.textContent).toBe('');
  });

  it('error and empty payloads draw no table', async () => {
    let el = render({ Error: 'Access denied' });
    await until(() => text(el).includes('Access denied'), 'the error');
    expect(el.querySelector('table')).toBeNull();
    await unmount(mounted!); mounted = null; host!.remove();

    el = render({});
    await until(() => text(el).includes('0 processes'), 'the count');
    expect(el.querySelector('table')).toBeNull();
  });
});
