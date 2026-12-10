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

/**
 * A tool the agent wants to run, held until the user answers it with
 * `copilot:permissionResponse {sessionId, requestId, decision}`. Delivered live, and again in an
 * attach's replay — where it is history: only `copilot:attached.pendingPermissions` says which
 * requests are still waiting.
 */
export interface CopilotPermissionRequestPayload {
  sessionId: string;
  requestId: string;
  kind: string;
  toolCallId?: string | null;
  title: string;
  detail?: string | null;
  intention?: string | null;
}

/** A permission request was decided: `approve` / `deny` / `cancel`, or `released` by the host. */
export interface CopilotPermissionResolvedPayload {
  sessionId: string;
  requestId: string;
  decision: 'approve' | 'deny' | 'cancel' | 'released';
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

/**
 * What a notification asks of the user — see NotificationDemand on the backend. Severity says
 * how bad it is; this says what to do about it, and only this decides how loudly it arrives.
 */
export type NotificationDemand = 'Ambient' | 'Outcome' | 'Decide' | 'Blocked';

/**
 * What a notification is about, at the widest: the whole window, one host (its session server), one
 * desktop, one pane, or one project. The presentation follows from it (and from demand and lifetime),
 * never the other way round: a pane's state is drawn on the pane, a host's question once for the window.
 */
export type NotificationScope = 'window' | 'host' | 'desktop' | 'pane' | 'project';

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
  demand?: NotificationDemand;
  /** Notifications sharing this collapse into one entry with a count. Assigned by the producer. */
  groupKey?: string;
  /** How many events this entry stands for, once collapsed. */
  groupCount?: number;
  /**
   * One fact, one entry. A notification raised again under the same key REPLACES the earlier entry
   * (moved to the top, unread again, `repeatCount` raised) instead of adding a second one, and updates
   * its toast where it stands. Unlike `groupKey` it has no time window: the same fact a minute later is
   * still the same fact. Set it whenever a condition can be reported more than once.
   */
  dedupeKey?: string;
  /** How many times this fact was raised under its `dedupeKey`. Absent or 1 for once. */
  repeatCount?: number;
  /** What it is about, at the widest (`NotificationScope`). */
  scope?: NotificationScope;
  /**
   * What a coalesced entry stands for, one per thing (a host), oldest first — so a merged
   * "Reconnected to 3 hosts" still lists each one, and a failure among them keeps its own line.
   * See `notification-coalesce.ts`.
   */
  members?: NotificationMember[];
  /**
   * Where a FRONTEND-raised notification came from, when its raiser knows. Backend notifications
   * leave it unset: their `sourceId` already names the source, and the frontend resolves that.
   * See `notification-target.ts` for how either becomes a desktop and a pane.
   */
  origin?: NotificationOrigin;
}

/**
 * What raised a notification, as far as the raiser can say. Every field is optional and the most
 * specific one that still resolves wins: a process that has gone falls back to its desktop. Ids,
 * never DOM references — the target is re-resolved whenever it is shown, because the desktop it
 * names may have been switched away from, detached or shut down since.
 */
export interface NotificationOrigin {
  desktopId?: string;
  /** A desktop process (a tile, or the PowerShell process that holds a block). */
  processId?: string;
  /** A daemon process (`process.*` id-space): a PTY tile, or the live terminal of a block. */
  daemonProcessId?: string;
  /** A session manager: the first process on a tab that uses it. */
  sessionManagerId?: string;
}

/** One member of a coalesced notification (`CoalesceMember` in `notification-coalesce.ts`). */
export interface NotificationMember {
  id: string;
  label: string;
  detail?: string;
  count?: number;
  failed?: boolean;
  origin?: NotificationOrigin;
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
