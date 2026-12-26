// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
// The ticks are a SvelteMap: the server build's is a plain Map, which redraws nothing.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));
// What a press would reach; not under test here.
vi.mock('$lib/stores/process.svelte', () => ({ processStore: { sendInput: vi.fn() } }));
const mockOpenPage = vi.hoisted(() => vi.fn(async () => null as string | null));
vi.mock('$lib/stores/browser-open', () => ({ openPage: (...a: unknown[]) => mockOpenPage(...(a as [])) }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { desktops: [], locateDaemonProcessPane: () => undefined, activeDesktopId: 'd1', setActiveDesktop: vi.fn() }
}));
vi.mock('$lib/stores/connection.svelte', () => ({ processConnectionKey: () => 'local' }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: () => undefined, managersOn: () => [] } }));

import { mount, unmount, tick } from 'svelte';
import SurfaceCard from './SurfaceCard.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { shownIn } from '../../../test-setup/program-page';
import { tableTicks } from '$lib/stores/table-ticks.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';

// A published widget as the daemon sends it: the typed table it rebuilt (surface.publish).
const widget = (seq: number, rows: Array<{ id: string; status?: string; message: string }>, extra: Record<string, unknown> = {}) => ({
  id: 'agnt.incidents', ownerProcessId: 'p1', kind: 'table', placement: 'panel', state: 'fresh', seq, published: true,
  title: 'Incidents', emitter: { name: 'agnt' }, actions: [],
  data: {
    columns: [{ key: 'message', label: 'Message' }, { key: 'count', label: 'Count', align: 'right' }],
    rows: rows.map((r, i) => ({ id: r.id, ...(r.status ? { status: r.status } : {}), cells: { message: r.message, count: i + 1 } })),
    caption: `${rows.length} open`
  },
  ...extra
});

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  surfaces.reset();
  tableTicks.reset();
  mockTryRequest.mockReset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

/** Mounts a card that follows the store's copy, the way SurfaceStrip draws it. */
async function render(raw: Record<string, unknown>, sessionId = 'sm1'): Promise<{ el: HTMLElement; update: (next: Record<string, unknown>) => Promise<void> }> {
  surfaces.changed({ sessionId, surface: raw });
  const props = $state({ surface: surfaces.get(sessionId, 'p1', raw.id as string)! });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(SurfaceCard, { target: host, props });
  await tick();
  return {
    el: host,
    async update(next) {
      surfaces.changed({ sessionId, surface: next });
      props.surface = surfaces.get(sessionId, 'p1', next.id as string)!;
      await tick();
    }
  };
}

