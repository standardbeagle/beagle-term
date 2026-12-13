// Notification and watch rule types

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
