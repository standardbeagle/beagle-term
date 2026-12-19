import { describe, it, expect, vi } from 'vitest';
import { createAcpActivity } from './acp-activity.svelte';

/**
 * What the ACP chat still reads off the raw `acp:update` stream: the plan (REPLACED wholesale, never
 * merged), the agent's commands and modes, and its silence clock. Its tool calls are not here — the
 * session daemon reduces them into the turn's work fold (chat-turn-fold.test.ts, ChatTurnFoldTests).
 */
describe('acp activity', () => {
  it('replaces the plan wholesale rather than merging it', () => {
    const a = createAcpActivity();

    a.apply('plan', {
      entries: [
        { content: 'one', priority: 'high', status: 'in_progress' },
        { content: 'two', priority: 'low', status: 'pending' }
      ]
    });
    a.apply('plan', { entries: [{ content: 'one', priority: 'high', status: 'completed' }] });

    expect(a.plan).toHaveLength(1);
    expect(a.plan[0].status).toBe('completed');
    expect(a.planDone).toBe(1);
  });

  it('records commands and mode changes the old typed events dropped', () => {
    const a = createAcpActivity();

    a.apply('available_commands_update', {
      availableCommands: [{ name: 'web', description: 'search', input: { hint: 'query' } }]
    });
    a.setModes([{ id: 'build', name: 'Build' }, { id: 'plan', name: 'Plan' }], 'build');
    a.apply('current_mode_update', { modeId: 'plan' });

    expect(a.commands[0].name).toBe('web');
    expect(a.commands[0].input?.hint).toBe('query');
    expect(a.currentModeId).toBe('plan');
  });

  it('ignores tool calls and unknown update kinds rather than throwing', () => {
    const a = createAcpActivity();

    expect(() => a.apply('some_future_variant', { anything: true })).not.toThrow();
    expect(() => a.apply('tool_call', { toolCallId: 't1', title: 'ls', kind: 'execute' })).not.toThrow();
    expect(a.plan).toHaveLength(0);
  });

  it('survives usage_update, which is not in the published variant list', () => {
    const a = createAcpActivity();
    expect(() =>
      a.apply('usage_update', { sessionUpdate: 'usage_update', used: 13712, size: 1000000 })
    ).not.toThrow();
  });

  it('reads the available_commands_update opencode sends', () => {
    const a = createAcpActivity();
    a.apply('available_commands_update', {
      sessionUpdate: 'available_commands_update',
      availableCommands: [
        { name: 'agnt', description: 'agnt toolkit (36 skills).' },
        { name: 'init', description: 'Initialise the project' }
      ]
    });
    expect(a.commands.map((c) => c.name)).toEqual(['agnt', 'init']);
  });

  /**
   * Silence is only evidence while the agent owes output. When a permission prompt is up the agent
   * is blocked on the human, and the time the human spends deciding must not be charged to it.
   */
  describe('waiting on the user', () => {
    it('stops the silence clock while a permission prompt is pending', () => {
      const a = createAcpActivity();
      expect(a.awaitingUser).toBe(false);
      a.noteAwaitingUser();
      expect(a.awaitingUser).toBe(true);
    });

    it('restarts the clock from the answer, not from before the question', () => {
      const a = createAcpActivity();
      a.noteAwaitingUser();
      const askedAt = a.lastEventAt;
      const later = Date.now() + 300_000;
      vi.spyOn(Date, 'now').mockReturnValue(later);

      a.noteUserResponded();

      expect(a.awaitingUser).toBe(false);
      expect(a.lastEventAt).toBeGreaterThan(askedAt);
      expect(a.lastEventAt).toBe(later);
      vi.restoreAllMocks();
    });

    it('self-heals: any agent output clears the flag', () => {
      const a = createAcpActivity();
      a.noteAwaitingUser();
      a.apply('tool_call_update', { toolCallId: 't1', status: 'in_progress' });
      expect(a.awaitingUser).toBe(false);

      a.noteAwaitingUser();
      a.noteActivity();
      expect(a.awaitingUser).toBe(false);
    });

    it('does not survive a reset', () => {
      const a = createAcpActivity();
      a.noteAwaitingUser();
      a.reset();
      expect(a.awaitingUser).toBe(false);
    });
  });
});
