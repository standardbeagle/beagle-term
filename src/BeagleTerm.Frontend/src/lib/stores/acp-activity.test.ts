import { describe, it, expect, vi } from 'vitest';
import { createAcpActivity, MAX_TOOL_CALL_CONTENT, MAX_TOOL_CALLS } from './acp-activity.svelte';
import { createAcpChatState, MAX_PLACED_BATCHES } from './acp-chat-state.svelte';

/**
 * The two protocol rules this store exists to honour, and the two ways clients get them wrong:
 * tool call updates are SPARSE and keyed by id (append instead of merge and one edit renders as
 * five), and a plan update REPLACES the plan (merge instead of replace and finished work never
 * leaves the screen).
 */
describe('acp activity', () => {
  it('merges sparse tool call updates by id instead of appending', () => {
    const a = createAcpActivity();

    a.apply('tool_call', { toolCallId: 't1', title: 'read foo.ts', kind: 'read', status: 'pending' });
    a.apply('tool_call_update', { toolCallId: 't1', status: 'in_progress' });
    a.apply('tool_call_update', { toolCallId: 't1', status: 'completed' });

    expect(a.toolCalls).toHaveLength(1);
    expect(a.toolCalls[0].status).toBe('completed');
    // Absent fields mean "unchanged", not "cleared" — the update carried no title.
    expect(a.toolCalls[0].title).toBe('read foo.ts');
    expect(a.toolCalls[0].kind).toBe('read');
  });

  it('accumulates streamed content across updates', () => {
    // This is what makes a long subagent legible while it runs.
    const a = createAcpActivity();

    a.apply('tool_call', { toolCallId: 't1', title: 'tasks', kind: 'other', status: 'in_progress' });
    a.apply('tool_call_update', { toolCallId: 't1', content: [{ type: 'content', text: 'scanning…' }] });
    a.apply('tool_call_update', { toolCallId: 't1', content: [{ type: 'content', text: 'found 3' }] });

    expect(a.toolCalls[0].content.map((c) => c.text)).toEqual(['scanning…', 'found 3']);
  });

  it('materialises a call first seen via an update', () => {
    // Reconnects, and agents that only report updates, must not lose the only news available.
    const a = createAcpActivity();

    a.apply('tool_call_update', { toolCallId: 'orphan', title: 'edit', status: 'in_progress' });

    expect(a.toolCalls).toHaveLength(1);
    expect(a.toolCalls[0].id).toBe('orphan');
  });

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

  it('tracks the running call so a status line can name it', () => {
    const a = createAcpActivity();

    a.apply('tool_call', { toolCallId: 'a', title: 'first', status: 'completed' });
    a.apply('tool_call', { toolCallId: 'b', title: 'second', status: 'in_progress' });

    expect(a.activeCall?.title).toBe('second');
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

  it('ignores unknown update kinds rather than throwing', () => {
    // New protocol variants must be inert here, not fatal — that is the point of forwarding raw.
    const a = createAcpActivity();

    expect(() => a.apply('some_future_variant', { anything: true })).not.toThrow();
    expect(a.toolCalls).toHaveLength(0);
  });
});

/**
 * Captured verbatim from opencode 1.18.18 over real ACP. Synthetic fixtures agree with whatever
 * the code already assumes; these are what the agent actually sent, including the details that
 * were not obvious from the spec — the title changing mid-call, and a variant (`usage_update`)
 * that is not in the published SessionUpdate list at all.
 */
describe('against real opencode payloads', () => {
  it('renders one row for a call reported five times, with the final title', () => {
    const a = createAcpActivity();

    a.apply('tool_call', {
      sessionUpdate: 'tool_call',
      toolCallId: 'call_20e6e1a1054641238bcea3da',
      title: 'bash',
      kind: 'execute',
      status: 'pending',
      locations: [{ path: '/home/dev' }],
      rawInput: { cwd: '/home/dev' }
    });
    a.apply('tool_call_update', {
      sessionUpdate: 'tool_call_update',
      toolCallId: 'call_20e6e1a1054641238bcea3da',
      status: 'in_progress',
      kind: 'execute',
      title: 'ls',
      locations: [{ path: '/home/dev' }],
      rawInput: { command: 'ls', cwd: '/home/dev' }
    });
    a.apply('tool_call_update', {
      sessionUpdate: 'tool_call_update',
      toolCallId: 'call_20e6e1a1054641238bcea3da',
      status: 'completed'
    });

    expect(a.toolCalls).toHaveLength(1);
    // The agent renamed the call once it knew the command — the later title wins.
    expect(a.toolCalls[0].title).toBe('ls');
    expect(a.toolCalls[0].kind).toBe('execute');
    expect(a.toolCalls[0].status).toBe('completed');
    expect(a.toolCalls[0].locations[0].path).toBe('/home/dev');
  });

  it('survives usage_update, which is not in the published variant list', () => {
    // Forwarding raw is what makes an unlisted variant harmless instead of a dropped message.
    const a = createAcpActivity();

    expect(() =>
      a.apply('usage_update', {
        sessionUpdate: 'usage_update',
        used: 13712,
        size: 1000000,
        cost: { amount: 0, currency: 'USD' }
      })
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
   * Silence is only evidence while the agent owes output. When a permission prompt is up the
   * agent is blocked on the human, and the time the human spends reading, deciding and typing
   * must not be charged to the agent — that produced "No output from the agent for 4m" about an
   * agent that was waiting on an unanswered question.
   */
  describe('waiting on the user', () => {
    it('stops the silence clock while a permission prompt is pending', () => {
      const a = createAcpActivity();
      a.apply('tool_call', { toolCallId: 't1', title: 'write file', kind: 'edit', status: 'in_progress' });

      expect(a.awaitingUser).toBe(false);
      a.noteAwaitingUser();
      expect(a.awaitingUser).toBe(true);
    });

    it('restarts the clock from the answer, not from before the question', () => {
      const a = createAcpActivity();
      a.apply('tool_call', { toolCallId: 't1', title: 'write file', kind: 'edit', status: 'in_progress' });
      a.noteAwaitingUser();

      // The user leaves the prompt up for a while before answering.
      const askedAt = a.lastEventAt;
      const callAskedAt = a.toolCalls[0].updatedAt;
      const later = Date.now() + 300_000;
      vi.spyOn(Date, 'now').mockReturnValue(later);

      a.noteUserResponded();

      expect(a.awaitingUser).toBe(false);
      // Both clocks move forward, so answering cannot immediately accuse the agent of the wait.
      expect(a.lastEventAt).toBeGreaterThan(askedAt);
      expect(a.lastEventAt).toBe(later);
      expect(a.toolCalls[0].updatedAt).toBeGreaterThan(callAskedAt);
      vi.restoreAllMocks();
    });

    it('only restarts in-progress calls — a finished one keeps its end time', () => {
      const a = createAcpActivity();
      a.apply('tool_call', { toolCallId: 'done', title: 'read', kind: 'read', status: 'completed' });
      a.apply('tool_call', { toolCallId: 'live', title: 'write', kind: 'edit', status: 'in_progress' });
      a.noteAwaitingUser();

      const finishedAt = a.toolCalls.find((c) => c.id === 'done')!.updatedAt;
      vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 300_000);
      a.noteUserResponded();

      expect(a.toolCalls.find((c) => c.id === 'done')!.updatedAt).toBe(finishedAt);
      vi.restoreAllMocks();
    });

    it('self-heals: any agent output clears the flag', () => {
      // A lost permission response or an agent that proceeds anyway must not strand the clock,
      // which would silence the warning for the rest of the session.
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

  /**
   * Batches are how tool calls interleave with the prose. Deliberately coarse: agents run tools
   * concurrently, a backgrounded command lands whenever it lands, and an early read can shape
   * text written much later — so "the tools that ran between these two passages" is the honest
   * granularity, not a per-call position in the text.
   */
  describe('batching', () => {
    it('opens a batch at the first tool call and keeps later calls in it', () => {
      const a = createAcpActivity();

      a.apply('tool_call', { toolCallId: 't1', title: 'read', kind: 'read' });
      const batch = a.currentBatchId;
      expect(batch).toBeTruthy();

      a.apply('tool_call', { toolCallId: 't2', title: 'grep', kind: 'search' });
      expect(a.currentBatchId).toBe(batch);
      expect(a.callsInBatch(batch!).map((c) => c.id)).toEqual(['t1', 't2']);
    });

    it('closes the batch when the agent produces text, so the next run is separate', () => {
      const a = createAcpActivity();

      a.apply('tool_call', { toolCallId: 't1', title: 'read', kind: 'read' });
      const first = a.currentBatchId!;

      a.noteActivity();                 // a delta of assistant text
      expect(a.currentBatchId).toBeNull();

      a.apply('tool_call', { toolCallId: 't2', title: 'edit', kind: 'edit' });
      const second = a.currentBatchId!;

      expect(second).not.toBe(first);
      expect(a.callsInBatch(first).map((c) => c.id)).toEqual(['t1']);
      expect(a.callsInBatch(second).map((c) => c.id)).toEqual(['t2']);
    });

    it('keeps updates with the batch the call started in', () => {
      // A tool that finishes after the agent has moved on must not jump into the later batch —
      // it belongs where it was launched.
      const a = createAcpActivity();

      a.apply('tool_call', { toolCallId: 't1', title: 'build', kind: 'execute' });
      const first = a.currentBatchId!;
      a.noteActivity();
      a.apply('tool_call_update', { toolCallId: 't1', status: 'completed' });

      expect(a.callsInBatch(first).map((c) => c.id)).toEqual(['t1']);
      expect(a.toolCalls[0].status).toBe('completed');
    });

    it('ends calls the turn left open as interrupted, with a stopped clock', () => {
      vi.useFakeTimers();
      try {
        vi.setSystemTime(1_000);
        const a = createAcpActivity();
        a.apply('tool_call', { toolCallId: 'run', title: 'build', kind: 'execute', status: 'in_progress' });
        a.apply('tool_call', { toolCallId: 'queued', title: 'test', kind: 'execute', status: 'pending' });
        a.apply('tool_call', { toolCallId: 'done', title: 'read', kind: 'read', status: 'in_progress' });
        a.apply('tool_call_update', { toolCallId: 'done', status: 'completed' });
        vi.setSystemTime(5_000);

        a.noteTurnEnded();

        const byId = Object.fromEntries(a.toolCalls.map((c) => [c.id, c]));
        expect(byId.run).toMatchObject({ status: 'interrupted', endedAt: 5_000 });
        expect(byId.queued).toMatchObject({ status: 'interrupted', endedAt: 5_000 });
        // An outcome the agent reported is never overwritten.
        expect(byId.done).toMatchObject({ status: 'completed', endedAt: 1_000 });
        expect(a.activeCall).toBeNull();

        // The agent finishing it afterwards is believed.
        a.apply('tool_call_update', { toolCallId: 'run', status: 'completed' });
        expect(a.toolCalls.find((c) => c.id === 'run')!.status).toBe('completed');
        // Running again after all: its clock runs again.
        a.apply('tool_call_update', { toolCallId: 'queued', status: 'in_progress' });
        expect(a.toolCalls.find((c) => c.id === 'queued')!.endedAt).toBeUndefined();
      } finally {
        vi.useRealTimers();
      }
    });

    it('a turn ending with nothing open changes nothing', () => {
      const a = createAcpActivity();
      a.apply('tool_call', { toolCallId: 't1', title: 'read', kind: 'read', status: 'completed' });
      const before = a.toolCalls;
      a.noteTurnEnded();
      expect(a.toolCalls).toBe(before);
    });

    it('forgets batches on reset', () => {
      const a = createAcpActivity();
      a.apply('tool_call', { toolCallId: 't1', title: 'read', kind: 'read' });
      a.reset();
      expect(a.currentBatchId).toBeNull();
    });
  });
});

describe('acp activity retention', () => {
  it('keeps the newest output of a long-running call behind a marker', () => {
    const a = createAcpActivity();
    a.apply('tool_call', { toolCallId: 'long', title: 'subagent', kind: 'other', status: 'in_progress' });
    for (let i = 0; i < MAX_TOOL_CALL_CONTENT + 30; i++) {
      a.apply('tool_call_update', { toolCallId: 'long', content: [{ type: 'content', text: `line ${i}` }] });
    }
    const content = a.toolCalls[0].content;
    expect(content).toHaveLength(MAX_TOOL_CALL_CONTENT + 1);
    expect(content[0].trimmed).toBe(30);
    expect(content[1].text).toBe('line 30');
    expect(content.at(-1)!.text).toBe(`line ${MAX_TOOL_CALL_CONTENT + 29}`);
  });

  it('forgets the oldest finished calls of a long chat, never a running one', () => {
    const a = createAcpActivity();
    a.apply('tool_call', { toolCallId: 'running', title: 'build', kind: 'execute', status: 'in_progress' });
    for (let i = 0; i < MAX_TOOL_CALLS + 50; i++) {
      a.apply('tool_call', { toolCallId: `c${i}`, title: 'read', kind: 'read', status: 'completed' });
    }
    expect(a.toolCalls).toHaveLength(MAX_TOOL_CALLS);
    expect(a.toolCalls[0].id).toBe('running');
    expect(a.toolCalls.some((c) => c.id === 'c0')).toBe(false);
    expect(a.toolCalls.at(-1)!.id).toBe(`c${MAX_TOOL_CALLS + 49}`);
  });

  it('remembers only the most recent placed batches', () => {
    const placed = createAcpChatState().placedBatches;
    for (let i = 0; i < MAX_PLACED_BATCHES + 10; i++) placed.add(`b${i}`);
    expect(placed.size).toBe(MAX_PLACED_BATCHES);
    expect(placed.has('b0')).toBe(false);
    expect(placed.has(`b${MAX_PLACED_BATCHES + 9}`)).toBe(true);
  });
});
