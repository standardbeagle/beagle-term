// Command/event payloads for terminal sessions, completions, children,
// background processes, iframe, and process watching

import type { ObjectData, TerminalOutput, HistoryEntry } from './terminal';

export interface SessionCreatedPayload {
  sessionId: string;
  name: string;
  host?: string;
}

export interface HistoryListPayload {
  sessionId: string;
  history: HistoryEntry[];
}

// Tab completion types
export type CompletionResultType =
  | 'command'
  | 'providerItem'
  | 'providerContainer'
  | 'property'
  | 'method'
  | 'parameterName'
  | 'parameterValue'
  | 'variable'
  | 'namespace'
  | 'type'
  | 'keyword'
  | 'dynamicKeyword'
  | 'text'
  | 'pipelineFilter'
  | 'pipelineProperty'
  | 'pipelineSort'
  | 'pipelineForEach'
  | 'history';

export interface CompletionItem {
  completionText: string;
  listItemText: string;
  resultType: CompletionResultType;
  toolTip?: string;
  completionKind?: string;
  sourceTypeName?: string;
}

export interface CompletionResult {
  replacementIndex: number;
  replacementLength: number;
  completions: CompletionItem[];
}

export interface CompletionsResultPayload {
  requestId: string;
  result: CompletionResult | null;
}

// Children (tree expansion) types
export interface ChildrenResultPayload {
  requestId: string;
  path: string;
  children: ObjectData[];
}

// Background process types
export interface BackgroundProcess {
  id: string;
  executionId: string;
  command: string;
  sessionId: string;
  startTime: string;
  endTime?: string;
  exitCode?: number;
  isRunning: boolean;
  wasCancelled: boolean;
  /** How it ended, as classified where it ran (run-outcome.ts); absent while running or from an older build. */
  outcome?: unknown;
  /** The user has seen how it ended; kept with the record by who holds it. Absent from an older host: not seen. */
  seen?: boolean;
  outputCount: number;
  /** Oldest outputs discarded to stay within the retention cap. >0 means the view is a tail. */
  droppedOutputCount?: number;
}

export interface BackgroundListPayload {
  processes: BackgroundProcess[];
}

export interface BackgroundOutputPayload {
  processId: string;
  command: string;
  isRunning: boolean;
  exitCode?: number;
  outputs: TerminalOutput[];
  /** Oldest outputs discarded to stay within the retention cap. >0 means `outputs` is a tail. */
  droppedOutputCount?: number;
}

export interface BackgroundCompletedPayload {
  processId: string;
  exitCode: number;
  cancelled: boolean;
  outcome?: unknown;
}

export interface BackgroundOutputStreamPayload {
  processId: string;
  output: TerminalOutput;
}

// Terminal socket iframe types
export interface IframeRequestPayload {
  sessionId: string;
  mode: 'srcdoc' | 'src';
  content?: string;
  url?: string;
  title?: string;
}

export interface IframeReleasePayload {
  sessionId: string;
}

export interface IframeMessagePayload {
  sessionId: string;
  data: unknown;
}

// Process watching types
export interface ProcessExitedPayload {
  pid: number;
}

