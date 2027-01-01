/**
 * What an agent chat has cost and done so far — one shape for /claude and /acp, so the
 * chat header and the dock card read the same numbers whichever protocol produced them.
 *
 * Two kinds of input, kept apart on purpose:
 *
 * - **Clocks** (working / blocked on the user) are measured HERE, from the session's own
 *   `isProcessing` and `blockedOnUser` transitions (`observe`, called by the session's setters). No
 *   provider reports how long a turn sat on a permission prompt, and three providers keeping three
 *   stopwatches is how the activity state drifted apart before it was shared.
 * - **Counts** (tokens, cost, tool calls, context fill, quota) are what a provider was TOLD by its
 *   agent, pushed in through the `record*` methods. A provider that never hears a number leaves it
 *   undefined, and the strip leaves it out rather than showing a zero it does not know.
 *
 * A replayed transcript (a reload re-reading the agent's history) arrives in a burst, so a clock
 * measured over it reads ~0. A provider that knows a turn's real duration (`result.duration_ms`
 * for Claude) reports it with {@link AgentStats.recordTurnDuration}, and {@link workingMs} takes
 * whichever is larger.
 */
import { dollars, count, full } from '$lib/utils/formats.svelte';

export interface AgentQuota {
  /** Which window this is: "5h", "weekly", "premium requests"... as the provider names it. */
  label: string;
  /** 0..100, how much of the window is LEFT. Undefined when the provider only says a status. */
  remainingPct?: number;
  /** Epoch ms the window resets. */
  resetsAt?: number;
  /** The provider's own status word when it gives one (Claude: allowed / allowed_warning / rejected). */
  status?: string;
}

export interface AgentStatsSnapshot {
  startedAt: number;
  turns: number;
  workingMs: number;
  blockedMs: number;
  /** When the current working / blocked stretch began (null when idle). */
  workingSince: number | null;
  blockedSince: number | null;
  toolCalls: number;
  toolsRunning: number;
  lastTool?: string;
  inputTokens?: number;
  outputTokens?: number;
  cacheReadTokens?: number;
  cacheWriteTokens?: number;
  costUsd?: number;
  contextTokens?: number;
  contextLimit?: number;
  model?: string;
  quotas: AgentQuota[];
}

export interface AgentUsage {
  inputTokens?: number;
  outputTokens?: number;
  cacheReadTokens?: number;
  cacheWriteTokens?: number;
}

/** What a chat did before the part of its record that this window reads. */
export interface PastTotals extends AgentUsage {
  turns?: number;
  toolCalls?: number;
  workingMs?: number;
  blockedMs?: number;
  costUsd?: number | null;
}

function add(a: number | undefined, b: number | undefined): number | undefined {
  if (b === undefined || !Number.isFinite(b)) return a;
  return (a ?? 0) + b;
}

export class AgentStats {
  startedAt = $state(Date.now());
  turns = $state(0);
  toolCalls = $state(0);
  toolsRunning = $state(0);
  lastTool: string | undefined = $state(undefined);
  inputTokens: number | undefined = $state(undefined);
  outputTokens: number | undefined = $state(undefined);
  cacheReadTokens: number | undefined = $state(undefined);
  cacheWriteTokens: number | undefined = $state(undefined);
  costUsd: number | undefined = $state(undefined);
  contextTokens: number | undefined = $state(undefined);
  contextLimit: number | undefined = $state(undefined);
  model: string | undefined = $state(undefined);
  quotas: AgentQuota[] = $state([]);

