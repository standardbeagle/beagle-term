import type { AgentQuota } from '$lib/stores/agent-stats.svelte';

/**
 * `copilot:usage` — one model call, as the daemon forwards the SDK's AssistantUsageEvent.
 * `cost` is Copilot's premium-request MULTIPLIER for the call (1 for a premium model, 0 for an
 * included one), not money; the strip counts it as premium requests.
 */
export interface CopilotUsagePayload {
  sessionId: string;
  model?: string;
  inputTokens?: number;
  outputTokens?: number;
  cacheReadTokens?: number;
  cacheWriteTokens?: number;
  cost?: number;
  durationMs?: number;
  quotaSnapshots?: unknown;
}

export interface CopilotContextUsagePayload {
  sessionId: string;
  tokenLimit?: number;
  currentTokens?: number;
}

const num = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);
const rec = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);

const QUOTA_LABELS: Record<string, string> = {
  premium_interactions: 'premium',
  premiumInteractions: 'premium',
  chat: 'chat',
  completions: 'completions'
};

/**
 * The SDK's quota snapshots, keyed by quota kind, each `{ entitlementRequests, usedRequests,
 * remainingPercentage, resetDate, ... }` — read in either casing, because the daemon serialises
 * the SDK's object and its keys are whatever the CLI sent. An unlimited entitlement
 * (`entitlementRequests` 0 or negative with nothing used against it) says nothing and is dropped.
 */
export function parseCopilotQuotas(raw: unknown): AgentQuota[] {
  if (!rec(raw)) return [];
  const out: AgentQuota[] = [];
  for (const [kind, v] of Object.entries(raw)) {
    if (!rec(v)) continue;
    const entitlement = num(v.entitlementRequests ?? v.entitlement_requests ?? v.entitlement);
    const used = num(v.usedRequests ?? v.used_requests);
    let remainingPct = num(v.remainingPercentage ?? v.remaining_percentage ?? v.percentRemaining);
    if (remainingPct === undefined && entitlement && entitlement > 0 && used !== undefined) {
      remainingPct = Math.max(0, (1 - used / entitlement) * 100);
    }
    if (v.unlimited === true || (remainingPct === undefined && !(entitlement && entitlement > 0))) continue;
    const resetRaw = v.resetDate ?? v.reset_date ?? v.resetsAt;
    const resetsAt = typeof resetRaw === 'string' ? Date.parse(resetRaw) : num(resetRaw);
    out.push({
      label: QUOTA_LABELS[kind] ?? kind.replace(/_/g, ' '),
      remainingPct,
      ...(resetsAt !== undefined && !Number.isNaN(resetsAt) ? { resetsAt } : {})
    });
  }
  return out;
}
