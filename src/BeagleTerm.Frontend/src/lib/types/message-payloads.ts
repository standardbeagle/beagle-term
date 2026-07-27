// Command/event payloads for terminal sessions, completions, children,
// background processes, iframe, and process watching

import type { ObjectData, OutputBlock, TerminalOutput, HistoryEntry } from './terminal';

// Command payloads
export interface ExecutePayload {
  command: string;
  sessionId?: string;
}

export interface CancelPayload {
  sessionId?: string;
}

export interface CreateSessionPayload {
  name?: string;
}

export interface CloseSessionPayload {
  sessionId: string;
}

export interface GetHistoryPayload {
  sessionId?: string;
}

// Event payloads
export interface TerminalStartedPayload {
  executionId: string;
  command: string;
  sessionId: string;
}

export interface TerminalOutputPayload {
  executionId: string;
  output: OutputBlock;
}

export interface TerminalObjectPayload {
  executionId: string;
  obj: ObjectData;
}

export interface TerminalObjectsPayload {
  executionId: string;
  objects: ObjectData[];
}

export interface TerminalErrorPayload {
  executionId: string;
  error: string;
}

export interface TerminalCompletePayload {
  executionId: string;
  exitCode: number;
  cancelled?: boolean;
}

export interface SessionCreatedPayload {
  sessionId: string;
  name: string;
  host?: string;
}

export interface SessionClosedPayload {
  sessionId: string;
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

export interface GetCompletionsPayload {
  input: string;
  cursorPosition: number;
  sessionId?: string;
}

export interface CompletionsResultPayload {
  requestId: string;
  result: CompletionResult | null;
}

// Children (tree expansion) types
export interface GetChildrenPayload {
  path: string;
  requestId?: string;
  sessionId?: string;
}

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
  outputCount: number;
  /** Oldest outputs discarded to stay within the retention cap. >0 means the view is a tail. */
  droppedOutputCount?: number;
}

export interface BackgroundCreatedPayload {
  processId: string;
  executionId: string;
  command: string;
  sessionId: string;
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
}

export interface BackgroundOutputStreamPayload {
  processId: string;
  output: TerminalOutput;
}

export interface TerminalBackgroundedPayload {
  executionId: string;
  processId: string;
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

export interface IframePostMessagePayload {
  sessionId: string;
  data: unknown;
}

export interface IframeMessagePayload {
  sessionId: string;
  data: unknown;
}

// Process watching types
export interface ProcessUpdatePayload {
  pid: number;
  processName: string;
  cpuPercent: number;
  workingSet: number;
  threadCount: number;
  handleCount: number;
}

export interface ProcessExitedPayload {
  pid: number;
}

export interface ProcessWatchingPayload {
  pids: number[];
  watchedCount: number;
}
