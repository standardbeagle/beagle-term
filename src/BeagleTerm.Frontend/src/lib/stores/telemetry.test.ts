import { beforeEach, describe, expect, it, vi } from 'vitest';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const { send, tryRequest } = vi.hoisted(() => ({ send: vi.fn(), tryRequest: vi.fn() }));
vi.mock('./messages', () => ({ send, on: vi.fn(() => () => {}), onConnectionChange: vi.fn(() => () => {}), discardQueued: vi.fn() }));
vi.mock('./rpc', () => ({ tryRequest }));

import { KNOWN_WIDGET_KINDS, telemetryStore, widgetKey, type TelemetryStatus } from './telemetry.svelte';

const status = (mode: TelemetryStatus['mode']): TelemetryStatus => ({
  mode, reason: null, dryRun: false, collectorLive: false, endpoint: 'https://x/', installId: null,
  decidedAt: null, queued: 0, schemaVersion: 1,
});

beforeEach(() => {
  send.mockClear();
  tryRequest.mockReset();
  telemetryStore._setStatus(null);
});

describe('telemetry store', () => {
  it('sends nothing until the backend says it is counting', () => {
    telemetryStore.note('panel.editor');
    telemetryStore._setStatus(status('off'));
    telemetryStore.note('panel.editor');
    telemetryStore._setStatus(status('disabled'));
    telemetryStore.note('panel.editor');
    expect(send).not.toHaveBeenCalled();
  });

  it('reports a key at most once a minute while counting', () => {
    telemetryStore._setStatus(status('on'));
    telemetryStore.note('panel.editor');
    telemetryStore.note('panel.editor');
    telemetryStore.note('panel.viewer');
    expect(send).toHaveBeenCalledTimes(2);
    expect(send).toHaveBeenCalledWith('telemetry:note', { key: 'panel.editor' });
  });

  it('shows the card only when the backend says so, not because the question is unanswered', () => {
    expect(telemetryStore.askNow).toBe(false);
    telemetryStore._setStatus(status('ask'));
    expect(telemetryStore.askNow).toBe(false);
    telemetryStore._setStatus({ ...status('ask'), askNow: true });
    expect(telemetryStore.askNow).toBe(true);
    telemetryStore._setStatus(status('on'));
    expect(telemetryStore.askNow).toBe(false);
  });

  it('offers nothing until the backend answered, and nothing in a build without usage statistics', () => {
    expect(telemetryStore.offered).toBe(false);
    telemetryStore._setStatus({ ...status('disabled'), reason: 'unavailable' });
    expect(telemetryStore.offered).toBe(false);
    expect(telemetryStore.askNow).toBe(false);
    telemetryStore.note('panel.editor');
    expect(send).not.toHaveBeenCalled();
    telemetryStore._setStatus({ ...status('disabled'), reason: 'env' });
    expect(telemetryStore.offered).toBe(true);
  });

  it('carries the answer to the backend and shows what it decided', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: status('off') });
    await telemetryStore.decide(false);
    expect(tryRequest).toHaveBeenCalledWith('telemetry:decide', { allow: false });
    expect(telemetryStore.status?.mode).toBe('off');
  });

  it('closes the card at once, and gives no answer', async () => {
    telemetryStore._setStatus({ ...status('ask'), askNow: true });
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'no' } });
    const closing = telemetryStore.close();
    expect(telemetryStore.askNow).toBe(false);
    await closing;
    expect(telemetryStore.askNow).toBe(false);
    expect(tryRequest.mock.calls).toEqual([['telemetry:close', {}]]);
    telemetryStore.note('panel.editor');
    expect(send).not.toHaveBeenCalled();
  });

  it("never sends a widget kind's own name unless it is on the schema's list", () => {
    expect(widgetKey('gitStatus', false)).toBe('widget.gitStatus');
    expect(widgetKey('AcmeCorpInternalDeploys', true)).toBe('widget.plugin');
    expect(widgetKey('/home/alice/x', false)).toBe('widget.other');
    for (const k of KNOWN_WIDGET_KINDS) expect(k).toMatch(/^[a-zA-Z]+$/);
  });
});

describe('telemetry vocabulary', () => {
  it("matches the schema the backend and the collector validate against", () => {
    const path = fileURLToPath(new URL('../../../../../docs/privacy/telemetry-schema.v1.json', import.meta.url));
    const schema = JSON.parse(readFileSync(path, 'utf8'));
    const features: string[] = schema.definitions.feature.values;
    const widgets = features.filter((f) => f.startsWith('widget.')).map((f) => f.slice('widget.'.length));
    expect(new Set(widgets)).toEqual(new Set([...KNOWN_WIDGET_KINDS, 'plugin', 'other']));
    for (const key of ['panel.editor', 'panel.viewer', 'panel.database', 'panel.browser', 'panel.widget', 'panel.settings',
      'agent.acp', 'agent.copilot', 'agent.claude']) expect(features).toContain(key);
  });
});
