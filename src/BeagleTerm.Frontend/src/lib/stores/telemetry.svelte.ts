/**
 * Usage statistics, as the page sees them (docs/privacy/telemetry.md). The page decides nothing: the
 * GUI backend owns the rule (`TelemetryPolicy`) and answers `telemetry:status`; this store shows the
 * answer, carries the user's choice back, and reports facts only the page can see — which widget
 * rendered, which panel or chat opened — as keys from a closed list (`note`). The backend drops any
 * key it does not know, and counts nothing at all without consent.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange, send } from './messages';
import { tryRequest, type RpcOutcome } from './rpc';

export type TelemetryMode = 'ask' | 'on' | 'off' | 'disabled';

export interface TelemetryStatus {
  mode: TelemetryMode;
  /** Why it is disabled: `env` (BEAGLE_TELEMETRY=off), `dnt` (DO_NOT_TRACK), `dev` (a development, test or CI build),
   *  `unavailable` (this build does not offer usage statistics: nothing of them is shown). */
  reason: 'env' | 'dnt' | 'dev' | 'unavailable' | null;
  dryRun: boolean;
  /** Whether a collector is configured and deployed. Until it is, nothing is sent even after a yes. */
  collectorLive: boolean;
  endpoint: string;
  installId: string | null;
  decidedAt: string | null;
  queued: number;
  schemaVersion: number;
  /** The question was closed without an answer: `mode` stays `ask`, and it is not shown again. */
  closed?: boolean;
  /** Whether the question shows now: neither answered nor closed, and the person's first task has happened (the session server says). */
  askNow?: boolean;
}

export interface TelemetryLogEntry {
  at: string;
  kind: 'batch' | 'delete' | 'feedback';
  outcome: string;
  day: string | null;
  status: number | null;
  payload: unknown;
}

/** Widget kinds the schema lists (`widget.<kind>`; `stdinPrompt` only from older windows); any other kind is counted as plugin or other. */
export const KNOWN_WIDGET_KINDS: ReadonlySet<string> = new Set([
  'serverReady', 'testResult', 'compilationError', 'buildResult', 'stdinPrompt', 'progress', 'serviceStatus',
  'apiResponse', 'dbResultGrid', 'fileGrid', 'processGrid', 'serviceGrid', 'networkGrid', 'codeGrid',
  'transferProgress', 'gitStatus', 'gitDag', 'gitBlame', 'gitBisect', 'gitConflict', 'codeSummary',
  'codeModules', 'httpRequest', 'checks',
]);

/** The statistics key for a rendered widget. Never the kind's own text unless it is on the list. */
export function widgetKey(kind: string, isPlugin: boolean): string {
  if (KNOWN_WIDGET_KINDS.has(kind)) return `widget.${kind}`;
  return isPlugin ? 'widget.plugin' : 'widget.other';
}

export type PanelKey = 'panel.editor' | 'panel.viewer' | 'panel.database' | 'panel.browser' | 'panel.widget' | 'panel.settings';
export type AgentKey = 'agent.acp' | 'agent.copilot' | 'agent.claude';

let status = $state<TelemetryStatus | null>(null);

/** Keys already reported in this page's life: a widget re-rendering 200 times is one use, not 200 messages. */
const reportedThisMinute = new Map<string, number>();
const NOTE_COOLDOWN_MS = 60_000;

function apply(next: TelemetryStatus | null | undefined) {
  if (!next || typeof next.mode !== 'string') return;
  status = next;
}

async function refresh(): Promise<void> {
  const out = await tryRequest<TelemetryStatus>('telemetry:status', {});
  if (out.ok) apply(out.value);
}

export const telemetryStore = {
  get status() { return status; },
  /** True when the card should show. The backend's answer, never worked out here. */
  get askNow() { return status?.askNow === true; },
  /** Whether this build offers usage statistics at all. False until the backend has said so. */
  get offered() { return !!status && status.reason !== 'unavailable'; },
  /** Whether the backend is counting (asking or after a yes, not once the question was closed); notes are not sent otherwise. */
  get recording() { return !status?.closed && (status?.mode === 'ask' || status?.mode === 'on'); },

  /** Starts listening; returns the unsubscribe. Asks for the status now and after each reconnect. */
  start(): () => void {
    const offChanged = on<TelemetryStatus>('telemetry:changed', (payload) => {
      apply(payload);
      flushSync();
    });
    const offConn = onConnectionChange((change) => {
      if (change.status === 'connected') void refresh();
    });
    void refresh();
    return () => { offChanged(); offConn(); };
  },

  refresh,

  async decide(allow: boolean): Promise<RpcOutcome<TelemetryStatus>> {
    const out = await tryRequest<TelemetryStatus>('telemetry:decide', { allow });
    if (out.ok) apply(out.value);
    return out;
  },

  /** The card's X. It goes at once, whatever becomes of the request; the backend keeps that it was closed. */
  async close(): Promise<RpcOutcome<TelemetryStatus>> {
    if (status) status = { ...status, askNow: false, closed: true };
    const out = await tryRequest<TelemetryStatus>('telemetry:close', {});
    if (out.ok) apply(out.value);
    return out;
  },

  /** Today's batch exactly as it would be sent, pretty-printed. */
  preview(): Promise<RpcOutcome<{ json: string; payload: unknown }>> {
    return tryRequest('telemetry:preview', {});
  },

  async log(): Promise<TelemetryLogEntry[]> {
    const out = await tryRequest<{ entries: TelemetryLogEntry[] }>('telemetry:log', {});
    return out.ok && Array.isArray(out.value.entries) ? out.value.entries : [];
  },

  async deleteMyData(): Promise<RpcOutcome<{ ids: number; deleted: number; failed: number; collectorContacted: boolean }>> {
    const out = await tryRequest<{ ids: number; deleted: number; failed: number; collectorContacted: boolean }>(
      'telemetry:delete', {}, { timeoutMs: 60_000 });
    await refresh();
    return out;
  },

  async resetId(): Promise<void> {
    const out = await tryRequest<TelemetryStatus>('telemetry:resetId', {});
    if (out.ok) apply(out.value);
  },

  /**
   * Reports one use of something only the page sees. Fire-and-forget, rate-limited per key, and
   * nothing at all unless the backend is counting.
   */
  note(key: string): void {
    if (!telemetryStore.recording) return;
    const now = Date.now();
    const last = reportedThisMinute.get(key);
    if (last !== undefined && now - last < NOTE_COOLDOWN_MS) return;
    reportedThisMinute.set(key, now);
    if (reportedThisMinute.size > 256) reportedThisMinute.clear();
    send('telemetry:note', { key });
  },

  /** Test seam. */
  _setStatus(next: TelemetryStatus | null) { status = next; reportedThisMinute.clear(); },
};