  // The clocks. `measured*` is closed stretches; `*Since` the open one.
  private measuredWorkingMs = $state(0);
  private measuredBlockedMs = $state(0);
  private reportedWorkingMs = $state(0);
  /** Of the part of the record that was not read here. */
  private pastWorkingMs = $state(0);
  private pastBlockedMs = $state(0);
  workingSince: number | null = $state(null);
  blockedSince: number | null = $state(null);
  // Plain: the last processing value observe() saw — a rising edge is a turn.
  private processing = false;
  // Plain: tool ids already counted (Claude re-sends an assistant record as it streams).
  private seenTools = new Set<string>();
  /** Counts the readings of the record, so that what was asked for one is not added to the next. */
  reading = 0;
  // Plain: the requests that the part of the record read so far left open.
  private asked = new Set<string>();
  // Plain: when what is being read of the record was. The clocks go by it until the reading is over.
  private moment: number | null = null;
  // Plain: the record is about to be read again, so what the clocks hold will be counted anew.
  private again = false;

  constructor(private readonly now: () => number = Date.now) {
    this.startedAt = now();
  }

  reset(): void {
    this.startedAt = this.now();
    this.turns = 0;
    this.toolCalls = 0;
    this.toolsRunning = 0;
    this.lastTool = undefined;
    this.inputTokens = this.outputTokens = this.cacheReadTokens = this.cacheWriteTokens = undefined;
    this.costUsd = undefined;
    this.contextTokens = this.contextLimit = undefined;
    this.model = undefined;
    this.quotas = [];
    this.measuredWorkingMs = this.measuredBlockedMs = this.reportedWorkingMs = this.pastWorkingMs = this.pastBlockedMs = 0;
    this.workingSince = this.blockedSince = null;
    this.processing = this.again = false;
    this.moment = null;
    this.reading++;
    this.asked.clear();
    this.seenTools.clear();
  }

  /**
   * The session's state changed. Working = processing and NOT blocked: a turn parked on a
   * permission prompt is the user's time, not the agent's, and reporting it as work is the same
   * mistake the activity ring refuses to make. Idle → processing is a new turn.
   */
  observe(processing: boolean, blocked: boolean): void {
    const t = this.moment ?? this.now();
    if (processing && !this.processing) this.turns++;
    this.processing = processing;
    const working = processing && !blocked;
    const isBlocked = processing && blocked;
    if (working && this.workingSince === null) {
      this.workingSince = t;
    } else if (!working && this.workingSince !== null) {
      this.measuredWorkingMs += Math.max(0, t - this.workingSince);
      this.workingSince = null;
    }
    if (isBlocked && this.blockedSince === null) {
      this.blockedSince = t;
    } else if (!isBlocked && this.blockedSince !== null) {
      this.measuredBlockedMs += Math.max(0, t - this.blockedSince);
      this.blockedSince = null;
    }
    if (!processing) this.toolsRunning = 0;
  }

  /** Turns this chat had before it was opened here, as its record says. The one that still runs is among them. */
  recordPastTurns(count: number): void {
    this.turns += count;
  }

  /** The turn that {@link observe} is about to see run began before this chat was opened here: it is no new one. */
  turnGoesOn(): void {
    this.processing = true;
  }

  /** A provider-reported turn duration (real time, even when the turn was replayed in a burst). */
  recordTurnDuration(ms: number | undefined): void {
    if (ms !== undefined && Number.isFinite(ms) && ms > 0) this.reportedWorkingMs += ms;
  }

  /** A tool call began. `id` dedupes a call the provider reports more than once. */
  recordToolStart(name: string | undefined, id?: string): void {
    if (id) {
      if (this.seenTools.has(id)) return;
      this.seenTools.add(id);
    }
    this.toolCalls++;
    this.toolsRunning++;
    if (name) this.lastTool = name;
  }

  /** What the chat did before the part of its record that was read here, as its host counts it. */
  recordPast(past: PastTotals): void {
    this.turns += past.turns ?? 0;
    this.toolCalls += past.toolCalls ?? 0;
    if (past.workingMs && Number.isFinite(past.workingMs) && past.workingMs > 0) this.pastWorkingMs += past.workingMs;
    if (past.blockedMs && Number.isFinite(past.blockedMs) && past.blockedMs > 0) this.pastBlockedMs += past.blockedMs;
    // Nothing reported any: unknown, not zero.
    if (past.inputTokens || past.outputTokens) this.recordUsage(past);
    // A running total: the newer one stands.
    if (this.costUsd === undefined) this.recordCost(past.costUsd ?? undefined, 'total');
  }

