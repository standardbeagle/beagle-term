/**
 * One terminal an ACP agent runs through its chat, as the daemon describes it (`acp.terminal`, and `terminals` on
 * `acp.attached`), and the rule that folds those messages into a state. Pure, so the desktop chat's store
 * (`acp-terminals.svelte.ts`) and the phone's chat model (`mobile/chat-model.ts`) read them the same way.
 */
export interface AcpTerminalState {
  terminalId: string;
  state: 'running' | 'exited';
  /** The command as one line, as the daemon shows it. */
  command?: string;
  cwd?: string;
  /** The session manager the process runs under on the chat's host; routes the block's attach. */
  sessionManagerId?: string;
  exitCode?: number | null;
  /** The signal that ended it when BeagleTerm ended it (Stop, the agent's kill or release). */
  signal?: string | null;
  /** Its last screen as plain text, sent with the exit: what a block that was not watching shows. */
  screen?: string | null;
}

/** The most terminals one chat remembers; the oldest ended ones go first. */
export const MAX_ACP_TERMINALS = 200;

function str(v: unknown): string | undefined {
  return typeof v === 'string' && v.length > 0 ? v : undefined;
}

/**
 * The state after one message about a terminal, or null when the message changes nothing (it names no terminal, or
 * it is a replayed start of one already over: an exit is final).
 */
export function foldTerminal(
  known: (id: string) => AcpTerminalState | undefined,
  payload: unknown
): AcpTerminalState | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  const terminalId = str(p.terminalId);
  if (!terminalId) return null;
  const was = known(terminalId);
  const state = p.state === 'exited' ? 'exited' : 'running';
  if (was?.state === 'exited' && state === 'running') return null;
  return {
    terminalId,
    state,
    command: str(p.command) ?? was?.command,
    cwd: str(p.cwd) ?? was?.cwd,
    sessionManagerId: str(p.sessionManagerId) ?? was?.sessionManagerId,
    exitCode: typeof p.exitCode === 'number' ? p.exitCode : was?.exitCode ?? null,
    signal: str(p.signal) ?? was?.signal ?? null,
    screen: typeof p.screen === 'string' ? p.screen : was?.screen ?? null
  };
}

/** How a terminal ended, in a few words: "exit 0", "exit 2", "stopped (SIGHUP)", "ended". */
export function describeExit(t: Pick<AcpTerminalState, 'exitCode' | 'signal'>): string {
  if (t.signal) return `stopped (${t.signal})`;
  if (typeof t.exitCode === 'number') return `exit ${t.exitCode}`;
  return 'ended';
}
