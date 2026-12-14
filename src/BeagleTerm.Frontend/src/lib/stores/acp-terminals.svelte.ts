/**
 * The terminals an ACP agent runs through the chat (ACP client terminals): each `terminal/create`
 * is a daemon PTY process on the chat's host, shown in the chat as a live terminal block.
 *
 * The daemon is the source of truth. It announces each terminal's start and end as `acp:terminal`,
 * journaled with the chat's transcript, so a reattach replays them; `acp:attached` then states which
 * are open NOW (`terminals`). This store folds both into one map by terminal id.
 *
 * Only ids in this map are terminals BeagleTerm runs. A tool call's `{type: 'terminal', terminalId}`
 * content naming any other id is the agent's own terminal (codex-acp streams its own commands that
 * way without ever calling `terminal/create`) — there is no process here to attach, so it is not
 * rendered as one.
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

type Wire = Partial<AcpTerminalState> & { terminalId?: unknown; state?: unknown };

function str(v: unknown): string | undefined {
  return typeof v === 'string' && v.length > 0 ? v : undefined;
}

export function createAcpTerminals() {
  let byId = $state<Record<string, AcpTerminalState>>({});
  let order = $state<string[]>([]);

  function put(next: AcpTerminalState) {
    const known = byId[next.terminalId];
    if (!known) {
      order = [...order, next.terminalId];
      if (order.length > MAX_ACP_TERMINALS) {
        const evict = order.find((id) => byId[id]?.state === 'exited') ?? order[0];
        order = order.filter((id) => id !== evict);
        const { [evict]: _gone, ...rest } = byId;
        byId = rest;
      }
    }
    byId = { ...byId, [next.terminalId]: next };
  }

  /** One `acp:terminal` (live or replayed). An exit is final: a replayed start never revives it. */
  function apply(payload: Wire) {
    const terminalId = str(payload.terminalId);
    if (!terminalId) return;
    const known = byId[terminalId];
    const state = payload.state === 'exited' ? 'exited' : 'running';
    if (known?.state === 'exited' && state === 'running') return;
    put({
      terminalId,
      state,
      command: str(payload.command) ?? known?.command,
      cwd: str(payload.cwd) ?? known?.cwd,
      sessionManagerId: str(payload.sessionManagerId) ?? known?.sessionManagerId,
      exitCode: typeof payload.exitCode === 'number' ? payload.exitCode : known?.exitCode ?? null,
      signal: str(payload.signal) ?? known?.signal ?? null,
      screen: typeof payload.screen === 'string' ? payload.screen : known?.screen ?? null
    });
  }

  /**
   * `acp:attached`'s `terminals`: what is open now. A terminal still believed running that the daemon no
   * longer lists was released while nobody watched (its exit was not kept): it is over, with no code.
   */
  function applySnapshot(list: unknown) {
    if (!Array.isArray(list)) return;
    const listed = new Set<string>();
    for (const item of list) {
      if (!item || typeof item !== 'object') continue;
      const id = str((item as Wire).terminalId);
      if (!id) continue;
      listed.add(id);
      apply(item as Wire);
    }
    for (const id of order) {
      const t = byId[id];
      if (t && t.state === 'running' && !listed.has(id)) put({ ...t, state: 'exited' });
    }
  }

  function reset() {
    byId = {};
    order = [];
  }

  return {
    get(id: string | undefined): AcpTerminalState | undefined {
      return id ? byId[id] : undefined;
    },
    /** Every terminal, in the order the agent started them. */
    get all(): AcpTerminalState[] {
      return order.map((id) => byId[id]).filter((t): t is AcpTerminalState => !!t);
    },
    /** How many are running — a running agent terminal is the chat working. */
    get runningCount(): number {
      return order.reduce((n, id) => n + (byId[id]?.state === 'running' ? 1 : 0), 0);
    },
    apply,
    applySnapshot,
    reset
  };
}

export type AcpTerminals = ReturnType<typeof createAcpTerminals>;

/** The distinct terminal ids a tool call's content names, in order (an agent may repeat the item on each update). */
export function terminalIdsOf(content: { type?: string; terminalId?: string }[]): string[] {
  const seen: string[] = [];
  for (const c of content) {
    if (c.type === 'terminal' && typeof c.terminalId === 'string' && !seen.includes(c.terminalId)) seen.push(c.terminalId);
  }
  return seen;
}

/** How a terminal ended, in a few words: "exit 0", "exit 2", "stopped (SIGHUP)", "ended". */
export function describeExit(t: Pick<AcpTerminalState, 'exitCode' | 'signal'>): string {
  if (t.signal) return `stopped (${t.signal})`;
  if (typeof t.exitCode === 'number') return `exit ${t.exitCode}`;
  return 'ended';
}
