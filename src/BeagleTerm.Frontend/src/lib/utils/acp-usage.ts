import type { AiChatSession } from '$lib/stores/ai-chat.svelte';

const num = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);

/**
 * An ACP `usage_update` session update: `used` / `size` are the context window's fill and size in
 * tokens, `cost` the session's running cost (`{ amount, currency }`). Read tolerantly — the
 * update is still settling in the protocol, so a field that is absent or shaped otherwise is
 * simply not recorded.
 */
export function recordAcpUsage(sess: Pick<AiChatSession, 'stats'>, update: Record<string, unknown>): void {
  sess.stats.recordContext(num(update.used), num(update.size));
  const cost = update.cost;
  if (cost && typeof cost === 'object') {
    const c = cost as Record<string, unknown>;
    const currency = typeof c.currency === 'string' ? c.currency.toUpperCase() : 'USD';
    if (currency === 'USD') sess.stats.recordCost(num(c.amount), 'total');
  }
  sess.stats.recordUsage({
    inputTokens: num(update.inputTokens),
    outputTokens: num(update.outputTokens),
    cacheReadTokens: num(update.cachedReadTokens),
    cacheWriteTokens: num(update.cachedWriteTokens)
  });
}

/**
 * One turn's token counts, from the `usage` of the agent's `session/prompt` result (forwarded by the
 * daemon as `_turn_usage`). opencode, codex-acp and Antigravity report it; Copilot CLI does not, and
 * then no token count is shown rather than a zero. `thoughtTokens` are left out: agents disagree
 * on whether `outputTokens` already includes them (Antigravity's total does not add them).
 */
export function recordAcpTurnUsage(sess: Pick<AiChatSession, 'stats'>, usage: Record<string, unknown>): void {
  sess.stats.recordUsage({
    inputTokens: num(usage.inputTokens),
    outputTokens: num(usage.outputTokens),
    cacheReadTokens: num(usage.cachedReadTokens),
    cacheWriteTokens: num(usage.cachedWriteTokens)
  });
}
