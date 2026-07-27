// PTY session types, payloads, terminal mode, and command analysis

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

// Command analysis types
export type InteractionReason =
  | 'None'
  | 'KnownTuiApplication'
  | 'KnownInteractiveCmdlet'
  | 'MayPromptForConfirmation'
  | 'MissingMandatoryParameter'
  | 'PipelineContainsInteractive';

export interface CommandAnalysis {
  requiresInteraction: boolean;
  recommendPty: boolean;
  reason: InteractionReason;
  commandName?: string;
  missingParameters?: string[];
  canBypassWithConfirm: boolean;
}

export interface PtyAnalyzeCommandPayload {
  command: string;
  requestId?: string;
}

export interface PtyAnalyzeCommandResultPayload {
  requestId: string;
  command: string;
  requiresInteraction: boolean;
  recommendPty: boolean;
  reason: InteractionReason;
  commandName?: string;
  missingParameters?: string[];
  canBypassWithConfirm: boolean;
  error?: string;
}

// PTY command type resolution (backend -> frontend)
export interface PtyResolveCommandResultPayload {
  requestId: string;
  command: string;
  recommendPty: boolean;
  error?: string;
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
