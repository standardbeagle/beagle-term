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
import Widget from './ServiceGridWidget.svelte';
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
const headers = (el: HTMLElement) => Array.from(el.querySelectorAll('th')).map((th) => text(th));

// Field names of ServiceFunctions.ps1's BeagleService / BeagleServiceLog rows.
const nginx = {
  Name: 'nginx', DisplayName: 'nginx', Status: 'Running', StartType: 'Automatic', Target: 'multi-user',
  Pid: 812, Uptime: '2.03:00:00', MemoryBytes: 2048, CpuPercent: 0.5, Ports: [80],
  Description: null, User: 'root', ExecStart: null, RestartCount: 0, HealthStatus: null
};

describe('ServiceGridWidget', () => {
  it('service rows: badge, pid, memory, cpu, uptime', async () => {
    const el = render({ Items: [nginx] });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(text(el)).toContain('1 services');
    expect(cells(bodyRows(el)[0])).toEqual(['', 'nginx', 'Automatic', '812', '2.0 KB', '0.5%', 'root', '2d 3h']);
  });

  it('a stopped service with no pid, memory or cpu shows placeholders, not NaN', async () => {
    const el = render({ Items: [{ Name: 'cron', Status: 'Stopped', StartType: 'Disabled', Pid: null, MemoryBytes: null, CpuPercent: null }] });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(cells(bodyRows(el)[0])).toEqual(['', 'cron', 'Disabled', '-', '0 B', '0.0%', '-', '-']);
  });

  it('log entries switch the columns', async () => {
    const el = render({
      Items: [{ Timestamp: 'not-a-date', Level: 'Error', Message: 'segfault', Unit: 'nginx.service' }]
    });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(text(el)).toContain('1 log entries');
    expect(headers(el)).toEqual(['Timestamp', 'Level', 'Message', 'Unit']);
    expect(cells(bodyRows(el)[0])).toEqual(['not-a-date', 'Error', 'segfault', 'nginx.service']);
  });

  it('sorting by name, and the status column stays unsortable', async () => {
    const el = render({ Items: [nginx, { ...nginx, Name: 'apache' }] });
    await until(() => bodyRows(el).length === 2, 'the rows');
    (el.querySelector('th.status-col') as HTMLElement).click();
    await tick();
    expect(cells(bodyRows(el)[0])[1]).toBe('nginx');
    const nameHeader = Array.from(el.querySelectorAll('th')).find((th) => th.textContent?.startsWith('Name'))!;
    nameHeader.click();
    await until(() => cells(bodyRows(el)[0])[1] === 'apache', 'ascending name order');
  });

  it('error and empty payloads draw no table', async () => {
    let el = render({ Error: 'systemctl not found' });
    await until(() => text(el).includes('systemctl not found'), 'the error');
    expect(el.querySelector('table')).toBeNull();
    await unmount(mounted!); mounted = null; host!.remove();

    el = render({});
    await until(() => text(el).includes('0 services'), 'the count');
    expect(el.querySelector('table')).toBeNull();
  });
});
