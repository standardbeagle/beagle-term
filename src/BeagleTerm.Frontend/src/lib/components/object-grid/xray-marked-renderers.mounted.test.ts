// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

/**
 * "Struck through: dropped by the next stage" holds in EVERY renderer the X-ray detail hands a stage's samples to,
 * not only the generic grid: a stage of files renders as a FileListing (in any of its five modes), a stage of
 * column-less rows as the one-line fallback list. Both used to draw every row plain.
 */

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn(async () => ({ ok: false, error: { message: 'no backend in this test' } })) }));
vi.mock('$lib/stores/messages', () => ({ send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { desktops: [], activeDesktopId: 'd1', activeForegroundProcess: null, captureExecutionTarget: () => null }
}));
vi.mock('$lib/stores/transfer.svelte', () => ({ transferStore: { get: () => undefined, run: vi.fn() }, formatBytes: () => '', calculateSpeed: () => 0, formatSpeed: () => '' }));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';
import PipelineXray from './PipelineXray.svelte';
import { fileViewModeStore } from '../file-listing/file-view-mode.svelte';
import type { XrayReport, XrayStage } from '$lib/types/xray';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  fileViewModeStore.resetForTests();
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

const file = (id: string, name: string, length: number) => ({
  id, typeName: 'System.IO.FileInfo', displayName: name, kind: 'fileInfo', path: `/home/me/${name}`,
  properties: { Name: name, Length: length, LastWriteTime: '2026-11-25T10:52:00', UnixMode: '-rw-r--r--' },
  actions: []
});

const scalar = (id: string, text: string) => ({ id, typeName: 'System.Int32', displayName: text, kind: 'generic', properties: {} });

function report(samples: unknown[], droppedSampleIds: string[]): XrayReport {
  const first: XrayStage = {
    index: 0, text: 'source', captured: true, count: samples.length, types: [], properties: [],
    samples: samples as never, samplesTruncated: false, nextStage: 'filtered', dropped: droppedSampleIds.length, droppedSampleIds
  };
  const last: XrayStage = { ...first, index: 1, text: 'filter', nextStage: 'final', dropped: null, droppedSampleIds: [] };
  return { limits: { samplesPerStage: 25, bytesPerStage: 262144, identityPerStage: 10000 }, stages: [first, last] };
}

async function openFirstStage(r: XrayReport, viewKey = 'e1'): Promise<Element> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(PipelineXray as never, { target: host, props: { report: r, sessionManagerId: 'sm-1', viewKey } }) as Record<string, unknown>;
  await settle();
  host.querySelector<HTMLButtonElement>('[data-testid="xray-stage"]')!.click();
  await settle();
  return host.querySelector('[data-testid="xray-detail"]')!;
}

const rowOf = (root: Element, id: string) => root.querySelector(`[data-tree-row="${id}"], [data-file-id="${id}"]`);

describe('x-ray strikes dropped rows in every renderer', () => {
  it.each(['long', 'grid', 'tree', 'columns', 'tiles'] as const)('a stage of files in %s mode: the FileListing marks the dropped entry', async (mode) => {
    // A listing that never picked a mode opens in the store's: one fresh listing per mode.
    fileViewModeStore.resetForTests(mode);
    const detail = await openFirstStage(report(
      [file('f-1', 'big.log', 9000), file('f-2', 'tiny.txt', 12), file('f-3', 'mid.md', 400)], ['f-2']), `e-${mode}`);
    expect(detail.querySelector('[data-testid="file-listing"]')?.getAttribute('data-file-mode')).toBe(mode);
    const dropped = rowOf(detail, 'f-2');
    expect(dropped, 'the dropped entry is drawn').not.toBeNull();
    expect(dropped!.classList.contains('fl-marked')).toBe(true);
    expect(dropped!.getAttribute('title')).toBe('Dropped by the next stage');
    expect(rowOf(detail, 'f-1')!.classList.contains('fl-marked')).toBe(false);
    expect(rowOf(detail, 'f-1')!.hasAttribute('title')).toBe(false);
  });

  it('a stage of column-less rows: the fallback list marks the dropped row', async () => {
    const detail = await openFirstStage(report([scalar('s-1', '3'), scalar('s-2', '6'), scalar('s-3', '9')], ['s-1', 's-3']));
    const rows = [...detail.querySelectorAll('.fallback-row')];
    expect(rows.map(r => r.querySelector('.fallback-name')?.textContent)).toEqual(['3', '6', '9']);
    expect(rows.map(r => r.classList.contains('marked'))).toEqual([true, false, true]);
    expect(rows[0].getAttribute('title')).toBe('Dropped by the next stage');
    expect(rows[1].hasAttribute('title')).toBe(false);
  });
});
