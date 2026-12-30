// PTY payloads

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

export interface PtyExitedPayload {
  sessionId: string;
  exitCode: number | null;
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
