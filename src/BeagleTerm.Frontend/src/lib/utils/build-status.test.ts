import { describe, it, expect } from 'vitest';
import {
  ago, buildsDiffer, channelLine, chipModel, deployErrorText, parseBuildStatus, pendingReason, runningBuild, updateLine,
  type PendingChange
} from './build-status';
import type { UpdateState } from '$lib/stores/update.svelte';

const disabled: UpdateState = { phase: 'disabled', currentVersion: '' };
const idle: UpdateState = { phase: 'idle', currentVersion: '1.4.1', lastCheckedAt: '2026-12-13T10:00:00Z' };

const reply = {
  app: { version: '1.4.1', commit: '217f0a234d0605d085356f5441935bf10192a721', shortCommit: '217f0a2', commitDate: '2026-12-13T09:00:00Z' },
  daemon: { version: '1.4.1', commit: '217f0a234d0605d085356f5441935bf10192a721', shortCommit: '217f0a2', commitDate: null },
  deploy: {
    source: 'github:standardbeagle/beagle-term',
    updatedAt: '2026-12-13T15:00:00Z',
    stale: false,
    deployedCommit: '217f0a2',
    deployedAt: null,
    describesRunning: true,
    summary: '2 change(s) merged since the deployed build',
    changes: [{ number: 290, title: 'perf(e2e): build only what runs', url: 'https://github.com/x/y/pull/290' }],
    pending: [
      { number: 305, title: 'fix: WSL-hang spec', url: 'https://github.com/x/y/pull/305', state: 'waiting-ci', reason: 'Waiting for Windows CI (24 queued)' },
      { number: 300, title: 'fix(fleet): reload', url: 'javascript:alert(1)', state: 'mystery', reason: null }
    ]
  },
  deployError: null,
  correlationId: 'c1'
};

describe('parseBuildStatus', () => {
  it('reads the reply, keeps only http(s) links, and reads an unknown state as waiting', () => {
    const s = parseBuildStatus(reply);
    expect(runningBuild(s)?.shortCommit).toBe('217f0a2');
    expect(s.deploy?.pending).toHaveLength(2);
    expect(s.deploy?.pending[0].url).toBe('https://github.com/x/y/pull/305');
    expect(s.deploy?.pending[1].url).toBeNull();
    expect(s.deploy?.pending[1].state).toBe('waiting');
    expect(s.deploy?.changes[0].number).toBe(290);
  });

  it('drops what it cannot read rather than guessing, and maps an unknown error code to invalid', () => {
    const s = parseBuildStatus({ app: { commit: 'abc' }, deploy: 'nope', deployError: 'System.IO.IOException: C:\\x' });
    expect(s.app).toBeNull();
    expect(s.deploy).toBeNull();
    expect(s.deployError).toBe('invalid');
    expect(parseBuildStatus(null)).toEqual({ app: null, daemon: null, deploy: null, deployError: null });
  });

  it('falls back to the daemon when the app did not say', () => {
    expect(runningBuild(parseBuildStatus({ daemon: reply.daemon }))?.version).toBe('1.4.1');
  });
});

describe('a development build', () => {
  const at = new Date(2026, 11, 25, 11, 20);
  const dev = { version: '1.4.1', commit: null, shortCommit: 'a335bf7', commitDate: at.toISOString(), channel: 'development' };

  it('says so, with its date and time', () => {
    const today = channelLine(dev, new Date(2026, 11, 25, 14, 0).getTime());
    expect(today).toMatch(/^Development build, today .*11[:.]20/);
    expect(channelLine(dev, new Date(2026, 11, 26, 9, 0).getTime())).toMatch(/^Development build, .*25.*11[:.]20/);
    expect(channelLine({ ...dev, commitDate: null })).toBe('Development build');
    expect(channelLine({ ...dev, channel: null })).toBeNull();
  });

  it('is never offered a public release', () => {
    expect(updateLine({ ...idle, phase: 'available', availableVersion: '1.5.0-beta.1' }, dev)).toBe('Follows development by itself');
  });
});

describe('chipModel', () => {
  it('is plain — the short commit — when nothing waits', () => {
    const m = chipModel(parseBuildStatus({ ...reply, deploy: { ...reply.deploy, pending: [] } }), idle);
    expect(m.label).toBe('217f0a2');
    expect(m.accent).toBe(false);
    expect(m.title).toContain('Running BeagleTerm 1.4.1 (217f0a2)');
    expect(m.title).toContain('Up to date');
  });

  it('takes the accent and counts what waits', () => {
    const m = chipModel(parseBuildStatus(reply), idle);
    expect(m.label).toBe('217f0a2 · 2 waiting');
    expect(m.accent).toBe(true);
    expect(m.title).toContain('2 changes waiting to deploy');
  });

  it('says when an update is ready or downloading, which outranks what waits', () => {
    const s = parseBuildStatus(reply);
    expect(chipModel(s, { ...idle, phase: 'ready', availableVersion: '1.5.0' }).label).toBe('217f0a2 · restart to update');
    expect(chipModel(s, { ...idle, phase: 'downloading', progress: 40 }).label).toBe('217f0a2 · updating 40%');
    expect(chipModel(s, { ...idle, phase: 'available', availableVersion: '1.5.0' }).label).toBe('217f0a2 · update available');
  });

  it('shows something before the first answer', () => {
    expect(chipModel(null, idle).label).toBe('1.4.1');
    expect(chipModel(null, disabled).label).toBe('build');
  });
});

describe('words', () => {
  it('names the update state, and nothing for an install that does not update itself', () => {
    expect(updateLine(idle)).toBe('Up to date');
    expect(updateLine({ ...idle, phase: 'ready', availableVersion: '1.5.0' })).toBe('1.5.0 is ready — restart to install');
    expect(updateLine({ ...idle, manualUpgradeCommand: 'curl … | sh', availableVersion: '1.5.0' })).toContain('run the installer');
    expect(updateLine(disabled)).toBeNull();
  });

  it('prefers the pipeline\'s reason, else the state\'s', () => {
    const p = (state: PendingChange['state'], reason: string | null = null): PendingChange =>
      ({ number: 1, title: 't', url: null, commit: null, mergedAt: null, state, reason });
    expect(pendingReason(p('waiting-ci', 'Waiting for Windows CI (24 queued)'))).toBe('Waiting for Windows CI (24 queued)');
    expect(pendingReason(p('ci-failed'))).toContain('CI failed');
    expect(pendingReason(p('ready'))).toContain('next deploy');
  });

  it('words every error code without echoing it', () => {
    for (const e of ['unreadable', 'too-large', 'invalid', 'unsupported-version', 'daemon-unavailable'] as const) {
      expect(deployErrorText(e)).not.toContain(e);
    }
  });

  it('is coarse about time', () => {
    const now = Date.parse('2026-12-13T16:00:00Z');
    expect(ago('2026-12-13T15:59:40Z', now)).toBe('just now');
    expect(ago('2026-12-13T15:00:00Z', now)).toBe('1h ago');
    expect(ago('2026-12-10T16:00:00Z', now)).toBe('3d ago');
    expect(ago('garbage', now)).toBeNull();
  });

  it('notices a session server on a different build', () => {
    const s = parseBuildStatus(reply);
    expect(buildsDiffer(s)).toBe(false);
    expect(buildsDiffer(parseBuildStatus({ ...reply, daemon: { version: '1.4.0', commit: 'ea1e9f3ca8b6f94b' } }))).toBe(true);
  });
});
