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
import Widget from './NetworkGridWidget.svelte';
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

// Field names of NetworkFunctions.ps1's BeagleNetConnection / NetInterface / PingResult rows.
describe('NetworkGridWidget', () => {
  it('connections: local and remote endpoints, a pid when there is no process name', async () => {
    const el = render({
      Items: [
        { Protocol: 'TCP', LocalAddress: '127.0.0.1', LocalPort: 5280, RemoteAddress: '127.0.0.1', RemotePort: 51000,
          State: 'Established', ProcessId: 99, ProcessName: null },
        { Protocol: 'UDP', LocalAddress: '0.0.0.0', LocalPort: 53, RemoteAddress: null, RemotePort: null,
          State: 'Listen', ProcessId: null, ProcessName: null }
      ]
    });
    await until(() => bodyRows(el).length === 2, 'the rows');
    expect(text(el)).toContain('2 connections');
    expect(cells(bodyRows(el)[0])).toEqual(['TCP', '127.0.0.1:5280', '127.0.0.1:51000', 'Established', '99']);
    expect(cells(bodyRows(el)[1])).toEqual(['UDP', '0.0.0.0:53', '-', 'Listen', '-']);
  });

  // Failed before the fix: a row with no error counters summed undefined + undefined to NaN.
  it('an interface with no error counters shows 0 errors, not NaN', async () => {
    const el = render({
      Items: [{ Name: 'eth0', MacAddress: '00:11:22:33:44:55', IPv4Address: '10.0.0.2', Speed: 1_000_000_000,
        BytesSent: 2048, BytesReceived: 0, IsUp: true }]
    });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(text(el)).toContain('1 interfaces');
    expect(cells(bodyRows(el)[0])).toEqual(['', 'eth0', '10.0.0.2', '00:11:22:33:44:55', '1 Gbps', '2.0 KB', '0 B', '0']);
    expect(text(el)).not.toContain('NaN');
  });

  it('ping: RTT bars scale to the slowest reply, and a lost reply is "-" and FAIL', async () => {
    const el = render({
      Items: [
        { Target: '1.1.1.1', RoundtripMs: 10, Ttl: 57, Success: true, Sequence: 1 },
        { Target: '1.1.1.1', RoundtripMs: 20, Ttl: 57, Success: true, Sequence: 2 },
        { Target: '1.1.1.1', RoundtripMs: null, Ttl: null, Success: false, Sequence: 3 }
      ]
    });
    await until(() => bodyRows(el).length === 3, 'the rows');
    expect(text(el)).toContain('3 ping results');
    const fills = Array.from(el.querySelectorAll('.rtt-bar-fill')) as HTMLElement[];
    expect(fills.map((f) => f.style.width)).toEqual(['50%', '100%']);
    expect(cells(bodyRows(el)[2])).toEqual(['3', '1.1.1.1', '-', '-', 'FAIL']);
  });

  it('error and empty payloads draw no table', async () => {
    let el = render({ Error: 'ping: unknown host' });
    await until(() => text(el).includes('unknown host'), 'the error');
    expect(el.querySelector('table')).toBeNull();
    await unmount(mounted!); mounted = null; host!.remove();

    el = render({});
    await until(() => text(el).includes('0 connections'), 'the count');
    expect(el.querySelector('table')).toBeNull();
  });
});
