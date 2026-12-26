// @vitest-environment happy-dom
/**
 * Settings → Remote access: what the page shows about a paired device never claims more than was confirmed. A failed scope
 * change leaves the box as the list says, here and on a web host on another computer, and a list that could not be read
 * is not "no devices".
 */
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const request = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', () => ({ request }));

import { mount, unmount } from 'svelte';
import RemoteAccessSettings from './RemoteAccessSettings.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  request.mockReset();
});

const device = { id: 'd_one', label: 'Phone', fingerprint: 'ab', scopes: ['terminal'], createdAt: '2026-01-01T00:00:00Z', lastSeenAt: '2026-01-01T00:00:00Z', connected: 0 };

function render(answers: Record<string, () => unknown>) {
  request.mockImplementation(async (type: string) => {
    if (answers[type]) return answers[type]();
    if (type === 'remote:status') return { tailscale: { state: 'missing', dnsName: null, serving: false, url: null }, host: { running: false, port: null, url: null } };
    if (type === 'remote:hostWebHosts') return { hosts: [{ connectionKey: 'me@server:22', hostLabel: 'server', webHosts: [{ id: 'wh-1', origin: 'https://server.example' }] }] };
    return { devices: [] };
  });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(RemoteAccessSettings, { target: host }) as Record<string, unknown>;
}
const box = () => host!.querySelector<HTMLInputElement>('[data-testid="remote-other-full-terminal"]');
const fail = () => {
  throw new Error('That web host did not confirm the change.');
};

describe('devices of a web host on another computer', () => {
  it('puts a box back when the change was not confirmed', async () => {
    render({ 'remote:hostDevices': () => ({ devices: [device] }), 'remote:hostSetScope': fail });
    await vi.waitFor(() => expect(box()?.checked).toBe(true));
    box()!.click();
    await vi.waitFor(() => expect(host!.querySelector('[data-testid="remote-problem"]')).not.toBeNull());
    await vi.waitFor(() => expect(box()!.checked).toBe(true));
  });

  it('does not say there are no devices when the list could not be read', async () => {
    render({ 'remote:hostDevices': fail });
    await vi.waitFor(() => expect(host!.textContent).toContain('has not been read'));
    expect(host!.textContent).not.toContain('No devices paired with it yet.');
  });
});

describe('devices of this computer', () => {
  const at = (testid: string) => host!.querySelector<HTMLInputElement>(`[data-testid="${testid}"]`);

  it.each([
    ['remote-full-terminal', 'remote:setFullTerminal', true],
    ['remote-start-agents', 'remote:setStartAgents', false],
    ['remote-files', 'remote:setFiles', false],
    ['remote-chats', 'remote:setChats', false],
    ['remote-approve', 'remote:setApprove', false]
  ])('puts %s back when the change failed', async (testid, type, was) => {
    render({ 'remote:devices': () => ({ devices: [device] }), [type]: fail });
    await vi.waitFor(() => expect(at(testid)?.disabled).toBe(false));
    expect(at(testid)!.checked).toBe(was);
    at(testid)!.click();
    await vi.waitFor(() => expect(host!.querySelector('[data-testid="remote-problem"]')).not.toBeNull());
    await vi.waitFor(() => expect(at(testid)!.checked).toBe(was));
  });

  it('shows what the list says when a change took effect but its reply was lost', async () => {
    let scopes = device.scopes;
    render({
      'remote:devices': () => ({ devices: [{ ...device, scopes }] }),
      'remote:setFiles': () => {
        scopes = [...scopes, 'files'];
        return fail();
      }
    });
    await vi.waitFor(() => expect(at('remote-files')?.disabled).toBe(false));
    at('remote-files')!.click();
    await vi.waitFor(() => expect(host!.querySelector('[data-testid="remote-problem"]')).not.toBeNull());
    await vi.waitFor(() => expect(at('remote-files')!.checked).toBe(true));
  });
});

describe('the address on the tailnet', () => {
  it.each([true, false])('without a web host, still published: %s', async (unanswered) => {
    render({
      'remote:status': () => ({
        tailscale: { state: 'running', dnsName: 'box.example.ts.net', serving: false, unanswered, url: 'https://box.example.ts.net:8443/' },
        host: { running: false, port: null, url: null },
        pages: null
      })
    });
    await vi.waitFor(() => expect(host!.querySelector('[data-testid="remote-start"]')).not.toBeNull());
    expect(host!.querySelector('[data-testid="remote-unanswered"]') !== null).toBe(unanswered);
    expect(host!.textContent?.includes('Not published')).toBe(!unanswered);
  });
});

