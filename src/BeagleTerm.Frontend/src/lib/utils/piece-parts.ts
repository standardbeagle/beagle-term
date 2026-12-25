/**
 * What belongs to a piece of work, as the user can correct it: its parts by the ids `piece:correct` takes, the requests that
 * take one out or put it with other work, and what undoes them. The daemon decides what is allowed (ProjectGoalRpcHandler.cs);
 * here is only what a page may offer without being refused.
 */
import type { LinkProof, WorkCorrection, WorkCorrectionChange } from '$lib/types/project-plan';
import { hostInText } from './host-name';
import { joined } from './plan-words';
import type { FromHost, PlanPiece, PlanProject } from './project-plan';

export interface PiecePart {
  /** `pr:`, `item:`, `terminal:` or `task:`, and the id. */
  id: string;
  kind: string;
  name: string;
  by: LinkProof;
  /** Who has to be told: a terminal and an item are on one host, a pull request and a task on each that knows the piece. */
  hosts: FromHost[];
}

/** One request, for one host. */
export interface CorrectStep { hostKey: string; hostLabel: string; project: string; piece: string; part: string; belongs: boolean | null; seen: string | null }

const TASK = 'task:';
const BRANCH = 'branch:';
const ENDED = new Set(['finished', 'failed']);
const isTask = (part: string) => part.startsWith(TASK);
export const branchPiece = (branch: string): string => BRANCH + branch;

/** Its parts that can be corrected. A plain shell and an item that has ended are none, and a running item is one with its terminal. */
export function partsOf(p: PlanPiece): PiecePart[] {
  const at = (x: FromHost): FromHost[] => [{ hostKey: x.hostKey, hostLabel: x.hostLabel, ...(x.old ? { old: true } : {}) }];
  const items = p.backlog.filter((b) => !ENDED.has(b.state));
  const started = new Set(items.flatMap((b) => (b.processId === null ? [] : [`${b.hostKey} ${b.processId}`])));
  return [
    ...p.pullRequests.map((r) => ({ id: `pr:${r.number}`, kind: 'Pull request', name: `#${r.number}`, by: r.by, hosts: p.onHosts })),
    ...items.map((b) => ({ id: `item:${b.id}`, kind: 'Backlog', name: b.title, by: b.by, hosts: at(b) })),
    ...p.terminals.filter((t) => t.agent !== null && !started.has(`${t.hostKey} ${t.processId}`)).map((t) => ({ id: `terminal:${t.processId}`, kind: 'Agent', name: t.name, by: t.by, hosts: at(t) })),
    ...p.tasks.map((t) => ({ id: TASK + t.id, kind: 'Task', name: t.title ?? t.id, by: t.by, hosts: p.onHosts }))
  ];
}

/** What a piece is about cannot be taken out of it, only put with other work. */
export const canTakeOut = (p: PlanPiece, part: PiecePart): boolean => isTask(part.id) || p.branch !== null || part.by === 'user';

/** The other pieces a part can be put with. One without a branch is known only to its own hosts. */
export function placesFor(project: Pick<PlanProject, 'pieces'>, p: PlanPiece, part: PiecePart): PlanPiece[] {
  const asked = part.hosts.filter((h) => !h.old);
  return project.pieces.filter((x) => x.id !== p.id && (x.branch !== null || asked.every((h) => x.onHosts.some((on) => on.hostKey === h.hostKey))));
}

const later = (a: WorkCorrection, b: WorkCorrection) => a.at - b.at || (a.version < b.version ? -1 : 1);
const lastOf = <T extends WorkCorrection>(list: T[]): T | undefined => [...list].sort(later).at(-1);
const keyOn = (project: Pick<PlanProject, 'key' | 'parts'>, hostKey: string) => project.parts.find((x) => x.hostKey === hostKey)?.key ?? project.key;

/** What the user said last of a part on a host. A task can serve several pieces, so of a task it is what they said about this one. */
function seenOf(p: PlanPiece, part: string, hostKey: string): string | null {
  const said = p.corrections.filter((c) => c.hostKey === hostKey && c.part === part);
  return lastOf(isTask(part) ? said.filter((c) => c.piece === p.id) : said)?.version ?? null;
}

const stepsOn = (project: Pick<PlanProject, 'key' | 'parts'>, part: PiecePart, of: (h: FromHost) => Pick<CorrectStep, 'piece' | 'belongs' | 'seen'>): CorrectStep[] =>
  part.hosts.filter((h) => !h.old).map((h) => ({ hostKey: h.hostKey, hostLabel: h.hostLabel, project: keyOn(project, h.hostKey), part: part.id, ...of(h) }));

