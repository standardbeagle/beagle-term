/**
 * The backend's side of the user's goals for the invented worlds of plan-fixtures.ts: what `goal:list` answers, and a host that
 * keeps what the page changes. `answerPlan` hands every `goal:*` request here.
 */
// This file and plan-fixtures.ts import each other, so nothing of it is read while this one loads.
import { DAY, LOCAL, NOW, ORCHARD, REPLACED, SIGN_IN, SPRING, TIDEPOOL, UNPLUGGED, asSent, goalAnswers, scenes, type PlanScene } from './plan-fixtures';
import type { Goal, GoalLink, GoalsResult } from '$lib/types/project-goals';
import type { PlanHost, WorkPiece } from '$lib/types/project-plan';

export const refusal = (code: string, message: string, more: Record<string, unknown> = {}) =>
  Object.assign(new Error(message), { code: 'backend', payload: { error: message, code, ...more } });

const goalsOf = (scene: PlanScene): PlanHost<GoalsResult>[] => (scene.goals ??= scene.overview.map((h) => ({
  ...h, result: h.result ? { ...(h.hostKey === LOCAL && h.result.projects.some((p) => p.key === ORCHARD) ? goalAnswers.normal : goalAnswers.none), daemonInstanceId: h.result.daemonInstanceId } : null
})));

const endOf = (dueOn: string | undefined) => (dueOn ? Date.parse(`${dueOn}T00:00:00Z`) + DAY : null);

/** Every host's copy of a piece, on the lists and on its project's page. */
function patchPiece(scene: PlanScene, id: string, patch: Partial<WorkPiece>) {
  const patched = (pieces: WorkPiece[]) => pieces.map((x) => (x.id === id ? { ...x, ...patch } : x));
  scene.overview = scene.overview.map((h) => (h.result ? { ...h, result: { ...h.result, projects: h.result.projects.map((p) => ({ ...p, pieces: patched(p.pieces) })) } } : h));
  scene.work = Object.fromEntries(Object.entries(scene.work).map(([k, w]) => [k, { ...w, pieces: patched(w.pieces) }]));
}

function keep(scene: PlanScene, hostKey: string, goal: Goal) {
  scene.goals = goalsOf(scene).map((h) => {
    if (h.hostKey !== hostKey || !h.result) return h;
    const prior = h.result.goals.find((g) => g.goal.id === goal.id);
    const next = { pieces: [], piecesTotal: 0, ...prior, goal, dueBy: endOf(goal.dueOn), overdue: (endOf(goal.dueOn) ?? Infinity) <= NOW };
    return { ...h, result: { ...h.result, goals: [...h.result.goals.filter((g) => g !== prior), ...(goal.deleted ? [] : [next])] } };
  });
  for (const p of scene.overview.flatMap((h) => h.result?.projects ?? []).flatMap((p) => p.pieces)) {
    if (p.goal?.id === goal.id) patchPiece(scene, p.id, { goal: goal.deleted ? null : { id: goal.id, title: goal.title, state: goal.state, dueOn: goal.dueOn ?? null } });
  }
}

/** Puts a piece under a goal of a scene, or under none. */
export function put(scene: PlanScene, hostKey: string, project: string, piece: string, goal: Goal | null, version: string): GoalLink {
  scene.goals = goalsOf(scene).map((h) => (h.hostKey !== hostKey || !h.result ? h : {
    ...h, result: { ...h.result, goals: h.result.goals.map((g) => {
      const pieces = [...g.pieces.filter((p) => p.piece !== piece), ...(g.goal.id === goal?.id ? [{ project, piece, choice: version }] : [])];
      return { ...g, pieces, piecesTotal: pieces.length };
    }) }
  }));
  patchPiece(scene, piece, { goal: goal && { id: goal.id, title: goal.title, state: goal.state, dueOn: goal.dueOn ?? null }, goalChoice: version });
  return { project, piece, goalId: goal?.id ?? null, revision: 1, changedAt: NOW, version };
}

/** Goals with a day that fits, one that is today, one without, and one that is done. */
export function withGoals(): PlanScene {
  const s = scenes.normal();
  for (const g of [SPRING, UNPLUGGED]) keep(s, LOCAL, g);
  put(s, LOCAL, ORCHARD, 'branch:feat/rate-limits', SIGN_IN, 'v-20');
  put(s, LOCAL, ORCHARD, 'item:b-load', SPRING, 'v-21');
  put(s, LOCAL, TIDEPOOL, 'branch:feat/zstd', SPRING, 'v-22');
  put(s, LOCAL, TIDEPOOL, 'branch:feat/offline', UNPLUGGED, 'v-23');
  s.replaced = { [SIGN_IN.id]: [REPLACED] };
  return s;
}

