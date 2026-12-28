/**
 * What the hosts say of the user's goals (types/project-goals.ts), made safe to hold. As in project-plan-parse.ts: a field that
 * is left out is null, an entry without what identifies it is left out, and a word from a newer daemon is kept.
 */
import { isObj, list, num, numOrNull, obj, parseSuggestion, str, strOrNull, type Fields } from './project-plan-parse';
import type { Goal, GoalChange, GoalHistory, GoalLink, GoalPiece, GoalRefusal, GoalsResult, GoalWithPieces } from '$lib/types/project-goals';

const text = (v: unknown): string | undefined => strOrNull(v) ?? undefined;
const versions = (v: Fields) => ({ version: text(v.version), past: text(v.past) });

/** The whole record, with what a newer BeagleTerm wrote in it. Without an id or a revision there is nothing to compare or to change. */
export function parseGoalRecord(v: unknown): Goal | null {
  if (!isObj(v) || typeof v.id !== 'string' || numOrNull(v.revision) === null) return null;
  return {
    ...v, id: v.id, title: str(v.title), state: str(v.state, 'open'), revision: num(v.revision), changedAt: num(v.changedAt), createdAt: num(v.createdAt),
    dueOn: text(v.dueOn), deleted: v.deleted === true || undefined, ...versions(v)
  };
}

export function parseGoalLink(v: unknown): GoalLink | null {
  if (!isObj(v) || typeof v.project !== 'string' || typeof v.piece !== 'string' || numOrNull(v.revision) === null) return null;
  return {
    ...v, project: v.project, piece: v.piece, goalId: strOrNull(v.goalId), revision: num(v.revision), changedAt: num(v.changedAt),
    now: text(v.now), nowAt: numOrNull(v.nowAt) ?? undefined, ...versions(v)
  };
}

const parsePiece = (p: Fields): GoalPiece | null =>
  (typeof p.project !== 'string' || typeof p.piece !== 'string' ? null : { project: p.project, piece: p.piece, choice: strOrNull(p.choice) });

function parseWithPieces(g: Fields): GoalWithPieces | null {
  const goal = parseGoalRecord(g.goal);
  if (!goal) return null;
  const pieces = list(g.pieces, parsePiece);
  return { goal, pieces, piecesTotal: Math.max(num(g.piecesTotal), pieces.length), dueBy: numOrNull(g.dueBy), overdue: g.overdue === true };
}

/** `project.goals`. A host that does not say whether it can read its goals has not said that there are none. */
export function parseGoals(v: unknown): GoalsResult {
  const r = obj(v);
  return {
    at: num(r.at), daemonInstanceId: str(r.daemonInstanceId), store: str(r.store, 'unavailable'), text: strOrNull(r.text),
    goals: list(r.goals, parseWithPieces), suggestions: list(r.suggestions, parseSuggestion)
  };
}

/** What a change wrote. */
export function parseGoalChange(v: unknown): GoalChange {
  const r = obj(v);
  return { goals: list(r.goals, parseGoalRecord), links: list(r.links, parseGoalLink) };
}

/** `goal.history` */
export function parseGoalHistory(v: unknown): GoalHistory {
  const r = obj(v);
  return { kept: num(r.kept), versions: list(r.versions, parseGoalRecord), links: list(r.links, parseGoalLink) };
}

/** A refusal's reason, and what it says of the goal or the link as it is now. `failed`: a refusal without a reason. */
export function parseGoalRefusal(v: unknown): GoalRefusal {
  const r = obj(v);
  return { reason: str(r.code) || 'failed', goal: parseGoalRecord(r.goal), link: parseGoalLink(r.link) };
}

/** A host that has not got the last changes yet. */
export interface HostBehind { hostKey: string; label: string; connected: boolean }

export function parseBehind(v: unknown): HostBehind[] {
  return list(obj(v).behind, (h) => (typeof h.hostKey !== 'string' ? null : { hostKey: h.hostKey, label: str(h.label) || h.hostKey, connected: h.connected === true }));
}