describe('SurfaceCard: a published widget', () => {
  it('draws the typed rows with their status, the column alignment and the caption', async () => {
    const { el } = await render(widget(1, [{ id: 'a', status: 'error', message: 'TypeError' }, { id: 'b', message: 'ok now' }]));

    const rows = el.querySelectorAll('tbody tr');
    expect(rows).toHaveLength(2);
    expect(rows[0].getAttribute('data-status')).toBe('error');
    expect(rows[0].getAttribute('data-row-id')).toBe('a');
    expect(rows[0].querySelector('.status-dot')?.getAttribute('aria-label')).toBe('error');
    expect(rows[1].hasAttribute('data-status')).toBe(false);
    expect(rows[1].querySelector('.status-dot')).toBeNull();
    expect([...rows[0].querySelectorAll('td')].map((td) => td.textContent?.trim())).toEqual(['TypeError', '1']);
    expect((el.querySelectorAll('th')[1] as HTMLElement).style.textAlign).toBe('right');
    expect(el.querySelector('.caption')?.textContent).toBe('2 open');
  });

  it('replaces in place on a republish: the same rows keep their elements, nothing is torn down', async () => {
    const { el, update } = await render(widget(1, [{ id: 'a', message: 'first' }, { id: 'b', message: 'second' }]));
    const card = el.querySelector('section.surface');
    const rowB = el.querySelector('tr[data-row-id="b"]');

    await update(widget(2, [{ id: 'b', status: 'warn', message: 'second, again' }, { id: 'c', message: 'third' }]));

    expect(el.querySelector('section.surface')).toBe(card);
    expect(el.querySelector('tr[data-row-id="b"]')).toBe(rowB);
    expect(rowB?.getAttribute('data-status')).toBe('warn');
    expect(rowB?.textContent).toContain('second, again');
    expect(el.querySelector('tr[data-row-id="a"]')).toBeNull();
    expect([...el.querySelectorAll('tbody tr')].map((r) => r.getAttribute('data-row-id'))).toEqual(['b', 'c']);
  });

  it('ignores a late frame older than what it shows', async () => {
    const { el, update } = await render(widget(5, [{ id: 'a', message: 'newest' }]));
    await update(widget(4, [{ id: 'a', message: 'stale' }]));
    expect(el.querySelector('tbody')?.textContent).toContain('newest');
  });

  it('shows an ended widget as ended, with no actions', async () => {
    const { el } = await render(widget(1, [{ id: 'a', message: 'x' }], {
      state: 'closed', actions: []
    }));
    expect(el.querySelector('.badge')?.textContent).toBe('ended');
    expect(el.querySelector('.acts')).toBeNull();
  });

  it('draws a published list with its item status', async () => {
    const { el } = await render({
      id: 'agnt.procs', ownerProcessId: 'p1', kind: 'list', placement: 'panel', state: 'fresh', seq: 1, published: true,
      actions: [], data: { items: [{ id: 'dev', label: 'dev', detail: ':5173', badge: 'up', status: 'ok' }] }
    });
    const li = el.querySelector('.items li');
    expect(li?.getAttribute('data-status')).toBe('ok');
    expect(li?.querySelector('.status-dot')).not.toBeNull();
    expect(li?.textContent).toContain(':5173');
  });

  it('still draws an ordinary table of plain record rows', async () => {
    const { el } = await render({
      id: 't', ownerProcessId: 'p1', kind: 'table', placement: 'panel', state: 'fresh', seq: 1, actions: [],
      data: { rows: [{ name: 'a', size: 1 }] }
    });
    expect([...el.querySelectorAll('th')].map((th) => th.textContent)).toEqual(['name', 'size']);
    expect(el.querySelector('tbody td')?.textContent?.trim()).toBe('a');
  });
});