export function withoutGoals(): PlanScene {
  const s = scenes.normal();
  s.goals = s.overview.map((h) => ({ ...h, result: h.result && { ...goalAnswers.none, daemonInstanceId: h.result.daemonInstanceId } }));
  patchPiece(s, 'branch:feat/passkeys', { goal: null, goalChoice: null });
  patchPiece(s, 'item:b-load', { suggestions: [] });
  return s;
}

let made = 0;
export function answerGoals(scene: PlanScene, type: string, payload: Record<string, unknown>): unknown {
  const hosts = goalsOf(scene);
  if (type === 'goal:list') return asSent({ hosts, behind: scene.behind ?? [] });
  if (type === 'goal:history') {
    return asSent({ hosts: hosts.map((h) => ({ ...h, result: h.result && { kept: 20, versions: h.hostKey === LOCAL ? (scene.replaced?.[String(payload.id)] ?? []) : [], links: [] } })) });
  }
  const at = String(payload.hostKey);
  const goals = hosts.find((h) => h.hostKey === at)?.result;
  if (!goals) throw refusal('not-connected', 'That computer is not connected');
  const wrote = (goal: Goal[], links: GoalLink[] = []) => asSent({ hostKey: at, goals: goal, links, behind: scene.behind ?? [] });
  const version = `v-new-${++made}`;
  const id = String(payload.id);
  const known = goals.goals.find((g) => g.goal.id === id)?.goal;
  const change = (patch: Partial<Goal>, of = known) => {
    if (!of) throw refusal('not-found', 'That goal is not on this host');
    if (payload.revision !== of.revision) throw refusal('changed', 'The goal was changed meanwhile', { goal: of });
    const next: Goal = { ...of, ...patch, revision: of.revision + 1, changedAt: NOW, version };
    keep(scene, at, next);
    return next;
  };
  const chosen = (goal: Goal | null, project = String(payload.project), piece = String(payload.piece)) => {
    const p = scene.overview.flatMap((h) => h.result?.projects ?? []).flatMap((x) => x.pieces).find((x) => x.id === piece);
    if ((p?.goalChoice ?? null) !== payload.seen) {
      throw refusal('changed', 'The goal of this work was changed meanwhile', { link: { project, piece, goalId: p?.goal?.id ?? null, revision: 9, changedAt: NOW, version: p?.goalChoice } });
    }
    return put(scene, at, project, piece, goal, version);
  };
  switch (type) {
    case 'goal:create': {
      const goal: Goal = { id: `g-new-${made}`, title: String(payload.title), state: 'open', revision: 1, changedAt: NOW, createdAt: NOW, version, ...(payload.dueOn ? { dueOn: String(payload.dueOn) } : {}) };
      keep(scene, at, goal);
      return wrote([goal]);
    }
    case 'goal:edit':
      return wrote([change({ dueOn: (payload.dueOn as string | null) ?? undefined, ...(payload.title ? { title: String(payload.title) } : {}), ...(payload.state ? { state: String(payload.state) } : {}) })]);
    case 'goal:delete': {
      const gone = change({ deleted: true });
      scene.deleted = { ...scene.deleted, [id]: { goal: gone, pieces: scene.overview.flatMap((h) => h.result?.projects ?? []).flatMap((p) => p.pieces.filter((x) => x.goalChoice && known && goals.goals.some((g) => g.goal.id === id && g.pieces.some((y) => y.piece === x.id))).map((x) => ({ project: p.key, piece: x.id, choice: x.goalChoice! }))) } };
      return wrote([gone]);
    }
    case 'goal:restore': {
      const was = scene.deleted?.[id];
      const back = change({ deleted: undefined }, was?.goal);
      for (const p of was?.pieces ?? []) put(scene, at, p.project, p.piece, back, p.choice);
      return wrote([back]);
    }
    case 'goal:link':
      if (!known) throw refusal('not-found', 'That goal is not on this host');
      return wrote([], [chosen(known)]);
    case 'goal:unlink': return wrote([], [chosen(null)]);
    case 'goal:take':
    case 'goal:refuse': {
      const idea = scene.overview.flatMap((h) => h.result?.projects ?? []).flatMap((p) => p.pieces).flatMap((x) => x.suggestions.map((s) => ({ s, x }))).find(({ s }) => s.id === payload.suggestion);
      if (!idea) throw refusal('not-found', 'That suggestion is not open any more');
      const goal = goals.goals.find((g) => g.goal.id === idea.s.goalId)?.goal ?? null;
      const link = type === 'goal:take' ? [chosen(goal, idea.s.project, idea.x.id)] : [];
      patchPiece(scene, idea.x.id, { suggestions: idea.x.suggestions.filter((s) => s !== idea.s) });
      return wrote([], link);
    }
    default: throw new Error(`No such question: ${type}`);
  }
}

