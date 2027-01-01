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
import Widget from './HttpRequestWidget.svelte';
import type { HttpPanelClient } from '$lib/stores/http-client';
import type { RpcOutcome } from '$lib/stores/rpc';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

interface Call { method: string; params: Record<string, unknown> }

function fakeClient(answer: (method: string, params: Record<string, unknown>) => unknown): { client: HttpPanelClient; calls: Call[] } {
  const calls: Call[] = [];
  const client: HttpPanelClient = {
    target: { sessionManagerId: 'sm-1', repoPath: 'http:x' },
    connected: true,
    connect() {},
    disconnect() {},
    dispose() {},
    call<T>(method: string, params: Record<string, unknown> = {}): Promise<RpcOutcome<T>> {
      calls.push({ method, params: JSON.parse(JSON.stringify(params)) });
      return Promise.resolve({ ok: true, value: answer(method, params) as T });
    }
  };
  return { client, calls };
}

const baseData = {
  request: { method: 'GET', url: 'http://127.0.0.1:9/items', headers: [{ name: 'Accept', value: 'text/plain', enabled: true }] },
  response: { status: 200, statusText: 'OK', elapsedMs: 12, sizeBytes: 17, contentType: 'application/json', headers: [{ name: 'X-Hit', value: '1', enabled: true }], body: '{"hits":1,"items":["a"]}' }
};