export function stepsOut(project: Pick<PlanProject, 'key' | 'parts'>, p: PlanPiece, part: PiecePart): CorrectStep[] {
  return stepsOn(project, part, (h) => {
    // What is here only by the user's word is taken back by that word's version, whatever this piece was called then.
    const put = part.by === 'user' ? lastOf(p.corrections.filter((c) => c.hostKey === h.hostKey && c.part === part.id && c.belongs)) : undefined;
    return { piece: p.id, belongs: false, seen: put?.version ?? seenOf(p, part.id, h.hostKey) };
  });
}

/** `to`: a piece, or `branch:` and a name that nothing is on yet. A task that is put elsewhere is taken out of here as well. */
export function stepsTo(project: Pick<PlanProject, 'key' | 'parts' | 'pieces'>, p: PlanPiece, part: PiecePart, to: string): CorrectStep[] {
  const target = project.pieces.find((x) => x.id === to);
  const put = stepsOn(project, part, (h) => ({ piece: to, belongs: true, seen: isTask(part.id) ? (target ? seenOf(target, part.id, h.hostKey) : null) : seenOf(p, part.id, h.hostKey) }));
  return isTask(part.id) ? [...put, ...stepsOut(project, p, part)] : put;
}

/** A tracker's task that nothing shows to belong here. */
export const stepsWithTask = (project: Pick<PlanProject, 'key' | 'parts'>, p: PlanPiece, task: { id: string; title: string }): CorrectStep[] =>
  stepsOn(project, { id: TASK + task.id, kind: 'Task', name: task.title, by: 'user', hosts: p.onHosts }, (h) => ({ piece: p.id, belongs: true, seen: seenOf(p, TASK + task.id, h.hostKey) }));

export type KeptCorrection = PlanPiece['corrections'][number];
export const stepBack = (project: Pick<PlanProject, 'key' | 'parts'>, c: KeptCorrection): CorrectStep =>
  ({ hostKey: c.hostKey, hostLabel: c.hostLabel, project: keyOn(project, c.hostKey), piece: c.piece, part: c.part, belongs: null, seen: c.version });

/**
 * What undoes a step, in the order to ask it: the new word is taken back, then what it replaced is said again, what a part does
 * not belong to first. `known`: the user's words on this part on that host, as they were before.
 */
export function undoSteps(step: CorrectStep, did: WorkCorrectionChange, known: WorkCorrection[]): CorrectStep[] {
  const { set, removed } = did;
  // Said before already: nothing was written now.
  if (set && known.some((c) => c.version === set.version)) return [];
  const left = lastOf(known.filter((c) => !removed.some((r) => r.version === c.version)));
  const again = [...removed].sort((a, b) => Number(a.belongs) - Number(b.belongs));
  return [
    ...(set ? [{ ...step, piece: set.piece, part: set.part, belongs: null, seen: set.version }] : []),
    ...again.map((r) => ({ ...step, piece: r.piece, part: r.part, belongs: r.belongs, seen: isTask(r.part) ? null : (left?.version ?? null) }))
  ];
}

/** Who could not be told, to follow what was done; empty where all were. */
export function untold(hosts: FromHost[]): string {
  const away = hosts.filter((h) => h.old).map((h) => hostInText(h.hostLabel));
  return away.length > 0 && away.length < hosts.length ? ` Not on ${joined(away)}, which gives no answer now.` : '';
}

export const isPlaceable = (branch: string): boolean => branch !== '' && !/[\s~^:?*[\\\x00-\x1f\x7f]/.test(branch);

/** A part by its id, wherever in the project it is now. */
export function partName(project: Pick<PlanProject, 'pieces'>, part: string): string {
  for (const p of project.pieces) {
    const found = partsOf(p).find((x) => x.id === part);
    if (found) return part.startsWith('pr:') ? `Pull request ${found.name}` : `“${found.name}”`;
  }
  return part.startsWith('pr:') ? `Pull request #${part.slice(3)}` : isTask(part) ? `Task ${part.slice(TASK.length)}` : part.startsWith('item:') ? 'A backlog item' : 'An agent';
}

const pieceName = (project: Pick<PlanProject, 'pieces'>, piece: string): string => {
  const known = project.pieces.find((x) => x.id === piece);
  return known ? `“${known.title}”` : piece.startsWith(BRANCH) ? `the branch ${piece.slice(BRANCH.length)}` : 'work that has ended';
};

/** What the user said, on the piece `p`, as a sentence. */
export function correctionWords(project: Pick<PlanProject, 'pieces'>, p: PlanPiece, c: WorkCorrection): string {
  const name = partName(project, c.part);
  const here = p.id === c.piece;
  if (!c.belongs) return `${name}: you said it does not belong ${here ? 'here' : `to ${pieceName(project, c.piece)}`}.`;
  const isHere = isTask(c.part) ? p.tasks.some((t) => TASK + t.id === c.part) : partsOf(p).some((x) => x.id === c.part && x.by === 'user');
  return isHere ? `${name}: you put it here.` : `${name}: you put it with ${pieceName(project, c.piece)}, which does not hold now.`;
}