describe('SurfaceCard: a table made at the prompt', () => {
  const table = (seq: number, extra: Record<string, unknown> = {}) => widget(seq, [
    { id: '0', message: 'pear' }, { id: '1', message: 'apple' }, { id: '2', message: '<b>fig</b>' }
  ], { id: 'tbl', carrier: 'prompt', ...extra });
  const pick = (state: string, rows?: string[], id = 'k1') => ({ pick: { id, state, rows } });
  const ticks = (el: HTMLElement) => [...el.querySelectorAll<HTMLInputElement>('tbody input[type="checkbox"]')];
  const button = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('[data-testid="use-ticked"]')!;
  const shown = (el: HTMLElement) => [...el.querySelectorAll('tbody tr')].map((r) => r.getAttribute('data-row-id'));
  const heading = (el: HTMLElement, label: string) => [...el.querySelectorAll<HTMLButtonElement>('th button')].find((b) => b.textContent?.startsWith(label))!;

  it('has no ticks unless its command waits, sorts by its headings, and shows a cell as text', async () => {
    const { el } = await render(table(1));
    expect(ticks(el)).toHaveLength(0);
    expect(button(el)).toBeNull();
    expect(el.querySelector('tbody b')).toBeNull();
    expect(el.querySelector('tbody')?.textContent).toContain('<b>fig</b>');

    heading(el, 'Message').click();
    await tick();
    expect(shown(el)).toEqual(['2', '1', '0']);
    expect(el.querySelector('th')?.getAttribute('aria-sort')).toBe('ascending');
  });

  it('an ordinary published table keeps its own order: no sorting, no ticks', async () => {
    const { el } = await render(widget(1, [{ id: 'a', message: 'x' }]));
    expect(el.querySelector('th button')).toBeNull();
    expect(ticks(el)).toHaveLength(0);
  });

  it('sends the ticked rows, in the order they are shown, to the wait that asked', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    const { el, update } = await render(table(1, pick('waiting')));
    expect(button(el).disabled).toBe(true);
    ticks(el)[0].click();
    ticks(el)[1].click();
    heading(el, 'Message').click();
    await tick();
    expect(button(el).disabled).toBe(false);

    button(el).click();
    await tick();
    expect(mockTryRequest).toHaveBeenCalledWith('surface:usePick',
      { sessionManagerId: 'sm1', ownerProcessId: 'p1', id: 'tbl', pickId: 'k1', rows: ['1', '0'] });

    await update(table(2, pick('returned', ['1', '0'])));
    expect(button(el).disabled).toBe(true);
    expect(ticks(el).every((t) => t.disabled)).toBe(true);
    expect(el.querySelector('[data-testid="table-pick"]')?.textContent).toContain('2 rows returned');
  });

  it('works from the keyboard: one tick is in the tab order and the arrows move it', async () => {
    const { el } = await render(table(1, pick('waiting')));
    expect(ticks(el).map((t) => t.tabIndex)).toEqual([0, -1, -1]);
    ticks(el)[0].focus();
    ticks(el)[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }));
    await tick();
    expect(document.activeElement).toBe(ticks(el)[1]);
    expect(ticks(el).map((t) => t.tabIndex)).toEqual([-1, 0, -1]);
  });

  it('ticks a range with Shift, and all of them from the heading', async () => {
    const { el } = await render(table(1, pick('waiting')));
    ticks(el)[0].click();
    ticks(el)[2].dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, shiftKey: true }));
    await tick();
    expect(ticks(el).every((t) => t.checked)).toBe(true);
    el.querySelector<HTMLInputElement>('[data-testid="tick-all"]')!.click();
    await tick();
    expect(ticks(el).some((t) => t.checked)).toBe(false);
  });

  it('a new wait starts with nothing ticked, and one that ended takes no more', async () => {
    const { el, update } = await render(table(1, pick('waiting')));
    ticks(el)[0].click();
    await tick();
    expect(ticks(el)[0].checked).toBe(true);
    await update(table(2, pick('waiting', undefined, 'k2')));
    expect(ticks(el).some((t) => t.checked)).toBe(false);
    ticks(el)[0].click();
    await update(table(3, pick('cancelled', undefined, 'k2')));
    expect(button(el).disabled).toBe(true);
    expect(el.querySelector('[data-testid="table-pick"]')?.getAttribute('data-state')).toBe('cancelled');
  });

  it("another command's table is not sorted by the last one's column; the same columns keep the order", async () => {
    const { el, update } = await render(table(1));
    heading(el, 'Message').click();
    await tick();
    expect(shown(el)).toEqual(['2', '1', '0']);
    await update(table(2));
    expect(shown(el)).toEqual(['2', '1', '0']);

    const next = table(3);
    await update({ ...next, data: { ...next.data, columns: [{ key: 'message', label: 'Name' }] } });
    expect(shown(el)).toEqual(['0', '1', '2']);
    expect(el.querySelector('th')?.getAttribute('aria-sort')).toBe('none');
  });

  it('says why when the daemon refused, until the next wait', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'backend', message: 'The command is no longer waiting for rows', payload: { code: 'pick-ended' } } });
    const { el, update } = await render(table(1, pick('waiting')));
    ticks(el)[0].click();
    await tick();
    button(el).click();
    await vi.waitFor(() => expect(el.querySelector('[role="alert"]')?.textContent).toContain('no longer waiting'));
    await update(table(2, pick('waiting', undefined, 'k2')));
    expect(el.querySelector('[role="alert"]')).toBeNull();
  });
});