  /** The chat's record is read again from its start: what it told is counted anew. So are the clocks, once it tells times. */
  recordAgain(): void {
    this.turns = this.toolCalls = this.toolsRunning = this.reportedWorkingMs = this.pastWorkingMs = this.pastBlockedMs = 0;
    this.reading++;
    this.asked.clear();
    this.inputTokens = this.outputTokens = this.cacheReadTokens = this.cacheWriteTokens = undefined;
    this.seenTools.clear();
    this.moment = null;
    this.again = true;
  }

  /** What is read of the record now was then (epoch ms, the host's clock). */
  readingAt(at: number): void {
    if (this.again) this.measuredWorkingMs = this.measuredBlockedMs = 0;
    this.again = false;
    this.moment = at;
  }

  /**
   * The record is read: the clocks go by this window's time again. A turn that does not go on ended with the last thing on record.
   * @param ageMs How long ago the chat began, by its host.
   * @param hostNow What the host's clock says now (epoch ms): what goes on began by that clock, and is measured by this window's.
   */
  recordRead(ageMs: unknown, goesOn: boolean, hostNow?: number): void {
    if (!goesOn) this.observe(false, false);
    else if (this.moment !== null && hostNow !== undefined && Number.isFinite(hostNow)) {
      const ahead = this.now() - hostNow;
      if (this.workingSince !== null) this.workingSince += ahead;
      if (this.blockedSince !== null) this.blockedSince += ahead;
    }
    this.asked.clear();
    this.moment = null;
    this.again = false;
    this.recordAge(ageMs);
  }

  /** A request to the user in the part of the record being read: the turn waited from there until the last open one was answered. */
  recordAsked(requestId: string, open: boolean): void {
    if (open ? this.asked.has(requestId) : !this.asked.delete(requestId)) return;
    if (open) this.asked.add(requestId);
    if (this.processing) this.observe(true, this.asked.size > 0);
  }

  private recordAge(ms: unknown): void {
    if (typeof ms === 'number' && Number.isFinite(ms) && ms >= 0) this.startedAt = this.now() - ms;
  }

  recordToolEnd(): void {
    if (this.toolsRunning > 0) this.toolsRunning--;
  }

  /** Adds one model call's (or one turn's) token counts. */
  recordUsage(u: AgentUsage | undefined): void {
    // All zero is a turn that was cut off before anybody counted, not one that cost nothing.
    if (!u || !(u.inputTokens || u.outputTokens || u.cacheReadTokens || u.cacheWriteTokens)) return;
    this.inputTokens = add(this.inputTokens, u.inputTokens);
    this.outputTokens = add(this.outputTokens, u.outputTokens);
    this.cacheReadTokens = add(this.cacheReadTokens, u.cacheReadTokens);
    this.cacheWriteTokens = add(this.cacheWriteTokens, u.cacheWriteTokens);
  }

  /** `total` replaces (a provider that reports a running total); otherwise the cost is added. */
  recordCost(usd: number | undefined, mode: 'add' | 'total' = 'add'): void {
    if (usd === undefined || !Number.isFinite(usd)) return;
    this.costUsd = mode === 'total' ? usd : (this.costUsd ?? 0) + usd;
  }

  recordContext(tokens: number | undefined, limit?: number): void {
    // A refused call counts nothing: what fills the context is still there.
    if (tokens !== undefined && Number.isFinite(tokens) && tokens > 0) this.contextTokens = tokens;
    if (limit !== undefined && Number.isFinite(limit) && limit > 0) this.contextLimit = limit;
  }

  recordModel(model: string | undefined): void {
    if (model) this.model = model;
  }

  /** Replaces the quota of the same label; the others stand. */
  recordQuota(q: AgentQuota): void {
    this.quotas = [...this.quotas.filter((x) => x.label !== q.label), q];
  }

