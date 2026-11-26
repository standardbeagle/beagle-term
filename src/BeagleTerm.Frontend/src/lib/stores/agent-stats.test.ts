import { describe, it, expect } from 'vitest';
import { AgentStats, statItems, formatDuration, formatTokens } from './agent-stats.svelte';
import { parseCopilotQuotas } from '$lib/utils/copilot-usage';
import { recordAcpUsage } from '$lib/utils/acp-usage';
import { classifyClaudeMessage, claudeRateLimitLabel } from '$lib/utils/claude-messages';

function clocked() {
  let t = 1_000_000;
  const stats = new AgentStats(() => t);
  return { stats, advance: (ms: number) => { t += ms; }, now: () => t };
}

describe('AgentStats clocks', () => {
  it('charges a permission prompt to the user, not the agent, and counts one turn', () => {
    const { stats, advance } = clocked();
    stats.observe(true, false);   // turn starts
    advance(3000);
    stats.observe(true, true);    // prompt up
    advance(10_000);
    stats.observe(true, false);   // answered
    advance(2000);
    stats.observe(false, false);  // done
    expect(stats.turns).toBe(1);
    expect(stats.workingMs()).toBe(5000);
    expect(stats.blockedMs()).toBe(10_000);

    stats.observe(true, false);
    expect(stats.turns).toBe(2);
  });

  it('includes the open stretch, and prefers a reported duration over a replayed burst', () => {
    const { stats, advance } = clocked();
    stats.observe(true, false);
    advance(1500);
    expect(stats.workingMs()).toBe(1500);
    stats.observe(false, false);
    stats.recordTurnDuration(60_000); // a replayed turn the CLI said took a minute
    expect(stats.workingMs()).toBe(60_000);
  });

  it('dedupes a tool call re-sent as the record streams, and settles running on idle', () => {
    const { stats } = clocked();
    stats.observe(true, false);
    stats.recordToolStart('Bash', 'tu1');
    stats.recordToolStart('Bash', 'tu1');
    stats.recordToolStart('Read', 'tu2');
    expect(stats.toolCalls).toBe(2);
    expect(stats.toolsRunning).toBe(2);
    stats.recordToolEnd();
    expect(stats.toolsRunning).toBe(1);
    stats.observe(false, false);
    expect(stats.toolsRunning).toBe(0);
    expect(stats.lastTool).toBe('Read');
  });

  it('adds usage, and keeps unknown counts unknown', () => {
    const { stats } = clocked();
    stats.recordUsage({ inputTokens: 100, outputTokens: 20 });
    stats.recordUsage({ inputTokens: 50, cacheReadTokens: 1000 });
    expect(stats.inputTokens).toBe(150);
    expect(stats.outputTokens).toBe(20);
    expect(stats.cacheReadTokens).toBe(1000);
    expect(stats.cacheWriteTokens).toBeUndefined();
    stats.recordCost(0.5, 'total');
    stats.recordCost(0.7, 'total');
    expect(stats.costUsd).toBe(0.7);
  });

  it('reset clears everything', () => {
    const { stats } = clocked();
    stats.observe(true, false);
    stats.recordToolStart('x', 'a');
    stats.recordUsage({ inputTokens: 1 });
    stats.reset();
    expect(stats.snapshot()).toMatchObject({ turns: 0, toolCalls: 0, inputTokens: undefined, workingSince: null });
    stats.recordToolStart('x', 'a'); // ids are forgotten too
    expect(stats.toolCalls).toBe(1);
  });
});

