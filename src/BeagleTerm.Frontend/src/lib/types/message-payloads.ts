// Command/event payloads for terminal sessions, completions, children,
// iframe, and process watching

import type { ObjectData, HistoryEntry } from './terminal';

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

// Terminal socket iframe types
export interface IframeRequestPayload {
  sessionId: string;
  mode: 'srcdoc' | 'src';
  content?: string;
  url?: string;
  title?: string;
}

export interface IframeMessagePayload {
  sessionId: string;
  data: unknown;
}

// Process watching types
export interface ProcessExitedPayload {
  pid: number;
}