  /** Working time to `at`, the open stretch included. */
  workingMs(at: number = this.now()): number {
    const live = this.measuredWorkingMs + (this.workingSince !== null ? at - this.workingSince : 0);
    return this.pastWorkingMs + Math.max(live, this.reportedWorkingMs);
  }

  blockedMs(at: number = this.now()): number {
    return this.pastBlockedMs + this.measuredBlockedMs + (this.blockedSince !== null ? at - this.blockedSince : 0);
  }

  snapshot(at: number = this.now()): AgentStatsSnapshot {
    return {
      startedAt: this.startedAt,
      turns: this.turns,
      workingMs: this.workingMs(at),
      blockedMs: this.blockedMs(at),
      workingSince: this.workingSince,
      blockedSince: this.blockedSince,
      toolCalls: this.toolCalls,
      toolsRunning: this.toolsRunning,
      lastTool: this.lastTool,
      inputTokens: this.inputTokens,
      outputTokens: this.outputTokens,
      cacheReadTokens: this.cacheReadTokens,
      cacheWriteTokens: this.cacheWriteTokens,
      costUsd: this.costUsd,
      contextTokens: this.contextTokens,
      contextLimit: this.contextLimit,
      model: this.model,
      quotas: this.quotas
    };
  }
}

// ── Formatting ─────────────────────────────────────────────────────────────────────────────────

export function formatDuration(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m${String(s % 60).padStart(2, '0')}s`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h}h${String(m % 60).padStart(2, '0')}m`;
  return `${Math.floor(h / 24)}d${h % 24}h`;
}

export function formatTokens(n: number): string {
  if (n < 1000) return String(n);
  if (n < 10_000) return `${count(n / 1000, 1)}k`;
  if (n < 1_000_000) return `${Math.round(n / 1000)}k`;
  return `${count(n / 1_000_000, n < 10_000_000 ? 2 : 1)}M`;
}

export function formatCost(usd: number): string {
  if (usd === 0) return dollars(0, 0);
  if (usd < 0.01) return `<${dollars(0.01)}`;
  return dollars(usd, usd < 10 ? 2 : 0);
}

/** "in 2h14m" / "in 3d4h" / "now". */
export function formatResetIn(resetsAt: number, now: number): string {
  const ms = resetsAt - now;
  return ms <= 0 ? 'now' : `in ${formatDuration(ms)}`;
}

/** "in 4h12m" / "in 12m" / "in <1m" / "now", for a minute clock. */
export function formatResetInMinutes(resetsAt: number, now: number): string {
  const ms = resetsAt - now;
  return ms <= 0 ? 'now' : `in ${formatMinutes(ms)}`;
}

export interface StatItem {
  key: string;
  /** Short text for the strip. */
  text: string;
  /** Longer explanation for the tooltip. */
  title: string;
  /** Draws attention: a quota nearly gone, a context nearly full. */
  warn?: boolean;
}

/**
 * The strip, in reading order. Only what is known is shown. `compact` (the dock card) keeps the
 * few that answer "is this costing me / is it stuck": time, tokens, cost or quota, tools.
 */
/** Minutes, for a clock that ticks once a minute: "<1m", "12m", "2h05m", "3d4h". */
export function formatMinutes(ms: number): string {
  return ms < 60_000 ? '<1m' : formatDuration(Math.floor(ms / 60_000) * 60_000).replace(/m00s$/, 'm');
}

/**
 * `coarse`: the caller's clock ticks once a minute (nothing on the strip is moving by the second), so what
 * moves with it is said in minutes rather than as seconds that would stand still for a minute.
 */
