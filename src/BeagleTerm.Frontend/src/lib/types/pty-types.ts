// PTY payloads

// PTY command type resolution (backend -> frontend)
export interface PtyResolveCommandResultPayload {
  requestId: string;
  command: string;
  recommendPty: boolean;
  error?: string;
  /** Expansion of an alias/wrapper function — see PtyResolveOutcome.resolvedCommand. */
  resolvedCommand?: string | null;
}