describe('pages from this computer', () => {
  const at = (testid: string) => host!.querySelector<HTMLElement>(`[data-testid="${testid}"]`);
  const published = (state: string, serving: boolean, open: number[] = [], more: number[] = [], lost: number[] = []) => ({
    tailscale: { state: 'running', dnsName: 'box.example.ts.net', serving: true, url: 'https://box.example.ts.net:8443/' },
    host: { running: true, port: 5290, url: 'http://127.0.0.1:5290/' },
    pages: { state, serving, port: 5291, open, more, lost }
  });

  it.each([
    ['off', false, true, false],
    ['closed', false, true, false],
    ['on', true, false, true],
    ['broken', false, true, true],
    ['taken', false, false, false],
    ['taken', true, false, true],
    ['unknown', true, false, false]
  ])('%s, served %s: Turn on %s, Turn off %s', async (state, serving, on, off) => {
    render({ 'remote:status': () => published(state, serving) });
    await vi.waitFor(() => expect(at('remote-pages-state')?.dataset.state).toBe(state));
    expect(at('remote-pages-on') !== null).toBe(on);
    expect(at('remote-pages-off') !== null).toBe(off);
  });

  it.each([
    ['off', [], [8444, 8445, 8446, 8447], 'Open four addresses in your tailnet for pages from this computer', 'ports 8444, 8445, 8446 and 8447'],
    ['off', [], [8444], 'Open one address in your tailnet for pages from this computer', 'port 8444'],
    ['on', [8444], [8445, 8446, 8447], 'Open three more addresses in your tailnet', 'ports 8445, 8446 and 8447'],
    ['on', [8444, 8445, 8447], [8446], 'Open one more address in your tailnet', 'port 8446']
  ])('%s with %j: the button says how many addresses it opens, and which', async (state, open, more, button, ports) => {
    render({ 'remote:status': () => published(state, state === 'on', open, more) });
    await vi.waitFor(() => expect(at('remote-pages-on')?.textContent?.trim()).toBe(button));
    expect(host!.textContent).toContain(`for ${ports}. Each page`);
    expect(host!.textContent?.includes('starts the web host again')).toBe(state === 'off');
  });

  it('says how many pages can be open, and offers nothing when all addresses are', async () => {
    render({ 'remote:status': () => published('on', true, [8444, 8445, 8446, 8447]) });
    await vi.waitFor(() => expect(at('remote-pages-state')?.textContent).toContain('up to 4 pages at once'));
    expect(at('remote-pages-on')).toBeNull();
  });

  it('says which address something else uses now, and leaves it out with a press', async () => {
    render({
      'remote:status': () => published('on', true, [8445, 8446, 8447], [], [8444]),
      'remote:pagesOn': () => published('on', true, [8445, 8446, 8447])
    });
    await vi.waitFor(() => expect(at('remote-pages-lost')?.textContent).toContain('port 8444'));
    expect(at('remote-pages-on')?.textContent?.trim()).toBe('Leave out port 8444');
    await vi.waitFor(() => expect((at('remote-pages-on') as HTMLButtonElement).disabled).toBe(false));
    at('remote-pages-on')!.click();
    await vi.waitFor(() => expect(at('remote-pages-lost')).toBeNull());
    expect(at('remote-pages-on')).toBeNull();
  });

  it('asks for nothing before the press, and shows what is on after a failure', async () => {
    let state = 'off';
    render({
      'remote:status': () => published(state, false),
      'remote:pagesOn': () => {
        state = 'taken';
        throw new Error('Port 8444 is used.');
      }
    });
    await vi.waitFor(() => expect((at('remote-pages-on') as HTMLButtonElement | null)?.disabled).toBe(false));
    expect(request.mock.calls.some(([type]) => type === 'remote:pagesOn')).toBe(false);
    at('remote-pages-on')!.click();
    await vi.waitFor(() => expect(at('remote-problem')?.textContent).toContain('Port 8444 is used.'));
    expect(at('remote-pages-state')!.dataset.state).toBe('taken');
  });

  it('is not offered while the web host is not published', async () => {
    render({});
    await vi.waitFor(() => expect(at('remote-status')).not.toBeNull());
    expect(at('remote-pages-state')).toBeNull();
  });
});