export function statItems(s: AgentStatsSnapshot, now: number, compact = false, coarse = false): StatItem[] {
  const items: StatItem[] = [];
  const up = now - s.startedAt;
  const upText = coarse ? formatMinutes(up) : formatDuration(up);
  items.push({
    key: 'time',
    text: compact ? formatDuration(s.workingMs) : `${formatDuration(s.workingMs)} / ${upText}`,
    title: `Agent working ${formatDuration(s.workingMs)} of ${formatDuration(up)} open, over ${s.turns} turn${s.turns === 1 ? '' : 's'}`
  });
  if (s.blockedMs >= 1000 || s.blockedSince !== null) {
    items.push({
      key: 'blocked',
      text: `⏸ ${formatDuration(s.blockedMs)}`,
      title: `Waiting on you: ${formatDuration(s.blockedMs)} in total${s.blockedSince !== null ? ' (waiting now)' : ''}`,
      warn: s.blockedSince !== null
    });
  }
  if (!compact && s.turns > 0) {
    items.push({ key: 'turns', text: `${s.turns} turn${s.turns === 1 ? '' : 's'}`, title: 'Prompts the agent has worked on' });
  }
  const tokIn = (s.inputTokens ?? 0) + (s.cacheReadTokens ?? 0) + (s.cacheWriteTokens ?? 0);
  if (s.inputTokens !== undefined || s.outputTokens !== undefined) {
    const cache = (s.cacheReadTokens ?? 0) > 0 ? `, ${formatTokens(s.cacheReadTokens!)} from cache` : '';
    items.push({
      key: 'tokens',
      text: `↑${formatTokens(tokIn)} ↓${formatTokens(s.outputTokens ?? 0)}`,
      title: `Tokens in ${count(tokIn)}${cache}; out ${count(s.outputTokens ?? 0)}`
    });
  }
  if (s.contextTokens !== undefined && !compact) {
    const pct = s.contextLimit ? Math.round((s.contextTokens / s.contextLimit) * 100) : undefined;
    items.push({
      key: 'context',
      text: pct !== undefined ? `ctx ${pct}%` : `ctx ${formatTokens(s.contextTokens)}`,
      title: s.contextLimit
        ? `Context window: ${count(s.contextTokens)} of ${count(s.contextLimit)} tokens`
        : `Context: ${count(s.contextTokens)} tokens`,
      warn: pct !== undefined && pct >= 80
    });
  }
  if (s.costUsd !== undefined && s.costUsd > 0) {
    items.push({ key: 'cost', text: formatCost(s.costUsd), title: `Cost so far: ${dollars(s.costUsd, 4)}` });
  }
  const quotas = compact ? s.quotas.slice(0, 1) : s.quotas;
  for (const q of quotas) {
    const left = q.remainingPct !== undefined ? `${Math.round(q.remainingPct)}% left` : (q.status ?? '');
    const reset = q.resetsAt !== undefined ? `resets ${coarse ? formatResetInMinutes(q.resetsAt, now) : formatResetIn(q.resetsAt, now)}` : '';
    items.push({
      key: `quota:${q.label}`,
      text: [q.label, left, compact ? '' : reset].filter(Boolean).join(' '),
      title: [`${q.label} limit`, left, reset && `${reset} (${full(q.resetsAt!)})`].filter(Boolean).join(' · '),
      warn: (q.remainingPct !== undefined && q.remainingPct <= 15) || q.status === 'rejected' || q.status === 'allowed_warning'
    });
  }
  if (s.toolCalls > 0) {
    items.push({
      key: 'tools',
      text: `🔧 ${s.toolCalls}${s.toolsRunning > 0 ? ` (${s.toolsRunning} open)` : ''}`,
      title: `Tool calls: ${s.toolCalls}${s.lastTool ? `; last: ${s.lastTool}` : ''}`
    });
  }
  if (s.model && !compact) items.push({ key: 'model', text: s.model, title: `Model: ${s.model}` });
  return items;
}

/** True while a stat moves on its own (a stretch is open), so a view needs a ticking clock. */
export function statsNeedClock(s: { workingSince: number | null; blockedSince: number | null }): boolean {
  return s.workingSince !== null || s.blockedSince !== null;
}
