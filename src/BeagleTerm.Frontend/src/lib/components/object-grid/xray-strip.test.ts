import { describe, it, expect } from 'vitest';
import type { XrayStage } from '$lib/types/xray';
import { edgeLabel, samplesNote, shapeSummary, stageCount, stoppedNote } from './xray-strip';

function stage(over: Partial<XrayStage>): XrayStage {
  return {
    index: 0, text: 'Get-Process', captured: true, count: 312, types: [{ name: 'System.Diagnostics.Process', count: 312 }],
    properties: ['Name', 'CPU'], samples: [], samplesTruncated: false, nextStage: 'final', dropped: null, droppedSampleIds: [],
    ...over
  };
}

describe('x-ray strip labels', () => {
  it('says how many the next stage dropped', () => {
    expect(edgeLabel(stage({ nextStage: 'filtered', dropped: 298 }))?.text).toBe('−298');
    expect(edgeLabel(stage({ nextStage: 'filtered', dropped: 298 }))?.title).toContain('dropped 298 of these 312');
  });

  it('says a stop cut objects off rather than dropping them', () => {
    const edge = edgeLabel(stage({ nextStage: 'stopped', dropped: 0, count: 4 }));
    expect(edge?.text).toBe('⇥');
    expect(edge?.title).toContain('stopped early');
    expect(edge?.title).toContain('dropped none');
    // Ahead of a Sort the stop cut off what it had not emitted yet: no count is claimed.
    expect(edgeLabel(stage({ nextStage: 'stopped', dropped: null }))?.title).toContain('cut off, not dropped');
  });

  it('names the stage that stopped the pipeline on each stage it cut short', () => {
    const stages = [
      stage({ index: 0, text: 'Get-ChildItem', stoppedBy: null }),
      stage({ index: 1, text: 'Sort-Object', nextStage: 'stopped', stoppedBy: 2 }),
      stage({ index: 2, text: 'Select-Object -First 3' })
    ];
    expect(stoppedNote(stages[1], stages)).toBe('Stopped early by Select-Object -First 3');
    expect(stoppedNote(stages[0], stages)).toBeNull();
    // An older daemon sends no stoppedBy at all.
    expect(stoppedNote(stage({}), stages)).toBeNull();
  });

  it('draws nothing after the last stage', () => {
    expect(edgeLabel(stage({ nextStage: 'final' }))).toBeNull();
  });

  it('marks a transform and an untracked relation differently', () => {
    expect(edgeLabel(stage({ nextStage: 'transformed' }))?.text).toBe('⇢');
    expect(edgeLabel(stage({ nextStage: 'unknown' }))?.title).toContain('Too many');
  });

  it('shows a short type name, other types, and an uncaptured stage', () => {
    expect(shapeSummary(stage({}))).toBe('Process');
    expect(shapeSummary(stage({ types: [{ name: 'A.B', count: 1 }, { name: 'C', count: 1 }] }))).toBe('B + 1 other type');
    expect(shapeSummary(stage({ captured: false }))).toContain('native');
    expect(stageCount(stage({ captured: false }))).toBe('—');
    expect(stageCount(stage({ count: 1234 }))).toBe('1,234');
  });

  it('says the samples are the first N only when they are', () => {
    const row = { id: 'r' } as XrayStage['samples'][number];
    expect(samplesNote(stage({ samples: [row], count: 1 }))).toBeNull();
    expect(samplesNote(stage({ samples: [row], count: 40 }))).toBe('First 1 of 40');
  });
});
