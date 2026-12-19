// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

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

const rerunCheck = vi.fn();
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { rerunCheck: (...a: unknown[]) => rerunCheck(...a) } }));

import { mount, unmount, tick } from 'svelte';
import Widget from './ChecksWidget.svelte';
import { checksStore } from '$lib/stores/checks.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  checksStore.reset();
  rerunCheck.mockReset();
});

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

const client = {
  target: { sessionManagerId: 'sm-a', repoPath: '/repo' },
  connected: true, connect() {}, disconnect() {}, dispose() {}, call: vi.fn()
};

function failedBuild(over: Record<string, unknown> = {}) {
  return {
    id: 'c1', kind: 'build', tool: 'dotnet', state: 'failed', startedAt: new Date().toISOString(), durationMs: 2300,
    command: 'dotnet build', argv: ['dotnet', 'build'], cwd: '/repo/app', repoRoot: '/repo', processId: 'p1', sessionManagerId: 'sm-a',
    counts: { errors: 1, warnings: 0, passed: 0, failed: 0, skipped: 0 },
    diagnostics: [{ file: 'Program.cs', line: 3, col: 9, severity: 'error', code: 'CS1002', message: '; expected' }],
    failedTests: [], ...over
  };
}

async function render(data: Record<string, unknown>, onOpen?: (p: string, l?: number) => void): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data, client, onOpen } }) as Record<string, unknown>;
  await tick();
  return host;
}

describe('ChecksWidget', () => {
  it('shows a failed build as findings — counts and diagnostic, no alarm — and opens file:line in the run directory', async () => {
    checksStore.changed({ sessionManagerId: 'sm-a', run: failedBuild({ outcome: { outcome: 'failed-verdict', cause: 'errors', alerts: false } }) });
    const onOpen = vi.fn();
    const el = await render({}, onOpen);
    const row = el.querySelector('[data-testid="check-row"]')!;
    expect(row.getAttribute('data-state')).toBe('failed');
    // The build ran and found errors in the code: a verdict, so the ring rests and nothing asks for attention.
    expect(row.querySelector('.state-ring')?.getAttribute('data-state')).toBe('ready');
    expect(row.getAttribute('data-tone')).toBe('finding');
    expect(el.querySelector('[data-testid="check-counts"]')?.textContent).toBe('1 error');
    const loc = el.querySelector<HTMLButtonElement>('[data-testid="check-diagnostic-location"]')!;
    expect(loc.textContent).toBe('Program.cs:3:9');
    loc.click();
    expect(onOpen).toHaveBeenCalledWith('/repo/app/Program.cs', 3);
  });

  it('a run the machinery failed (the daemon says it alerts) is the alarm: red counts, a ring that asks', async () => {
    checksStore.changed({ sessionManagerId: 'sm-a', run: failedBuild({ kind: 'test', tool: 'testwalk', exitCode: 2,
      counts: { errors: 0, warnings: 0, passed: 0, failed: 0, skipped: 0 }, diagnostics: [],
      outcome: { outcome: 'infra-failed', cause: 'harness-unreadable', alerts: true } }) });
    const el = await render({});
    const row = el.querySelector('[data-testid="check-row"]')!;
    expect(row.querySelector('.state-ring')?.getAttribute('data-state')).toBe('needs-input');
    expect(row.getAttribute('data-tone')).toBe('alarm');
  });

  it('lists failed tests by name and reruns the recorded command', async () => {
    checksStore.changed({ sessionManagerId: 'sm-a', run: failedBuild({ kind: 'test', tool: 'vitest', diagnostics: [],
      counts: { failed: 1, passed: 4 }, failedTests: [{ name: 'math > adds', message: 'expected 3' }] }) });
    rerunCheck.mockResolvedValue({ ok: true });
    const el = await render({});
    expect(el.querySelector('[data-testid="check-failed-test"]')?.textContent).toContain('math > adds');
    el.querySelector<HTMLButtonElement>('[data-testid="check-rerun"]')!.click();
    expect(rerunCheck).toHaveBeenCalledTimes(1);
    expect(rerunCheck.mock.calls[0][0]).toMatchObject({ command: 'dotnet build', cwd: '/repo/app' });
  });

  it('a running row is working and cannot be rerun; another repository is not shown', async () => {
    checksStore.changed({ sessionManagerId: 'sm-a', run: failedBuild({ state: 'running' }) });
    checksStore.changed({ sessionManagerId: 'sm-a', run: failedBuild({ id: 'o', tool: 'cargo', repoRoot: '/elsewhere' }) });
    const el = await render({});
    expect(el.querySelectorAll('[data-testid="check-row"]')).toHaveLength(1);
    expect(el.querySelector('.state-ring')?.getAttribute('data-state')).toBe('working');
    expect(el.querySelector<HTMLButtonElement>('[data-testid="check-rerun"]')!.disabled).toBe(true);
  });

  it('falls back to the panel data (a restored check:list) before the store has the host', async () => {
    const el = await render({ runs: [failedBuild({ state: 'passed', counts: { warnings: 2 } })] });
    expect(el.querySelector('[data-testid="check-counts"]')?.textContent).toBe('2 warnings');
  });

  it('says so when nothing has been seen', async () => {
    const el = await render({});
    expect(el.textContent).toContain('No builds, tests or lints');
  });
});
