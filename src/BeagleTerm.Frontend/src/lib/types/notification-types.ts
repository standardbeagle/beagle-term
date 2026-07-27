// Notification, watch rule, and Copilot session types

// Copilot session types (via GitHub Copilot SDK)
export interface CopilotCreatedPayload {
  sessionId: string;
}

export interface CopilotDeltaPayload {
  sessionId: string;
  content: string;
}

export interface CopilotIdlePayload {
  sessionId: string;
}

export interface CopilotExitedPayload {
  sessionId: string;
}

export interface CopilotClosedPayload {
  sessionId: string;
}

export interface CopilotErrorPayload {
  sessionId: string;
  error: string;
}

export interface CopilotToolStartPayload {
  sessionId: string;
  toolCallId: string;
  toolName: string;
  args: string;
}

export interface CopilotToolCompletePayload {
  sessionId: string;
  toolCallId: string;
  toolName: string;
  result: string;
}

export interface CopilotReasoningPayload {
  sessionId: string;
  content: string;
}

export interface CopilotCompactionStartPayload {
  sessionId: string;
}

export interface CopilotCompactionCompletePayload {
  sessionId: string;
}

export interface CopilotInputRequestPayload {
  sessionId: string;
  question: string;
}

export interface CopilotModelsPayload {
  models: { id: string; name: string }[];
}

export interface CopilotAuthStatusPayload {
  status: string;
  isAuthenticated: boolean;
}

// Notification types
export type NotificationSeverity = 'info' | 'success' | 'warning' | 'error' | 'inputRequired';
export type NotificationSourceType =
  | 'backgroundProcess'
  | 'ptySession'
  | 'powerShellJob'
  | 'claudeSession'
  | 'watchRule'
  | 'pipeRoute'
  | 'frontend';

export type NotificationPayload =
  | { $type: 'serverReady'; url: string; port?: number; framework?: string }
  | { $type: 'testResult'; passed: number; failed: number; skipped?: number; duration?: string; file?: string }
  | { $type: 'compilationError'; file?: string; line?: number; column?: number; code?: string; errorMessage: string }
  | { $type: 'buildResult'; success: boolean; tool?: string; duration?: string }
  | { $type: 'stdinRequest'; processId: string; promptText: string };

export interface FrontendNotification {
  id: string;
  sourceId: string;
  source: NotificationSourceType;
  severity: NotificationSeverity;
  title: string;
  message: string;
  timestamp: string;
  payload?: NotificationPayload;
  triggeredByRuleId?: string;
  autoDismissAfter?: string; // TimeSpan serialized as string
  read?: boolean;
}

export interface NotificationNewPayload extends FrontendNotification {}

export interface NotificationListPayload {
  notifications: FrontendNotification[];
}

export interface WatchRuleInfo {
  id: string;
  name: string;
  toolMatcher?: string;
  isBuiltIn: boolean;
  enabled: boolean;
  patternCount: number;
}

export interface WatchRuleListPayload {
  rules: WatchRuleInfo[];
}

export interface WatchRuleToggledPayload {
  ruleId: string;
  enabled: boolean;
}
