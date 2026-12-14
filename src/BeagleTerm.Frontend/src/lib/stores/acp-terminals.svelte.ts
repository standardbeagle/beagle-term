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

import { foldTerminal, MAX_ACP_TERMINALS, type AcpTerminalState } from '$lib/utils/acp-terminal';

export { describeExit, MAX_ACP_TERMINALS, type AcpTerminalState } from '$lib/utils/acp-terminal';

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
  function apply(payload: unknown) {
    const next = foldTerminal((id) => byId[id], payload);
    if (next) put(next);
  }

  /**
   * `acp:attached`'s `terminals`: what is open now. A terminal still believed running that the daemon no
   * longer lists was released while nobody watched (its exit was not kept): it is over, with no code.
   */
  function applySnapshot(list: unknown) {
    if (!Array.isArray(list)) return;
    const listed = new Set<string>();
    for (const item of list) {
      const id = (item as { terminalId?: unknown } | null)?.terminalId;
      if (typeof id !== 'string' || !id) continue;
      listed.add(id);
      apply(item);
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
