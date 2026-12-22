/**
 * UI actions (docs/features/ui-actions.md), the pure half: what a host's `action:list` says, which of those a place
 * offers, how each reads in a menu or the palette, and what a run's result shows. The daemon decides everything that
 * matters — which actions exist, whether one applies to a folder (`applicable`), what a run did — and this only reads
 * its answer. In particular `when` is never evaluated here: an action the daemon marked not applicable is left out,
 * and one it did not mark is offered and judged when it runs.
 */
import type { NotificationSeverity } from '$lib/types/notification-types';
import type { SearchHit } from './search-sources';

export const UI_ACTION_TARGETS = ['palette', 'folder', 'project', 'worktree', 'host'] as const;
export type UiActionTarget = (typeof UI_ACTION_TARGETS)[number];
export type UiActionSource = 'terminal' | 'installed' | 'bundled';

export interface UiAction {
  id: string;
  title: string;
  description?: string;
  targets: UiActionTarget[];
  when: string;
  source: UiActionSource;
  ownerProcessId?: string;
  ownerName?: string;
  installedBy?: string;
  /** Present on a `path` answer only: the daemon's verdict for that folder. */
  applicable?: boolean;
  /** Why not, when it is not. */
  reason?: string;
}

export type UiActionTone = 'ok' | 'info' | 'warn' | 'bad';

export interface UiActionRunResult {
  toast?: string;
  tone?: UiActionTone;
  opened?: { processId?: string; desktop?: string };
}

export interface UiActionRunState {
  runId: string;
  actionId: string;
  title: string;
  state: 'running' | 'done' | 'failed';
  exitCode?: number;
  result?: UiActionRunResult;
  error?: string;
}

/** What the window sends with a run: facts about where it was chosen, never a decision. */
export interface UiActionContext {
  path?: string;
  desktopId?: string;
  paneId?: string;
  processId?: string;
}

const str = (v: unknown): string | undefined => (typeof v === 'string' && v ? v : undefined);

function parseAction(raw: unknown): UiAction | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const id = str(r.id);
  const title = str(r.title);
  if (!id || !title) return null;
  const targets = Array.isArray(r.targets)
    ? r.targets.filter((t): t is UiActionTarget => (UI_ACTION_TARGETS as readonly string[]).includes(t as string))
    : [];
  if (targets.length === 0) return null;
  const source: UiActionSource = r.source === 'installed' || r.source === 'bundled' ? r.source : 'terminal';
  return {
    id,
    title,
    targets,
    when: str(r.when) ?? 'any',
    source,
    ...(str(r.description) ? { description: str(r.description) } : {}),
    ...(str(r.ownerProcessId) ? { ownerProcessId: str(r.ownerProcessId) } : {}),
    ...(str(r.ownerName) ? { ownerName: str(r.ownerName) } : {}),
    ...(str(r.installedBy) ? { installedBy: str(r.installedBy) } : {}),
    ...(typeof r.applicable === 'boolean' ? { applicable: r.applicable } : {}),
    ...(str(r.reason) ? { reason: str(r.reason) } : {})
  };
}

/** A host's list as its daemon sent it; anything malformed is dropped, never guessed at. */
export function parseUiActions(raw: unknown): UiAction[] {
  if (!Array.isArray(raw)) return [];
  const out: UiAction[] = [];
  const seen = new Set<string>();
  for (const r of raw) {
    const a = parseAction(r);
    if (!a || seen.has(a.id)) continue;
    seen.add(a.id);
    out.push(a);
  }
  return out;
}

/**
 * The actions a place offers: those naming its target, minus any the daemon said does not apply there. An action
 * with no verdict (no path was asked about) is offered; its `when` is the daemon's to judge when it runs.
 */
export function actionsFor(actions: readonly UiAction[], target: UiActionTarget): UiAction[] {
  return actions.filter((a) => a.targets.includes(target) && a.applicable !== false);
}

/**
 * Where an action came from, when that is worth saying: a terminal's, by the terminal's name, and an installed one, by
 * who installed it — what it runs was chosen by a script, and the user should see whose. A bundled one is BeagleTerm's.
 */
export function actionSourceHint(a: UiAction): string | null {
  if (a.source === 'bundled') return null;
  if (a.source === 'installed') return a.installedBy ? `installed by ${a.installedBy}` : 'installed';
  return a.ownerName ? `from ${a.ownerName}` : 'from a terminal';
}

/** The tooltip: the description, then where it came from. */
export function actionTooltip(a: UiAction): string {
  return [a.description, actionSourceHint(a)].filter(Boolean).join(' — ') || a.title;
}

export interface UiActionMenuItem {
  key: string;
  label: string;
  title: string;
  testId: string;
  run: () => void;
}

/** One menu item per action, in the daemon's order. What choosing one does is passed in. */
export function actionMenuItems(actions: readonly UiAction[], run: (a: UiAction) => void): UiActionMenuItem[] {
  return actions.map((a) => ({
    key: `action:${a.id}`,
    label: a.title,
    title: actionTooltip(a),
    testId: 'ui-action-item',
    run: () => run(a)
  }));
}

const TONE: Record<UiActionTone, NotificationSeverity> = { ok: 'success', info: 'info', warn: 'warning', bad: 'error' };

export interface UiActionToast {
  /** Shown once per run: a result reported while running and repeated as the run ends is one toast. */
  key: string;
  title: string;
  message: string;
  severity: NotificationSeverity;
}

/**
 * The toasts a run's report shows: its result's toast in its tone, and — for a failed run — an error naming the action
 * and why (its error, else its exit code). Keys let the caller show each once.
 */