function render(props: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

function q<T extends Element = HTMLElement>(testid: string): T {
  const el = host!.querySelector<T>(`[data-testid="${testid}"]`);
  if (!el) throw new Error(`no ${testid}; rendered: "${text()}"`);
  return el;
}

function type(el: HTMLInputElement | HTMLTextAreaElement, value: string): void {
  el.value = value;
  el.dispatchEvent(new Event('input', { bubbles: true }));
}

describe('HttpRequestWidget', () => {
  it('renders the response: status, time, size and a collapsible JSON body', async () => {
    const { client } = fakeClient(() => ({ items: [] }));
    render({ data: baseData, client });
    await until(() => text().includes('200'), 'status');
    expect(q('http-status').textContent).toContain('200 OK');
    expect(text()).toContain('12 ms');
    expect(text()).toContain('17 B');
    // Pretty JSON: keys rendered as a tree, not one raw line.
    expect(host!.querySelectorAll('details.json-node').length).toBeGreaterThan(0);
    expect(text()).toContain('hits');
  });

  it('an edited header is what Send sends, and the new response replaces the old', async () => {
    const { client, calls } = fakeClient((method) => method === 'http:send'
      ? { request: {}, response: { status: 201, statusText: 'Created', body: 'second', headers: [] } }
      : { items: [] });
    render({ data: baseData, client });
    await until(() => !!host!.querySelector('[data-testid="http-tab-headers"]'), 'tabs');
    q('http-tab-headers').click();
    await until(() => !!host!.querySelector('[data-testid="http-header-value"]'), 'header table');
    type(q<HTMLInputElement>('http-header-value'), 'application/json');
    q('http-add-header').click();
    await tick();
    const names = host!.querySelectorAll<HTMLInputElement>('[data-testid="http-header-name"]');
    const values = host!.querySelectorAll<HTMLInputElement>('[data-testid="http-header-value"]');
    type(names[1], 'X-Trace');
    type(values[1], 'abc');
    q('http-send').click();

    await until(() => text().includes('201'), 'second response');
    const sent = calls.find((c) => c.method === 'http:send')!;
    const request = sent.params.request as { method: string; url: string; headers: { name: string; value: string; enabled: boolean }[] };
    expect(request.method).toBe('GET');
    expect(request.url).toBe('http://127.0.0.1:9/items');
    expect(request.headers).toEqual([
      { name: 'Accept', value: 'application/json', enabled: true },
      { name: 'X-Trace', value: 'abc', enabled: true }
    ]);
    expect(sent.params.environment).toBeUndefined();
    expect(text()).toContain('second');
  });

  it('the URL box splits into query rows, and those are what is sent', async () => {
    const { client, calls } = fakeClient((m) => (m === 'http:send' ? { response: { status: 200 } } : { items: [] }));
    render({ data: { request: { url: 'http://h/' } }, client });
    await until(() => !!host!.querySelector('[data-testid="http-url"]'), 'url');
    type(q<HTMLInputElement>('http-url'), 'http://h/search?q=1&page=2');
    q('http-send').click();
    await until(() => calls.some((c) => c.method === 'http:send'), 'send');
    const request = calls.find((c) => c.method === 'http:send')!.params.request as { url: string; query: unknown[] };
    expect(request.url).toBe('http://h/search');
    expect(request.query).toEqual([{ name: 'q', value: '1', enabled: true }, { name: 'page', value: '2', enabled: true }]);
  });

  it('Copy as curl asks the host for the REDACTED form unless credentials are asked for', async () => {
    const writeText = vi.fn(() => Promise.resolve());
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const { client, calls } = fakeClient((m, p) => (m === 'http:format'
      ? { commandLine: p.includeCredentials ? "curl -H 'Authorization: Bearer t'" : "curl -H 'Authorization: REDACTED'" }
      : { items: [] }));
    render({ data: { request: { url: 'http://h/', headers: [{ name: 'Authorization', value: 'Bearer t', enabled: true }] } }, client });
    await until(() => !!host!.querySelector('[data-testid="http-copy-curl"]'), 'copy');

    q('http-copy-curl').click();
    await until(() => writeText.mock.calls.length === 1, 'first copy');
    expect(calls.find((c) => c.method === 'http:format')!.params.includeCredentials).toBe(false);
    expect(writeText).toHaveBeenLastCalledWith("curl -H 'Authorization: REDACTED'");

    const include = [...host!.querySelectorAll<HTMLInputElement>('input[type="checkbox"]')]
      .find((el) => el.parentElement?.textContent?.includes('include credentials'))!;
    include.click();
    q('http-copy-curl').click();
    await until(() => writeText.mock.calls.length === 2, 'second copy');
    expect(calls.filter((c) => c.method === 'http:format')[1].params.includeCredentials).toBe(true);
  });

  it('shows an insecure (-k) request as such', async () => {
    const { client } = fakeClient(() => ({ items: [] }));
    render({ data: { request: { url: 'https://h/', insecure: true }, response: { status: 200, insecure: true } }, client });
    await until(() => !!host!.querySelector('[data-testid="http-insecure"]'), 'insecure banner');
    expect(text()).toContain('insecure');
  });

  it('a panel hands its edits to the panel store (debounced), as data the binding persists', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      const onData = vi.fn();
      const { client } = fakeClient(() => ({ items: [] }));
      render({ data: baseData, client, onData });
      await tick();
      type(q<HTMLInputElement>('http-url'), 'http://127.0.0.1:9/other');
      expect(onData).not.toHaveBeenCalled();
      vi.advanceTimersByTime(500);
      expect(onData).toHaveBeenCalledTimes(1);
      expect((onData.mock.calls[0][0] as { request: { url: string } }).request.url).toBe('http://127.0.0.1:9/other');
    } finally {
      vi.useRealTimers();
    }
  });

  it('a restored panel says which typed credentials to re-enter, and a send clears the notice', async () => {
    const { client, calls } = fakeClient((m) => (m === 'http:send' ? { response: { status: 200, headers: [] } } : { items: [] }));
    render({
      data: { request: {
        url: 'http://h/',
        headers: [{ name: 'Authorization', value: '', enabled: true, redacted: true }, { name: 'X-Key', value: '{{secret:KEY}}', enabled: true }],
        redactedFields: ['Authorization header']
      } },
      client
    });
    await until(() => !!host!.querySelector('[data-testid="http-redacted"]'), 'redacted notice');
    expect(q('http-redacted').textContent).toContain('Authorization header');
    q('http-tab-headers').click();
    await until(() => !!host!.querySelector('[data-testid="http-header-value"]'), 'header table');
    const values = host!.querySelectorAll<HTMLInputElement>('[data-testid="http-header-value"]');
    expect(values[0].value).toBe('');
    expect(values[0].classList.contains('needs-reentry')).toBe(true);
    expect(values[1].value).toBe('{{secret:KEY}}');
    type(values[0], 'Bearer typed');
    q('http-send').click();
    await until(() => !host!.querySelector('[data-testid="http-redacted"]'), 'notice cleared');
    const sent = calls.find((c) => c.method === 'http:send')!.params.request as { headers: { value: string }[] };
    expect(sent.headers[0].value).toBe('Bearer typed');
  });

  it('saving to a collection says which typed credentials were not kept', async () => {
    const { client } = fakeClient((m) => (m === 'http:saveRequest'
      ? { saved: true, redacted: ['get: Authorization header'] }
      : { items: [] }));
    render({ data: { request: { url: 'http://h/', headers: [{ name: 'Authorization', value: 'Bearer t', enabled: true }] } }, client });
    await until(() => !!host!.querySelector('[data-testid="http-collections"]'), 'collections button');
    q('http-collections').click();
    await until(() => !!host!.querySelector('[data-testid="http-save"]'), 'save row');
    type(q<HTMLInputElement>('http-save-name'), 'get');
    type(q<HTMLInputElement>('http-save-collection'), 'api');
    q('http-save').click();
    await until(() => text().includes('without typed credentials'), 'save notice');
    expect(text()).toContain('get: Authorization header');
  });

  it('a picked environment says which variables to move into a secret, until they are moved', async () => {
    let token: Record<string, unknown> = { name: 'token', value: '', enabled: true, redacted: true };
    const base = { name: 'base', value: 'http://h', enabled: true };
    const { client, calls } = fakeClient((m) => (m === 'http:listEnvironments'
      ? { items: [{ name: 'plain', variables: [base] }, { name: 'dev', variables: [base, token] }] }
      : { response: { status: 200, elapsedMs: 1, sizeBytes: 0, headers: [] } }));
    render({ data: { request: { url: '{{base}}/a' } }, client });
    await until(() => !!host!.querySelector('[data-testid="http-environment"]'), 'environments');
    const notice = () => host!.querySelector('[data-testid="http-environment-secrets"]')?.textContent ?? '';
    // `bind:value` reads the choice through `:checked`, which happy-dom knows for inputs only.
    const select = q<HTMLSelectElement>('http-environment');
    const find = select.querySelector.bind(select);
    select.querySelector = ((s: string) => (s === ':checked' ? select.options[select.selectedIndex] ?? null : find(s))) as typeof select.querySelector;
    const pick = (name: string) => {
      select.value = name;
      select.dispatchEvent(new Event('change', { bubbles: true }));
    };
    expect(notice()).toBe('');

    pick('dev');
    await until(() => notice().includes('token'), 'the notice');
    expect(notice()).toContain('{{secret:NAME}}');
    expect(notice()).not.toContain('base');
    q('http-send').click();
    await until(() => calls.some((c) => c.method === 'http:send'), 'the send');
    expect(calls.find((c) => c.method === 'http:send')!.params.environment).toBe('dev');

    pick('plain');
    await until(() => notice() === '', 'no notice for the other environment');

    token = { name: 'token', value: '{{secret:TOKEN}}', enabled: true };
    const listed = () => calls.filter((c) => c.method === 'http:listEnvironments').length;
    const before = listed();
    pick('dev');
    await until(() => listed() > before && notice() === '', 'the edited file read again');
  });

  it('saves one request by name, and never sends its own copy of the collection', async () => {
    const { client, calls } = fakeClient(() => ({ saved: true }));
    // The listing has not arrived: this window does not know what the collection holds.
    const call = client.call.bind(client);
    client.call = ((m: string, p?: Record<string, unknown>) =>
      m === 'http:listCollections' ? new Promise(() => {}) : call(m, p)) as typeof client.call;
    render({ data: { request: { url: 'http://h/' } }, client });
    q('http-collections').click();
    await until(() => !!host!.querySelector('[data-testid="http-save"]'), 'save row');
    type(q<HTMLInputElement>('http-save-name'), 'get');
    type(q<HTMLInputElement>('http-save-collection'), 'api');
    q('http-save').click();
    await until(() => calls.some((c) => c.method.startsWith('http:save')), 'the save');
    expect(calls.find((c) => c.method.startsWith('http:save'))).toMatchObject({
      method: 'http:saveRequest',
      params: { collection: 'api', item: { name: 'get', request: { url: 'http://h/' } } }
    });
  });
});
