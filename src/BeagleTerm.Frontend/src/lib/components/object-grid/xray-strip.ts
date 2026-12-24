/** Pure helpers for the pipeline X-ray strip (PipelineXray.svelte). */
import { count } from '$lib/utils/formats.svelte';
import type { XrayStage } from '$lib/types/xray';

/** `1,234` — counts in the strip are read at a glance. */
export function formatCount(n: number): string {
  return count(n);
}

/** The label between a stage and the next: what the next stage did with its objects. */
export function edgeLabel(stage: XrayStage): { text: string; title: string } | null {
  switch (stage.nextStage) {
    case 'final':
      return null;
    case 'passed':
      return { text: '→', title: 'The next stage passed every object on' };
    case 'filtered':
      return {
        text: `−${formatCount(stage.dropped ?? 0)}`,
        title: `The next stage dropped ${formatCount(stage.dropped ?? 0)} of these ${formatCount(stage.count)} objects`
      };
    case 'stopped':
      return {
        text: '⇥',
        title: stage.dropped == null
          ? 'The pipeline ended early, before the next stage was done with these: which of them it would have passed on is not known'
          : 'The pipeline was stopped early: the next stage dropped none of these, and this stage emitted no more'
      };
    case 'transformed':
      return { text: '⇢', title: 'The next stage emitted objects of its own' };
    default:
      return { text: '→', title: stage.captured ? 'Too many objects to follow which ones the next stage kept' : 'Not recorded' };
  }
}

/** The chip's count: `312`, or `—` for a stage nothing recorded. */
export function stageCount(stage: XrayStage): string {
  return stage.captured ? formatCount(stage.count) : '—';
}

/** The shape line: the main type (short name) and how many other types there were. */
export function shapeSummary(stage: XrayStage): string {
  if (!stage.captured) return 'Not recorded: beside a native program';
  if (stage.count === 0) return 'Emitted nothing';
  const [first, ...rest] = stage.types;
  if (!first) return '';
  const short = first.name.split('.').pop() ?? first.name;
  return rest.length === 0 ? short : `${short} + ${rest.length} other type${rest.length === 1 ? '' : 's'}`;
}

/** "first 25 of 312" when the samples stop before the stage did. */
export function samplesNote(stage: XrayStage): string | null {
  if (!stage.captured || stage.samples.length === 0) return null;
  if (stage.samples.length >= stage.count) return null;
  return `First ${formatCount(stage.samples.length)} of ${formatCount(stage.count)}`;
}

/**
 * "Stopped early by Select-Object -First 3" on a stage the pipeline was stopped in the middle of: its count is what
 * it emitted before the stop, not all it would have.
 */
export function stoppedNote(stage: XrayStage, stages: readonly XrayStage[]): string | null {
  if (stage.stoppedBy == null) return null;
  const by = stages.find(s => s.index === stage.stoppedBy);
  return by ? `Stopped early by ${by.text}` : 'Stopped early by a later stage';
}
