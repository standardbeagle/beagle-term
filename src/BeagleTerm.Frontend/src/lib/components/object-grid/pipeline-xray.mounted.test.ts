// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('$lib/stores/messages', () => ({ send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { desktops: [], activeDesktopId: 'd1', activeForegroundProcess: null } }));
vi.mock('$lib/stores/transfer.svelte', () => ({ transferStore: { get: () => undefined, run: vi.fn() }, formatBytes: () => '', calculateSpeed: () => 0, formatSpeed: () => '' }));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';
import PipelineXray from './PipelineXray.svelte';
import type { XrayReport } from '$lib/types/xray';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

const cols = [{ name: 'Name', label: 'Name' }, { name: 'CPU', label: 'CPU' }];
const proc = (id: string, name: string, cpu: string) => ({
  id, typeName: 'System.Diagnostics.Process', displayName: name, kind: 'generic', properties: { Name: name, CPU: cpu },
  columns: cols, columnValues: [name, cpu]
});

const report: XrayReport = {
  limits: { samplesPerStage: 25, bytesPerStage: 262144, identityPerStage: 10000 },
  stages: [
    { index: 0, text: 'Get-Process', captured: true, count: 3, types: [{ name: 'System.Diagnostics.Process', count: 3 }],
      properties: ['Name', 'CPU'], samples: [proc('a', 'pwsh', '20'), proc('b', 'idle', '0'), proc('c', 'code', '15')] as never,
      samplesTruncated: false, nextStage: 'filtered', dropped: 1, droppedSampleIds: ['b'] },
    { index: 1, text: 'Where CPU -gt 10', captured: true, count: 2, types: [{ name: 'System.Diagnostics.Process', count: 2 }],
      properties: ['Name', 'CPU'], samples: [proc('a', 'pwsh', '20'), proc('c', 'code', '15')] as never,
      samplesTruncated: false, nextStage: 'final', dropped: null, droppedSampleIds: [] }
  ]
};

const stopped: XrayReport = {
  limits: report.limits,
  stages: [
    { index: 0, text: 'Get-ChildItem', captured: true, count: 6, types: [], properties: [], samples: [],
      samplesTruncated: false, nextStage: 'passed', dropped: 0, droppedSampleIds: [], stoppedBy: null },
    { index: 1, text: 'Sort-Object', captured: true, count: 4, types: [], properties: ['Name', 'CPU'],
      samples: [proc('a', 'pwsh', '20'), proc('b', 'idle', '0'), proc('c', 'code', '15'), proc('d', 'node', '9')] as never,
      samplesTruncated: false, nextStage: 'stopped', dropped: 0, droppedSampleIds: [], stoppedBy: 2 },
    { index: 2, text: 'Select-Object -First 3', captured: true, count: 3, types: [], properties: [], samples: [],
      samplesTruncated: false, nextStage: 'final', dropped: null, droppedSampleIds: [] }
  ]
};

describe('pipeline x-ray strip', () => {
  it('shows a Select -First stop as a stop, never as the stage before it dropping an object', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(PipelineXray as never, { target: host, props: { report: stopped, sessionManagerId: 'sm-1', viewKey: 'e2' } }) as Record<string, unknown>;
    await settle();

    const edges = [...host.querySelectorAll('[data-testid="xray-edge"]')];
    expect(edges.map(e => e.textContent)).toEqual(['→', '⇥']);
    expect(host.querySelector('.xray-edge.filtered')).toBeNull();

    host.querySelectorAll<HTMLButtonElement>('[data-testid="xray-stage"]')[1].click();
    await settle();
    const detail = host.querySelector('[data-testid="xray-detail"]')!;
    expect(detail.querySelector('[data-testid="xray-stopped"]')?.textContent).toBe('Stopped early by Select-Object -First 3');
    expect(detail.textContent).not.toContain('Struck through');
    expect(detail.querySelectorAll('.row.marked')).toHaveLength(0);
  });


  it('shows each stage with its count and what the next stage dropped, and opens a stage\'s objects', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(PipelineXray as never, { target: host, props: { report, sessionManagerId: 'sm-1', viewKey: 'e1' } }) as Record<string, unknown>;
    await settle();

    const chips = host.querySelectorAll<HTMLButtonElement>('[data-testid="xray-stage"]');
    expect([...chips].map(c => c.querySelector('.xray-count')?.textContent)).toEqual(['3', '2']);
    expect(host.querySelector('.xray-edge.filtered')?.textContent).toBe('−1');
    expect(host.querySelector('[data-testid="xray-detail"]')).toBeNull();

    chips[0].click();
    await settle();
    const detail = host.querySelector('[data-testid="xray-detail"]')!;
    expect(detail.textContent).toContain('Process');
    expect(detail.querySelectorAll('[data-tree-row]')).toHaveLength(3);
    expect(detail.querySelector('[data-tree-row="b"]')?.classList.contains('marked')).toBe(true);
    expect(detail.querySelector('[data-tree-row="a"]')?.classList.contains('marked')).toBe(false);
    // A stage's samples are a record: nothing to select or edit.
    expect(detail.querySelector('.row-select')).toBeNull();

    chips[0].click();
    await settle();
    expect(host.querySelector('[data-testid="xray-detail"]')).toBeNull();
  });
});
