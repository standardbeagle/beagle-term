/**
 * `sm:xray` — what each stage of an X-rayed pipeline emitted (the daemon's XrayRecorder, sent once when the
 * command ends, before its `sm:complete`). Captured during the real run: nothing is ever run again to get it.
 */
import type { ObjectData } from './terminal';

export interface XrayTypeCount {
  name: string;
  count: number;
}

/** What the NEXT stage did with a stage's objects. */
/**
 * `stopped`: the pipeline was stopped early (`Select-Object -First`) before the next stage had handed on everything
 * (`dropped` is 0, or null when what it dropped and what was cut off cannot be told apart).
 */
export type XrayNextStage = 'passed' | 'filtered' | 'stopped' | 'transformed' | 'unknown' | 'final';

export interface XrayStage {
  index: number;
  /** The stage as typed; as it ran when a bash line's translation has other stages than the typed line. */
  text: string;
  /** False: nothing recorded it (it is beside a native program). */
  captured: boolean;
  /** Every object it emitted. */
  count: number;
  types: XrayTypeCount[];
  /** The property names of its first object. */
  properties: string[];
  /** Its first objects, as rows (bounded). */
  samples: ObjectData[];
  samplesTruncated: boolean;
  nextStage: XrayNextStage;
  /** How many of its objects the next stage dropped; null when unknown. */
  dropped: number | null;
  /** The sample row ids the next stage dropped. */
  droppedSampleIds: string[];
  /**
   * The index of the stage that stopped the pipeline early, on each stage that was still emitting when it did (its
   * count is what it emitted before the stop). Null/absent when it ran to its end.
   */
  stoppedBy?: number | null;
}

export interface XrayLimits {
  samplesPerStage: number;
  bytesPerStage: number;
  identityPerStage: number;
}

export interface XrayReport {
  stages: XrayStage[];
  limits: XrayLimits;
}

export interface SmXrayPayload extends XrayReport {
  sessionId: string;
  executionId: string;
}