describe('statItems', () => {
  it('shows only what is known', () => {
    const { stats, now } = clocked();
    const keys = statItems(stats.snapshot(), now()).map((i) => i.key);
    expect(keys).toEqual(['time']);
  });

  it('warns on a nearly full context and a nearly spent quota, and says when it resets', () => {
    const { stats, now } = clocked();
    stats.recordContext(170_000, 200_000);
    stats.recordQuota({ label: '5h', remainingPct: 10, resetsAt: now() + 2 * 3600_000 + 14 * 60_000 });
    const items = statItems(stats.snapshot(), now());
    expect(items.find((i) => i.key === 'context')).toMatchObject({ text: 'ctx 85%', warn: true });
    expect(items.find((i) => i.key === 'quota:5h')).toMatchObject({ text: '5h 10% left resets in 2h14m', warn: true });
  });

  it('compact keeps the glanceable few', () => {
    const { stats, now } = clocked();
    stats.recordContext(10, 100);
    stats.recordModel('claude-opus-5-5');
    stats.recordUsage({ inputTokens: 12_345, outputTokens: 678 });
    const keys = statItems(stats.snapshot(), now(), true).map((i) => i.key);
    expect(keys).toEqual(['time', 'tokens']);
  });

  it('formats', () => {
    expect(formatDuration(59_000)).toBe('59s');
    expect(formatDuration(61_000)).toBe('1m01s');
    expect(formatDuration(3 * 3600_000 + 5 * 60_000)).toBe('3h05m');
    expect(formatTokens(999)).toBe('999');
    expect(formatTokens(12_345)).toBe('12k');
    expect(formatTokens(1_234_567)).toBe('1.23M');
  });
});

describe('provider parsers', () => {
  it('Claude: result carries duration, cache tokens and the context window', () => {
    const msg = classifyClaudeMessage({
      type: 'result', total_cost_usd: 0.1, duration_ms: 4200,
      usage: { input_tokens: 5, output_tokens: 7, cache_read_input_tokens: 900, cache_creation_input_tokens: 40 },
      modelUsage: { 'claude-opus-5-5': { contextWindow: 200000 }, 'claude-haiku-5-5': { contextWindow: 100000 } }
    });
    expect(msg).toMatchObject({
      type: 'result', duration_ms: 4200, contextWindow: 200000,
      usage: { cache_read_input_tokens: 900, cache_creation_input_tokens: 40 }
    });
  });

  it('Claude: an assistant record keeps its tool ids, usage and model', () => {
    const msg = classifyClaudeMessage({
      type: 'assistant',
      message: { model: 'm', usage: { input_tokens: 3 }, content: [{ type: 'tool_use', id: 'tu1', name: 'Bash', input: {} }] }
    });
    expect(msg).toMatchObject({ type: 'assistant', message: { model: 'm', usage: { input_tokens: 3 }, content: [{ id: 'tu1' }] } });
  });

  it('Claude: a rate-limit event, reset in seconds', () => {
    const msg = classifyClaudeMessage({
      type: 'rate_limit_event',
      rate_limit_info: { status: 'allowed_warning', resetsAt: 1_800_000_000, rateLimitType: 'five_hour', utilization: 0.9 }
    });
    expect(msg).toEqual({ type: 'rate_limit', status: 'allowed_warning', resetsAt: 1_800_000_000_000, rateLimitType: 'five_hour', utilization: 0.9 });
    expect(claudeRateLimitLabel('five_hour')).toBe('5h');
    expect(claudeRateLimitLabel('seven_day_opus')).toBe('week (Opus)');
  });

  it('Copilot: quota snapshots in either casing; unlimited ones say nothing', () => {
    const q = parseCopilotQuotas({
      premium_interactions: { entitlementRequests: 300, usedRequests: 75, resetDate: '2026-12-01T00:00:00Z' },
      chat: { entitlementRequests: 0, usedRequests: 0, unlimited: true },
      completions: { remaining_percentage: 40 }
    });
    expect(q).toEqual([
      { label: 'premium', remainingPct: 75, resetsAt: Date.parse('2026-12-01T00:00:00Z') },
      { label: 'completions', remainingPct: 40 }
    ]);
    expect(parseCopilotQuotas(null)).toEqual([]);
  });

  it('ACP: usage_update fills context and the running cost', () => {
    const stats = new AgentStats();
    recordAcpUsage({ stats } as never, { sessionUpdate: 'usage_update', used: 13712, size: 1000000, cost: { amount: 0.25, currency: 'USD' } });
    expect(stats.contextTokens).toBe(13712);
    expect(stats.contextLimit).toBe(1000000);
    expect(stats.costUsd).toBe(0.25);
    recordAcpUsage({ stats } as never, { cost: { amount: 3, currency: 'EUR' } });
    expect(stats.costUsd).toBe(0.25);
  });
});
