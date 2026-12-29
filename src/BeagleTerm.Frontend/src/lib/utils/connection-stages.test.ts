import { describe, it, expect } from 'vitest';
import {
  appendStage,
  closeStages,
  formatStageDuration,
  stageLabel,
  uploadPercent,
  type ConnectionStageEntry
} from './connection-stages';

/**
 * The connect stage trail — what turns a throbber into an account of where the time went.
 * These pin the two rules that make it readable: repeats of a stage collapse (a chunked upload
 * reports hundreds of times), and a genuine stage change closes the previous one so the trail
 * carries durations rather than just names.
 */

describe('appendStage', () => {
  it('collapses repeats of the current stage instead of appending', () => {
    // bootstrap:upload reports once per chunk — a 16s upload was measured at 216 reports.
    // Appending each would bury every other stage under one stage's heartbeat.
    let trail: ConnectionStageEntry[] = [];
    trail = appendStage(trail, 'bootstrap:upload', 'Uploading... 1MB / 30MB (3%)', 1000);
    trail = appendStage(trail, 'bootstrap:upload', 'Uploading... 15MB / 30MB (50%)', 2000);
    trail = appendStage(trail, 'bootstrap:upload', 'Uploading... 30MB / 30MB (100%)', 3000);

    expect(trail).toHaveLength(1);
    expect(trail[0].message).toContain('100%');
    // The stage still started when it started: collapsing must not restart its clock.
    expect(trail[0].startedAt).toBe(1000);
  });

  it('closes the previous stage when a new one begins, giving it a duration', () => {
    let trail: ConnectionStageEntry[] = [];
    trail = appendStage(trail, 'ssh:auth', 'Resolving SSH keys...', 1000);
    trail = appendStage(trail, 'ssh:connect', 'Connecting to host...', 1400);

    expect(trail).toHaveLength(2);
    expect(trail[0].endedAt).toBe(1400);
    expect(formatStageDuration(trail[0], 9999)).toBe('0.4s');
    expect(trail[1].endedAt).toBeUndefined();
  });

  it('treats a stage that recurs after another as a new entry', () => {
    // bridge:connect → bridge:restart → bridge:connect is a real retry sequence; the second
    // attempt is its own step, not an update of the first.
    let trail: ConnectionStageEntry[] = [];
    trail = appendStage(trail, 'bridge:connect', 'Opening session bridge...', 1000);
    trail = appendStage(trail, 'bridge:restart', 'Restarting session daemon...', 2000);
    trail = appendStage(trail, 'bridge:connect', 'Retrying session bridge...', 3000);

    expect(trail.map((e) => e.stage)).toEqual([
      'bridge:connect', 'bridge:restart', 'bridge:connect'
    ]);
    expect(trail[2].startedAt).toBe(3000);
  });

  it('does not mutate the trail it is given', () => {
    const original: ConnectionStageEntry[] = [
      { stage: 'ssh:auth', message: 'Resolving SSH keys...', startedAt: 1000 }
    ];
    const next = appendStage(original, 'ssh:connect', 'Connecting...', 2000);

    expect(original).toHaveLength(1);
    expect(original[0].endedAt).toBeUndefined();
    expect(next).toHaveLength(2);
  });
});

describe('closeStages', () => {
  it('closes the open stage so its duration stops ticking', () => {
    let trail = appendStage([], 'bridge:verify', 'Verifying connection...', 1000);
    trail = closeStages(trail, 1600);

    expect(trail[0].endedAt).toBe(1600);
    // And stays put no matter how much later it is rendered.
    expect(formatStageDuration(trail[0], 500_000)).toBe('0.6s');
  });

  it('leaves an already-closed trail alone', () => {
    const trail = closeStages(
      [{ stage: 'ssh:auth', message: 'x', startedAt: 1000, endedAt: 1200 }], 5000);

    expect(trail[0].endedAt).toBe(1200);
  });

  it('handles an empty trail', () => {
    expect(closeStages([], 1000)).toEqual([]);
  });
});

describe('uploadPercent', () => {
  it('extracts the percentage from an upload message', () => {
    expect(uploadPercent('bootstrap:upload', 'Uploading session server... 12MB / 30MB (40%)'))
      .toBe(40);
  });

  it('is null for any other stage, however the message reads', () => {
    // Guards against a progress bar appearing on a stage that has no notion of completion.
    expect(uploadPercent('bootstrap:deploy', 'Deploying... (40%)')).toBeNull();
    expect(uploadPercent(undefined, 'Uploading... (40%)')).toBeNull();
  });

  it('is null when the message carries no percentage yet', () => {
    expect(uploadPercent('bootstrap:upload', 'Uploading session server...')).toBeNull();
    expect(uploadPercent('bootstrap:upload', null)).toBeNull();
  });

  it('clamps a nonsensical percentage rather than rendering an overflowing bar', () => {
    expect(uploadPercent('bootstrap:upload', 'Uploading... (150%)')).toBe(100);
  });
});

describe('stageLabel', () => {
  it('names the known stages', () => {
    expect(stageLabel('ssh:auth')).toBe('Resolving keys');
    expect(stageLabel('bootstrap:upload')).toBe('Uploading server');
    expect(stageLabel('bridge:verify')).toBe('Verifying');
    expect(stageLabel('mosh:connect')).toBe('Connecting over UDP');
  });

  it('humanizes an unknown stage instead of dropping it', () => {
    // A transport that adds a stage tomorrow should still render in the trail.
    expect(stageLabel('docker:pull_image')).toBe('Pull image');
    expect(stageLabel('standalone')).toBe('Standalone');
  });
});

describe('formatStageDuration', () => {
  it('shows tenths below ten seconds and whole seconds above', () => {
    const at = (ms: number): ConnectionStageEntry =>
      ({ stage: 's', message: '', startedAt: 0, endedAt: ms });

    expect(formatStageDuration(at(340), 0)).toBe('0.3s');
    expect(formatStageDuration(at(9_900), 0)).toBe('9.9s');
    expect(formatStageDuration(at(41_400), 0)).toBe('41s');
  });

  it('measures an open stage against now, so a stuck stage visibly climbs', () => {
    const open: ConnectionStageEntry = { stage: 's', message: '', startedAt: 1000 };

    expect(formatStageDuration(open, 3000)).toBe('2.0s');
    expect(formatStageDuration(open, 61_000)).toBe('60s');
  });

  it('never renders a negative duration from a clock that stepped backwards', () => {
    const open: ConnectionStageEntry = { stage: 's', message: '', startedAt: 5000 };
    expect(formatStageDuration(open, 1000)).toBe('0.0s');
  });
});
