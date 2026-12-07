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
export type XrayNextStage = 'passed' | 'filtered' | 'transformed' | 'unknown' | 'final';

export interface XrayStage {
  index: number;
  /** The stage as it ran (a bash line's, as transpiled). */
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
