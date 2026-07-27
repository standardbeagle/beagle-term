import { describe, it, expect } from 'vitest';

import {
  MAX_EXECUTIONS,
  appendExecution,
  createDefaultTabState,
  type TabState
} from './desktop-shared';
import type { Execution } from '$lib/types';

/**
 * Retention bound for a process's execution list.
 *
 * `executions` was only ever cleared wholesale (the `clear` command) — nothing evicted old
 * entries. Under the tmux model a session lives for days, so a working session accumulated one
 * Execution per command forever, each holding up to MAX_OUTPUTS (10 000) output records. The
 * desktop app's heap grew for as long as it stayed open.
 *
 * The bound must never evict an execution that is still live — one still running
 * (`activeExecutionIds`) or still awaiting its server id (`pendingCommandQueue`) — because those
 * ids are routing targets for in-flight output.
 */
describe('execution retention bound', () => {
  function exec(id: string): Execution {
    return {
      id,
      command: `cmd-${id}`,
      sessionId: 'sess-1',
      startTime: new Date(),
      outputs: []
    };
  }

  function fill(state: TabState, count: number, prefix = 'e'): void {
    for (let i = 0; i < count; i++) appendExecution(state, exec(`${prefix}-${i}`));
  }

  it('caps retained executions and keeps the newest', () => {
    const state = createDefaultTabState();

    fill(state, MAX_EXECUTIONS + 50);

    expect(state.executions).toHaveLength(MAX_EXECUTIONS);
    expect(state.executions[0].id).toBe('e-50');
    expect(state.executions[state.executions.length - 1].id).toBe(`e-${MAX_EXECUTIONS + 49}`);
  });

  it('does not evict below the cap', () => {
    const state = createDefaultTabState();

    fill(state, 10);

    expect(state.executions).toHaveLength(10);
    expect(state.executions[0].id).toBe('e-0');
  });

  it('never evicts a still-running execution', () => {
    const state = createDefaultTabState();

    // The oldest execution is still running — it must survive eviction pressure.
    appendExecution(state, exec('long-running'));
    state.activeExecutionIds.push('long-running');

    fill(state, MAX_EXECUTIONS + 50);

    expect(state.executions).toHaveLength(MAX_EXECUTIONS);
    expect(state.executions.some((e) => e.id === 'long-running')).toBe(true);
  });

  it('never evicts an execution still awaiting its server id', () => {
    const state = createDefaultTabState();

    appendExecution(state, exec('pending-1'));
    state.pendingCommandQueue.push('pending-1');

    fill(state, MAX_EXECUTIONS + 50);

    expect(state.executions.some((e) => e.id === 'pending-1')).toBe(true);
  });
});
