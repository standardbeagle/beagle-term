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
import Widget from './ApiResponseWidget.svelte';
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

/** Invoke-Api's object as ApiObjectConverter now sends it (structured payload, timing in ms). */
const structured = {
  StatusCode: 201,
  StatusDescription: 'Created',
  Headers: { 'Content-Type': 'application/json', 'X-Request-Id': 'abc' },
  Body: '{"id":7}',
  RawBody: '{"id":7}',
  ContentType: 'application/json',
  ContentLength: 8,
  Timing: { Total: 150, ServerProcessing: 100, ContentDownload: 20 },
  Request: {
    Method: 'post', Uri: 'https://api.example.test/items',
    Headers: { Accept: 'application/json' }, Body: '{"a":1}', ContentType: 'application/json'
  },
  Method: 'POST',
  Url: 'https://api.example.test/items',
  Duration: '00:00:00.1500000'
};

describe('ApiResponseWidget', () => {
  it('renders the request line, status, size and timing of a real response', async () => {
    const el = render(structured);
    await until(() => text(el).includes('201'), 'the status');
    expect(text(el)).toContain('POST');
    expect(text(el)).toContain('https://api.example.test/items');
    expect(text(el)).toContain('Created');
    expect(text(el)).toContain('8 bytes');
    expect(text(el)).toContain('150ms');
    expect(text(el)).toContain('server 100ms / download 20ms');
    expect(el.querySelector('.body-viewer')?.textContent).toBe('{"id":7}');
  });

  it('headers and the request body are collapsed until toggled', async () => {
    const el = render(structured);
    await until(() => text(el).includes('Response Headers'), 'the header toggle');
    expect(el.querySelector('.headers-table')).toBeNull();

    const toggle = [...el.querySelectorAll('.collapse-toggle')]
      .find((b) => b.textContent?.includes('Response Headers')) as HTMLButtonElement;
    toggle.click();
    await until(() => el.querySelector('.headers-table') !== null, 'the header table');
    expect([...el.querySelectorAll('.headers-table tr')].map((r) => [...r.children].map((c) => c.textContent?.trim()))).toContainEqual(['X-Request-Id', 'abc']);

    const bodyToggle = [...el.querySelectorAll('.collapse-toggle')]
      .find((b) => b.textContent?.includes('Request Body')) as HTMLButtonElement;
    bodyToggle.click();
    await until(() => el.querySelectorAll('.body-viewer').length === 2, 'the request body');
    // A JSON request body is pretty-printed.
    expect(el.querySelector('.request-section .body-viewer')?.textContent).toBe('{\n  "a": 1\n}');
  });

  it('a cell-shaped payload (request and timing as record text, headers as pair strings) still renders', async () => {
    // What the converter sent before apiResponse took the structured payload: reading
    // `.Method.toUpperCase()` off the request's text threw and the widget never rendered.
    const el = render({
      StatusCode: 404,
      Headers: ['[Content-Type, text/plain]'],
      Body: 'not found',
      Request: 'ApiRequest { Method = GET, Uri = https://x.test/ }',
      Timing: 'ApiTimingInfo { Total = 00:00:00.0100000 }'
    });
    await until(() => text(el).includes('404'), 'the status');
    expect(text(el)).toContain('not found');
    expect(text(el)).not.toContain('NaN');
    expect(el.querySelector('.request-section')).toBeNull();
    expect(text(el)).not.toContain('Response Headers');
  });

  it('an empty payload shows status 0 and nothing else', async () => {
    const el = render({});
    await until(() => text(el).length > 0, 'any render');
    expect(text(el)).toBe('0');
  });
});
