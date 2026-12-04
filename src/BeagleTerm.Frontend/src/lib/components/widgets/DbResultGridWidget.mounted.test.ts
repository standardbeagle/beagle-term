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
import Widget from './DbResultGridWidget.svelte';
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

/** Invoke-DbQuery's object (DbFunctions.ps1) as the structured payload now sends it. */
function queryResult(rowCount: number): Record<string, unknown> {
  return {
    Columns: [
      { Name: 'id', DataType: 'INTEGER', IsNullable: false, IsPrimaryKey: true },
      { Name: 'name', DataType: 'TEXT', IsNullable: true, IsPrimaryKey: false }
    ],
    Rows: Array.from({ length: rowCount }, (_, i) => ({ id: i + 1, name: i === 2 ? null : `user${i + 1}` })),
    RowCount: rowCount,
    Truncated: false,
    AffectedRows: 0,
    ExecutionTime: '1.5', // TotalMilliseconds.ToString('F1')
    Query: 'SELECT id, name FROM users',
    IsNonQuery: false,
    Error: null
  };
}

const bodyRows = (el: HTMLElement) => [...el.querySelectorAll('tbody tr')] as HTMLElement[];
const rowCells = (row: HTMLElement) => [...row.querySelectorAll('td')].map((td) => (td.textContent ?? '').trim());

describe('DbResultGridWidget', () => {
  it('renders a query result: header, stats with a unit, NULL cells', async () => {
    const el = render(queryResult(3));
    await until(() => bodyRows(el).length === 3, 'three rows');
    expect(text(el)).toContain('SELECT id, name FROM users');
    expect(text(el)).toContain('3 rows');
    // "1.5" is milliseconds; it used to be shown as a bare "in 1.5".
    expect(text(el)).toContain('in 2ms');
    expect([...el.querySelectorAll('th')].map((t) => t.textContent?.trim())).toEqual(['id', 'name']);
    expect(rowCells(bodyRows(el)[2])).toEqual(['3', 'NULL']);
    expect(bodyRows(el)[2].querySelector('.null-cell')).not.toBeNull();
    expect(el.querySelector('th.numeric')?.textContent?.trim()).toBe('id');
  });

  it('pages past fifty rows, and sorting by a header restarts at page one', async () => {
    const el = render(queryResult(60));
    await until(() => bodyRows(el).length === 50, 'the first page');
    expect(text(el)).toContain('Page 1 of 2');

    (el.querySelector('[aria-label="Next page"]') as HTMLButtonElement).click();
    await until(() => text(el).includes('Page 2 of 2'), 'page two');
    expect(bodyRows(el)).toHaveLength(10);
    expect(rowCells(bodyRows(el)[0])).toEqual(['51', 'user51']);

    const idHeader = el.querySelector('th') as HTMLElement;
    idHeader.click(); // asc
    idHeader.click(); // desc
    await until(() => text(el).includes('Page 1 of 2') && rowCells(bodyRows(el)[0]).join(' ') === '60 user60', 'descending, page one');
    expect(idHeader.textContent).toContain('▼');
  });

  it('a cell-shaped payload (columns as "@{...}" text, rows as entry strings) does not throw', async () => {
    // What the converter sent before dbResultGrid took the structured payload. isNumericType was
    // called on each column's (undefined) DataType and threw.
    const el = render({
      Columns: ['@{Name=id; DataType=INTEGER}', '@{Name=name; DataType=TEXT}'],
      Rows: Array(10).fill('System.Collections.DictionaryEntry'),
      RowCount: 15,
      ExecutionTime: '1.5'
    });
    await until(() => text(el).includes('15 rows'), 'the stats line');
    expect(el.querySelector('table')).toBeNull();
  });

  it('shows the error instead of a grid', async () => {
    const el = render({ ...queryResult(0), Error: 'no such table: users', Columns: [] });
    await until(() => text(el).includes('no such table: users'), 'the error');
    expect(el.querySelector('table')).toBeNull();
  });

  it('a non-query reports affected rows', async () => {
    const el = render({ Query: 'DELETE FROM t', IsNonQuery: true, AffectedRows: 4, ExecutionTime: 0.4 });
    await until(() => text(el).includes('4 rows affected'), 'the affected count');
    expect(el.querySelector('table')).toBeNull();
  });

  it('an empty payload says 0 rows', async () => {
    const el = render({});
    await until(() => text(el).includes('0 rows'), 'the empty stats');
    expect(el.querySelector('table')).toBeNull();
  });

  it('the query toggle expands the query text', async () => {
    const el = render(queryResult(1));
    await until(() => el.querySelector('.query-toggle') !== null, 'the query toggle');
    expect(el.querySelector('.query-text.expanded')).toBeNull();
    (el.querySelector('.query-toggle') as HTMLButtonElement).click();
    await until(() => el.querySelector('.query-text.expanded') !== null, 'the expanded query');
  });
});
