// PTY session types, payloads, and terminal mode

// PTY session state (mirrors backend SessionState enum)
export type PtySessionState = 'running' | 'detached' | 'exited' | 'unreachable';

// PTY session types
export interface PtySession {
  id: string;
  command: string;
  pid: number;
  isRunning: boolean;
  isBackgrounded: boolean;
  exitCode?: number;
  name: string;
  host: string;
  transport: string;
  state: PtySessionState;
}

// PTY command payloads (frontend -> backend)
export interface PtyCreatePayload {
  command?: string;
  args?: string[];
  cwd?: string;
  cols?: number;
  rows?: number;
  environment?: Record<string, string>;
  sessionId?: string;
  psSessionId?: string;
  name?: string;
  host?: string;
}

export interface PtyInputPayload {
  sessionId: string;
  input: string;
}

export interface PtyResizePayload {
  sessionId: string;
  cols: number;
  rows: number;
}

export interface PtySessionIdPayload {
  sessionId: string;
}

// PTY event payloads (backend -> frontend)
export interface PtyCreatedPayload {
  sessionId: string;
  correlationId?: string;
  // Sent by PtyEventCoordinator.cs:143 when a PTY exits before its session finished creating.
  // Carries neither correlationId nor desktopId, so it cannot be matched to a specific pending
  // PTY the way a successful create can — see the `pty:created` handler in desktop.svelte.ts.
  error?: string;
  exitCode?: number | null;
  command: string;
  name: string;
  pid: number;
  cols: number;
  rows: number;
  cwd: string;
  host?: string;
  transport?: string;
  desktopId?: string;
}

export interface PtyDetachedPayload {
  sessionId: string;
  name: string;
  pid: number;
}

export interface SessionListResultPayload {
  sessions: SessionListItem[];
}

export interface SessionListItem {
  sessionId: string;
  name: string;
  command: string;
  cwd: string;
  host: string;
  transport: string;
  pid: number;
  state: PtySessionState;
  created: string;
  lastAttached: string;
}

export interface SessionRenamedPayload {
  sessionId: string;
  name: string;
}

export interface PtySessionCreatedPayload {
  sessionId: string;
  command: string;
  pid: number;
}

export interface PtyOutputPayload {
  sessionId: string;
  data: string;
}

export interface PtyResizedPayload {
  sessionId: string;
  cols: number;
  rows: number;
}

export interface PtyBackgroundedPayload {
  sessionId: string;
  command: string;
  pid: number;
  isRunning: boolean;
}

export interface PtyForegroundedPayload {
  sessionId: string;
  command: string;
  pid: number;
  isRunning: boolean;
}

export interface PtyClosedPayload {
  sessionId: string;
}

export interface PtyExitedPayload {
  sessionId: string;
  exitCode: number | null;
}

export interface PtyListPayload {
  sessions: PtySessionInfo[];
}

export interface PtySessionInfo {
  sessionId: string;
  command: string;
  pid: number;
  isRunning: boolean;
  isBackgrounded: boolean;
  exitCode?: number;
  name?: string;
  host?: string;
  transport?: string;
  state?: PtySessionState;
}

// PTY terminal mode types
export type TerminalMode = 'rich' | 'raw';

export type TerminalModeReason =
  | 'None'
  | 'AlternateScreen'
  | 'MouseTracking'
  | 'CursorPositionRequest'
  | 'CursorPositioning'
  | 'ProcessExited';

export interface PtyModeChangedPayload {
  sessionId: string;
  mode: TerminalMode;
  reason: TerminalModeReason;
}

export interface PtyRichOutputPayload {
  sessionId: string;
  data: string;
}

// PTY command type resolution (backend -> frontend)
export interface PtyResolveCommandResultPayload {
  requestId: string;
  command: string;
  recommendPty: boolean;
  error?: string;
  /** Expansion of an alias/wrapper function — see PtyResolveOutcome.resolvedCommand. */
  resolvedCommand?: string | null;
}

// PTY auth types (for SSH password/passphrase prompting)
export interface PtyAuthRequiredPayload {
  sessionId: string;
  prompt: string;
}

export interface PtyAuthResponsePayload {
  sessionId: string;
  credential: string;
}
