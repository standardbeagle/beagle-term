/**
 * The backend's side of `piece:correct` for the invented worlds of plan-fixtures.ts: a host that keeps what the user says of a
 * piece's parts and lays it over what is proven, by the rules of GoalStore.Correct and WorkPieces.ByHand.
 */
// This file and plan-fixtures.ts import each other, so nothing of it is read while this one loads.
import { NOW, asSent, piece, scenes, stage, type PlanScene } from './plan-fixtures';
import { refusal } from './goal-fixtures';
import type { WorkCorrection, WorkPiece } from '$lib/types/project-plan';

export type KeptByHost = WorkCorrection & { hostKey: string; project: string };

const isTask = (part: string) => part.startsWith('task:');
const idOf = (part: string) => part.slice(part.indexOf(':') + 1);

function holds(p: WorkPiece, part: string): { by: string } | undefined {
  const id = idOf(part);
  return part.startsWith('pr:') ? p.pullRequests.find((x) => `${x.number}` === id) : part.startsWith('item:') ? p.backlog.find((x) => x.id === id)
    : part.startsWith('terminal:') ? p.terminals.find((x) => x.processId === id) : p.tasks.find((x) => x.id === id);
}

const empty = (p: WorkPiece) => p.pullRequests.length + p.backlog.length + p.terminals.length === 0;

function lay(proven: WorkPiece[], said: WorkCorrection[]): WorkPiece[] {
  if (said.length === 0) return proven;
  let all = proven.map((p) => ({ ...p, pullRequests: [...p.pullRequests], backlog: [...p.backlog], terminals: [...p.terminals], tasks: [...p.tasks] }));
  const moved = new Set<string>();
  const move = (part: string, to: string, title: string) => {
    const from = all.find((p) => holds(p, part));
    if (!from || from.id === to) return;
    let target = all.find((p) => p.id === to);
    if (!target) all.push(target = piece(to, title, { stage: stage('branch', 'resting') }));
    const mine = { pr: from.pullRequests.filter((x) => part === `pr:${x.number}`), items: from.backlog.filter((x) => part === `item:${x.id}`) };
    const runs = new Set(mine.items.map((x) => x.processId));
    const at = from.terminals.filter((x) => part === `terminal:${x.processId}` || runs.has(x.processId));
    target.pullRequests.push(...mine.pr.map((x) => ({ ...x, by: 'user' })));
    target.backlog.push(...mine.items.map((x) => ({ ...x, by: 'user' })));
    target.terminals.push(...at.map((x) => ({ ...x, by: 'user' })));
    from.pullRequests = from.pullRequests.filter((x) => !mine.pr.includes(x));
    from.backlog = from.backlog.filter((x) => !mine.items.includes(x));
    from.terminals = from.terminals.filter((x) => !at.includes(x));
    moved.add(from.id);
  };
  // What does not belong first, so that what is put somewhere comes from where it is then.
  for (const c of [...said].sort((a, b) => Number(a.belongs) - Number(b.belongs) || a.at - b.at)) {
    if (isTask(c.part)) {
      const p = all.find((x) => x.id === c.piece);
      if (p) p.tasks = c.belongs ? [...p.tasks, { id: idOf(c.part), title: null, status: null, by: 'user' }] : p.tasks.filter((t) => t.id !== idOf(c.part));
    } else if (c.belongs) move(c.part, c.piece, idOf(c.piece));
    else if (all.some((p) => p.id === c.piece && holds(p, c.part))) move(c.part, c.part, c.part.startsWith('pr:') ? `Pull request #${idOf(c.part)}` : idOf(c.part));
  }
  all = all.filter((p) => !moved.has(p.id) || !empty(p));
  return all.map((p) => ({ ...p, corrections: said.filter((c) => c.piece === p.id || (!isTask(c.part) && holds(p, c.part))) }));
}

let made = 0;
export function answerCorrection(scene: PlanScene, payload: Record<string, unknown>): unknown {
  const [hostKey, project, id, part] = [payload.hostKey, payload.project, payload.piece, payload.part].map(String);
  const kept = (scene.corrected ??= { said: [], overview: scene.overview, work: scene.work });
  const here = scene.overview.find((h) => h.hostKey === hostKey)?.result?.projects.find((p) => p.key === project);
  if (!here) throw refusal('not-connected', 'Nothing was changed. This computer is not connected.');
  let [belongs, at] = [payload.belongs as boolean | null, id];
  const target = here.pieces.find((p) => p.id === id);
  if (belongs === false) {
    const proof = target && holds(target, part);
    if (!proof) throw refusal('not-found', 'That does not belong to this piece of work now');
    const put = proof.by === 'user' ? target.corrections.filter((c) => c.part === part && c.belongs).at(-1) : undefined;
    if (put) [belongs, at] = [null, put.piece];
    else if (!isTask(part) && target.branch === null) throw refusal('bad-request', 'That is what this piece of work is; put it with another piece instead');
  } else if (belongs && target && holds(target, part)) return { hostKey, set: null, removed: [] };
  else if (belongs && !target && (isTask(part) || !id.startsWith('branch:'))) throw refusal('not-found', 'There is no such piece of work now');
  const all = kept.said.filter((c) => c.hostKey === hostKey && c.project === project && c.part === part);
  const same = all.find((c) => c.piece === at);
  const last = isTask(part) || belongs === null ? same : [...all].sort((a, b) => a.at - b.at).at(-1);
  if (Array.isArray(payload.again) && payload.again.length === 0) {
    const moved = !isTask(part) && all.some((c) => c !== same && c.belongs);
    if (moved) throw refusal('changed', 'What belongs to this work was changed meanwhile');
    if (!same) return { hostKey, set: null, removed: [] };
  }
  if (payload.seen !== (last?.version ?? null)) throw refusal('changed', 'What belongs to this work was changed meanwhile');
  const removed = all.filter((c) => c === same || (belongs !== null && !isTask(part) && c.belongs));
  const set = belongs === null ? null : { hostKey, project, part, piece: at, belongs, at: NOW + ++made, version: `c-${made}` };
  const again = ((payload.again ?? []) as WorkCorrection[]).map((c) => ({ ...c, hostKey, project, part }));
  kept.said = [...kept.said.filter((c) => !removed.includes(c)), ...(set ? [set] : []), ...again];
  const of = (h: string, key: string) => kept.said.filter((c) => c.hostKey === h && c.project === key);
  scene.overview = kept.overview.map((h) => (h.result ? { ...h, result: { ...h.result, projects: h.result.projects.map((p) => {
    const pieces = lay(p.pieces, of(h.hostKey, p.key));
    return { ...p, pieces, piecesTotal: p.piecesTotal + pieces.length - p.pieces.length };
  }) } } : h));
  scene.work = Object.fromEntries(Object.entries(kept.work).map(([k, w]) => {
    const pieces = lay(w.pieces, of(k.slice(0, k.indexOf(' ')), k.slice(k.indexOf(' ') + 1)));
    return [k, { ...w, pieces, piecesTotal: w.piecesTotal + pieces.length - w.pieces.length }];
  }));
  return asSent({ hostKey, set, removed });
}

/** A pull request that the user took out of a piece already. */
export function withCorrection(): PlanScene {
  const s = scenes.normal();
  answerCorrection(s, { hostKey: 'local', project: s.overview[0].result!.projects[0].key, piece: 'branch:feat/rate-limits', part: 'terminal:t-limits', belongs: false, seen: null });
  return s;
}