describe('SurfaceCard: an open action', () => {
  const card = (target: string) => ({
    id: 'sb-glow', ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', state: 'fresh', seq: 1,
    data: { markdown: 'Contact sheet' },
    actions: [{ id: 'open', label: 'Open it', effect: { type: 'open', target } }]
  });
  const pressOpen = async (el: HTMLElement) => {
    [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Open it')!.click();
    // The press imports the desktop store and awaits the opener; settle until the button is free again.
    await vi.waitFor(async () => {
      await tick();
      expect(el.querySelector('.acts button')?.hasAttribute('disabled')).toBe(false);
    });
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  };

  beforeEach(() => mockOpenPage.mockClear());

  it('a web address goes to the page opener with the surface host', async () => {
    const { el } = await render(card('https://github.com/standardbeagle/beagle-term/pull/250'));
    await pressOpen(el);
    expect(mockOpenPage).toHaveBeenCalledWith({ url: 'https://github.com/standardbeagle/beagle-term/pull/250', sessionManagerId: 'sm1' });
    expect(el.querySelector('.error')).toBeNull();
  });

  it('a page that did not open is shown on the card', async () => {
    mockOpenPage.mockResolvedValueOnce('The page could not be opened.');
    const { el } = await render(card('https://example.com/'));
    await pressOpen(el);
    expect(el.querySelector('.error')?.textContent).toBe('The page could not be opened.');
  });

  it('a target it cannot open is an error on the card, not a silent no-op', async () => {
    const { el } = await render(card('mailto:me@example.com'));
    await pressOpen(el);
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('cannot be opened');
    expect(mockOpenPage).not.toHaveBeenCalled();
  });

  it('a path with no viewer mounted says so rather than doing nothing', async () => {
    const { el } = await render(card('/home/dev/contact-sheet.png'));
    await pressOpen(el);
    expect(el.querySelector('[role="alert"]')?.textContent).toBe('Files cannot be opened from here.');
  });
});

describe('an answered question', () => {
  const form = (seq: number, review?: 'pending' | 'submitted') => ({
    id: 'ask', ownerProcessId: 'p1', kind: 'form', placement: 'panel', state: 'fresh', seq, title: 'Ship it?',
    data: { fields: [{ name: 'why', type: 'text' }] },
    actions: [
      { id: 'approve', label: 'Approve', effect: { type: 'event' } },
      { id: 'plan', label: 'Open the plan', effect: { type: 'open', target: 'https://example.com/' } }
    ],
    ...(review ? { review: { state: review, since: '2026-12-01T09:00:00Z' } } : {})
  });
  const buttons = (el: HTMLElement) => [...el.querySelectorAll('.acts button')].map((b) => b.textContent?.trim());
  const field = (el: HTMLElement) => el.querySelector<HTMLInputElement>('.fields input')!;

  it('takes no second answer, and takes one again once its emitter posts it again', async () => {
    const { el, update } = await render(form(1, 'pending'));
    expect(buttons(el)).toEqual(['Approve', 'Open the plan']);
    expect(field(el).disabled).toBe(false);

    await update(form(2, 'submitted'));
    expect(buttons(el)).toEqual(['Open the plan']);
    expect(field(el).disabled).toBe(true);

    await update(form(3));
    expect(buttons(el)).toEqual(['Approve', 'Open the plan']);
    expect(field(el).disabled).toBe(false);
  });
});

describe('SurfaceCard: a page', () => {
  const HASH = 'e'.repeat(64);
  const html = '<!doctype html><title>Backlog</title><h1>Two layouts</h1>';
  const page = (extra: Record<string, unknown> = {}) => ({
    id: 'design', ownerProcessId: 'p1', kind: 'frame', placement: 'panel', state: 'fresh', seq: 1, title: 'Two layouts', emitter: { name: 'claude' },
    actions: [{ id: 'approve', label: 'Approve', style: 'primary' }, { id: 'reject', label: 'Reject' }],
    data: { html, fields: [{ name: 'comment', label: 'Anything else', type: 'textarea' }] }, ...extra
  });

  it('is there to read, with its decision and a field for own words under it, sent together', async () => {
    const { el } = await render(page());
    expect(shownIn(el.querySelector('iframe'))).toContain('Two layouts');
    const words = el.querySelector('textarea')!;
    words.value = 'the left one';
    words.dispatchEvent(new Event('input', { bubbles: true }));
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Approve')!.click();
    await vi.waitFor(() => expect(mockTryRequest).toHaveBeenCalled());
    expect(JSON.stringify(mockTryRequest.mock.calls[0])).toContain('the left one');
  });

  it('is fetched from its host when it is only named', async () => {
    mockTryRequest.mockImplementation(async (method: string) =>
      method === 'page:read' ? { ok: true, value: { hash: HASH, offset: 0, bytes: html.length, data: btoa(html) } } : { ok: true, value: {} });
    const { el } = await render(page({ data: { page: { hash: HASH, bytes: html.length } } }));
    await vi.waitFor(() => expect(shownIn(el.querySelector('iframe'))).toContain('Two layouts'));
    expect(mockTryRequest).toHaveBeenCalledWith('page:read', { sessionManagerId: 'sm1', hash: HASH, offset: 0 });
  });

  it('an interview about a report shows the report beside its questions; one without shows only the questions', async () => {
    const interview = (data: Record<string, unknown>) => page({
      id: 'iv', actions: [],
      data: { app: 'beagle-interview/1', round: 1, status: 'asking', title: 'Layout', questions: [{ id: 'which', kind: 'choice', title: 'Which layout?', options: [{ id: 'a', label: 'Board' }, { id: 'b', label: 'List' }] }], html, ...data }
    });
    const { el, update } = await render(interview({ report: true }));
    await vi.waitFor(() => expect(el.textContent).toContain('Which layout?'), { timeout: 10_000 });
    expect(shownIn(el.querySelector('iframe'))).toContain('Two layouts');
    await update({ ...interview({}), seq: 2 });
    expect(el.querySelector('iframe')).toBeNull();
    expect(el.textContent).toContain('Which layout?');
  });
});

describe('a pressed button', () => {
  const page = (seq: number, extra: Record<string, unknown> = {}) => ({
    id: 'pictures', ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', state: 'fresh', seq, title: 'Pictures',
    updatedAt: '2026-12-01T09:00:00Z', emitter: { name: 'claude' }, data: { markdown: 'Two pictures' },
    actions: [
      { id: 'ship', label: 'Looks good', style: 'primary', effect: { type: 'event' } },
      { id: 'change', label: 'Needs changes', effect: { type: 'event' } }
    ],
    ...extra
  });
  const button = (el: HTMLElement, label: string) =>
    [...el.querySelectorAll<HTMLButtonElement>('.acts button')].find((b) => b.textContent?.includes(label))!;
  const told = (el: HTMLElement) => el.querySelector('[data-testid="surface-told"]')?.textContent?.trim();
  const settle = async () => { await new Promise((r) => setTimeout(r)); await tick(); };

  it('is marked at once, quiets the others and says who was told', async () => {
    let reply!: (v: unknown) => void;
    mockTryRequest.mockReturnValue(new Promise((r) => (reply = r)));
    const { el } = await render(page(1));
    button(el, 'Looks good').click();
    await tick();
    expect(button(el, 'Looks good').getAttribute('aria-pressed')).toBe('true');
    expect(button(el, 'Needs changes').disabled).toBe(true);
    expect(told(el)).toBe('Sending to claude…');

    reply({ ok: true, value: {} });
    await settle();
    expect(told(el)).toBe('Sent to claude: “Looks good”.');
    button(el, 'Looks good').click();
    button(el, 'Needs changes').click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledTimes(1);
  });

  it('says why the page stays, once it is answered', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    const kept = (el: HTMLElement) => el.querySelector('[data-testid="surface-keep"]')?.textContent;
    const { el } = await render(page(1, { keep: 'You compare it tomorrow' }));
    expect(kept(el)).toBeUndefined();
    button(el, 'Looks good').click();
    await settle();
    expect(kept(el)).toBe('Kept open: You compare it tomorrow');
  });

  it('is still marked in a window opened later, and changing it is a step of its own', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'You answered this already', payload: { code: 'answer-given' } } })
      .mockResolvedValue({ ok: true, value: {} });
    const { el, update } = await render(page(1, { chosen: { actionId: 'ship', at: '2026-12-01T09:01:00Z' } }));
    expect(told(el)).toBe('Sent to claude: “Looks good”.');

    button(el, 'Change answer').click();
    await tick();
    button(el, 'Looks good').click(); // the same one, not heard yet: the daemon has it
    await settle();
    expect(el.querySelector('[role="alert"]')).toBeNull();
    expect(told(el)).toBe('Sent to claude: “Looks good”.');

    button(el, 'Change answer').click();
    await tick();
    button(el, 'Needs changes').click();
    await settle();
    expect(mockTryRequest).toHaveBeenLastCalledWith('surface:action', expect.objectContaining({ actionId: 'change', change: true }));
    await update(page(2, { chosen: { actionId: 'change' } }));
    expect(told(el)).toBe('Sent to claude: “Needs changes”.');
    expect(button(el, 'Looks good').className, 'the one passed over keeps no colour of its own').not.toMatch(/primary/);
    button(el, 'Change answer').click();
    await tick();
    expect(button(el, 'Looks good').className, 'open again').toMatch(/primary/);
  });

  it('calls a terminal named by its command line what the lists call it', async () => {
    const line = 'pwsh -NoLogo -NoProfile -NoExit -Command ./report.ps1';
    processActivity.apply({ processId: 'p1', state: 'idle', name: line, nameSource: 'command', commandLine: line });
    try {
      const { el } = await render(page(1, { emitter: { name: line }, chosen: { actionId: 'ship' } }));
      expect(told(el)).toBe('Sent to pwsh: “Looks good”.');
    } finally {
      processActivity.reset();
    }
  });

  it('says when it did not arrive, and can be pressed again', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'The terminal that asked has ended, so nobody got this', payload: { code: 'owner-gone' } } });
    const { el } = await render(page(1));
    button(el, 'Looks good').click();
    await settle();
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('Not sent to claude. The terminal that asked has ended');
    expect(button(el, 'Looks good').disabled).toBe(false);
    expect(told(el)).toBe('');
  });

  it('says so when it did not arrive, also when the page was posted again meanwhile', async () => {
    let reply!: (v: unknown) => void;
    mockTryRequest.mockReturnValue(new Promise((r) => (reply = r)));
    const { el, update } = await render(page(1));
    button(el, 'Looks good').click();
    await tick();
    await update(page(2, { updatedAt: '2026-12-01T09:05:00Z' }));
    reply({ ok: false, error: { message: 'It is full', payload: { code: 'queue-full' } } });
    await settle();
    expect(el.querySelector('[role="alert"]')?.textContent).toBe('Not sent to claude. It is full');
    await update(page(3, { updatedAt: '2026-12-01T09:06:00Z' }));
    expect(el.querySelector('[role="alert"]')?.textContent).toBe('Not sent to claude. It is full');
  });

  it('does not call an answer unsent that got no reply', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'timeout', message: 'timed out', payload: undefined } });
    const { el } = await render(page(1));
    button(el, 'Looks good').click();
    await settle();
    expect(el.querySelector('[role="alert"]')?.textContent).toBe('Its computer has not confirmed it, so it may or may not have arrived');
  });

  it('says once that nothing was sent while its host is away', async () => {
    const { el } = await render(page(1), 'host:u@away:22');
    button(el, 'Looks good').click();
    await settle();
    expect(el.querySelector('[role="alert"]')?.textContent).toBe('Not sent: its computer is away. Send it again when it is connected');
  });

  it('stops changing the answer when its terminal asks again', async () => {
    const { el, update } = await render(page(1, { chosen: { actionId: 'ship' } }));
    button(el, 'Change answer').click();
    await tick();
    await update(page(2));
    await update(page(3, { chosen: { actionId: 'ship' } }));
    expect(told(el)).toBe('Sent to claude: “Looks good”.');
  });

  it('is a new question once its emitter posts a new page', async () => {
    const { el, update } = await render(page(1, { chosen: { actionId: 'ship' } }));
    await update(page(2, { updatedAt: '2026-12-01T09:05:00Z', data: { markdown: 'Three pictures' } }));
    expect(told(el)).toBe('');
    expect(button(el, 'Looks good').disabled).toBe(false);
  });
});