export function toastsForRun(run: UiActionRunState): UiActionToast[] {
  const out: UiActionToast[] = [];
  // A menu title's "…" promises a question; in a report about what happened it is noise.
  const name = run.title.replace(/(…|\.\.\.)$/, '').trim() || run.title;
  const toast = run.result?.toast?.trim();
  if (toast) {
    out.push({
      key: `${run.runId}:toast:${toast}`,
      title: name,
      message: toast,
      severity: TONE[run.result?.tone ?? 'info'] ?? 'info'
    });
  }
  if (run.state === 'failed') {
    const why = run.error?.trim() || (typeof run.exitCode === 'number' ? `It exited with code ${run.exitCode}.` : 'It failed.');
    out.push({ key: `${run.runId}:failed`, title: `"${name}" failed`, message: why, severity: 'error' });
  }
  return out;
}

export function parseRunState(raw: unknown): UiActionRunState | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const runId = str(r.runId);
  if (!runId) return null;
  const state = r.state === 'done' || r.state === 'failed' ? r.state : 'running';
  const res = r.result && typeof r.result === 'object' ? (r.result as Record<string, unknown>) : null;
  const tone = res && ['ok', 'info', 'warn', 'bad'].includes(res.tone as string) ? (res.tone as UiActionTone) : undefined;
  const opened = res?.opened && typeof res.opened === 'object' ? (res.opened as Record<string, unknown>) : null;
  return {
    runId,
    actionId: str(r.actionId) ?? '',
    title: str(r.title) ?? str(r.actionId) ?? 'Action',
    state,
    ...(typeof r.exitCode === 'number' ? { exitCode: r.exitCode } : {}),
    ...(str(r.error) ? { error: str(r.error) } : {}),
    ...(res
      ? {
          result: {
            ...(str(res.toast) ? { toast: str(res.toast) } : {}),
            ...(tone ? { tone } : {}),
            ...(opened ? { opened: { processId: str(opened.processId), desktop: str(opened.desktop) } } : {})
          }
        }
      : {})
  };
}

// ---- questions a run asks ------------------------------------------------------------------------------------------

/** How long after the user chose an action a question from its run is still "the next step" and opens at once. */
export const RUN_QUESTION_WINDOW_MS = 120_000;

/** A run this window started: its terminal is who will ask. */
export interface StartedRun {
  runId: string;
  processId: string;
  startedAt: number;
  ended: boolean;
}

/** The terminal a question was asked by, when the question says (a post's poster, a surface's owner). */
export interface AskedQuestion {
  key: string;
  kind: string;
  post?: { from: { processId: string | null } };
  surface?: { ownerProcessId: string; emitter?: { processId?: string } };
}

export function askerProcessOf(q: AskedQuestion): string | null {
  if (q.kind === 'post') return q.post?.from.processId ?? null;
  if (q.kind === 'surface') return q.surface?.emitter?.processId ?? q.surface?.ownerProcessId ?? null;
  return null;
}

/**
 * The first question asked by a run this window started a moment ago and that has not ended, and that has not been
 * opened for already: the user just chose the action, so its form is the next thing they expect to see.
 */
export function questionFromRun(
  items: readonly AskedQuestion[],
  runs: readonly StartedRun[],
  now: number,
  opened: ReadonlySet<string>
): string | null {
  const live = new Set(runs.filter((r) => !r.ended && now - r.startedAt <= RUN_QUESTION_WINDOW_MS).map((r) => r.processId));
  if (live.size === 0) return null;
  for (const q of items) {
    if (opened.has(q.key)) continue;
    const asker = askerProcessOf(q);
    if (asker && live.has(asker)) return q.key;
  }
  return null;
}

// ---- the palette ---------------------------------------------------------------------------------------------------

/** Whether a palette query names an action: every word of it starts a word of the title or description. */
export function actionMatches(a: UiAction, query: string): boolean {
  const words = `${a.title} ${a.description ?? ''} ${a.id}`.toLowerCase().split(/[^a-z0-9]+/).filter(Boolean);
  const terms = query.toLowerCase().split(/\s+/).filter(Boolean);
  return terms.length > 0 && terms.every((t) => words.some((w) => w.startsWith(t)));
}

// ---- the project screen --------------------------------------------------------------------------------------------

/**
 * A project's root on one host, from that host's summary of it: the daemon's key names it (`repo:<main root>`,
 * `folder:<path>` — the same reading `windowKeyOf` makes), else its main working tree among the trees its terminals
 * stand in. Null when neither says.
 */
export function projectRootOf(summary: { key: string; features?: readonly { root: string; isLinkedWorktree: boolean }[] }): string | null {
  if (summary.key.startsWith('repo:')) return summary.key.slice(5) || null;
  if (summary.key.startsWith('folder:')) return summary.key.slice(7) || null;
  return summary.features?.find((f) => !f.isLinkedWorktree)?.root ?? null;
}

/** The palette's rows for a query: each matching action, its tooltip as the detail, run by `run`. */
export function actionSearchHits(query: string, actions: readonly UiAction[], run: (a: UiAction) => void): SearchHit[] {
  const q = query.trim().toLowerCase();
  return actions.filter((a) => actionMatches(a, q)).map((a) => ({
    key: a.id,
    title: a.title,
    detail: actionTooltip(a) === a.title ? undefined : actionTooltip(a),
    badge: 'action',
    score: a.title.toLowerCase().startsWith(q) ? 0.85 : 0.65,
    activate: { to: 'call' as const, run: () => run(a) }
  }));
}
