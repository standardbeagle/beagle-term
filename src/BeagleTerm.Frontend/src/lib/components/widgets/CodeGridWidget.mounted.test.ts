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
import Widget from './CodeGridWidget.svelte';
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

// Shape of Measure-CodeComplexity's BeagleCodeComplexity report (CodeFunctions.ps1), as the
// converter now sends it (structuredPayload: Functions stay objects, every one of them).
function complexityReport(functions: unknown[]) {
  return {
    FilePath: '/repo/src/app.ts', TotalLines: 120, CodeLines: 90, CommentLines: 10, BlankLines: 20,
    FunctionCount: functions.length, MaxComplexity: 14, AvgComplexity: 3.25, Functions: functions
  };
}

describe('CodeGridWidget', () => {
  it('a complexity report: summary cards and one row per function, past ten', async () => {
    const fns = Array.from({ length: 12 }, (_, i) => ({
      Name: `fn${i}`, CyclomaticComplexity: i + 1, LinesOfCode: 10, NestingDepth: 2, Line: i * 10
    }));
    const el = render(complexityReport(fns));
    await until(() => bodyRows(el).length === 12, 'all twelve functions');
    expect(text(el)).toContain('Complexity: app.ts');
    expect(text(el)).toContain('Avg CC 3.3');
    expect(cells(bodyRows(el)[11])).toEqual(['fn11', '12', '10', '2', '110']);
    expect((bodyRows(el)[11].querySelector('.cc-bar-fill') as HTMLElement).style.width).toBe('48%');
  });

  // Failed before the fix: the cell conversion sent each function as its "@{Name=...}" text, and
  // every string drew a row of dashes and zeros.
  it('functions that arrive as text draw no rows', async () => {
    const el = render(complexityReport(['@{Name=fn0; CyclomaticComplexity=1}', '@{Name=fn1}']));
    await until(() => text(el).includes('Complexity: app.ts'), 'the summary');
    expect(el.querySelector('table')).toBeNull();
  });

  it('symbol rows: kind icon, file name only, placeholders', async () => {
    const el = render({
      Items: [{ Kind: 'Class', Name: 'Widget', Language: 'C#', FilePath: 'C:\\repo\\src\\Widget.cs', Line: 4, Visibility: null }]
    });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(text(el)).toContain('1 symbols');
    expect(cells(bodyRows(el)[0])).toEqual(['C', 'Widget', 'C#', 'Widget.cs', '4', '-']);
    expect(bodyRows(el)[0].querySelector('td[title]')?.getAttribute('title')).toBe('C:\\repo\\src\\Widget.cs');
  });

  it('project stats flatten nested maps, and survive a list where a map was expected', async () => {
    const el = render({
      TotalFiles: 30, TotalLines: 4000,
      // PluginWidgetConverter's cell conversion turns a dictionary into a list of pair strings.
      filesByLanguage: ['[cs, 20]', '[ts, 10]']
    });
    await until(() => text(el).includes('Project Stats'), 'the title');
    const labels = Array.from(el.querySelectorAll('.summary-label')).map((s) => s.textContent);
    expect(labels).toEqual(['TotalFiles', 'TotalLines', '0', '1']);
  });

  it('error and empty payloads', async () => {
    let el = render({ Error: 'parse failed' });
    await until(() => text(el).includes('parse failed'), 'the error');
    expect(el.querySelector('table')).toBeNull();
    await unmount(mounted!); mounted = null; host!.remove();

    el = render({});
    await until(() => text(el).includes('0 symbols'), 'the count');
    expect(el.querySelector('table')).toBeNull();
  });
});
