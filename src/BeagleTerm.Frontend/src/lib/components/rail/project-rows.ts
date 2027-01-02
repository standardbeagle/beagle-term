/** The rows of the Projects lens (ProjectsLens), from what the projects store knows. */
import type { CheckoutGroup, FolderGroup, ProjectGroup, ProjectMember, ProjectsView, RecentProject } from '$lib/utils/rail-projects';
import type { RunLine } from '$lib/utils/project-runs';
import type { WorkRow } from '$lib/utils/work-list';

export type ProjectRow =
  | { kind: 'project'; key: string; level: 1; tree: 'projects'; group: ProjectGroup; open: boolean; parent: null }
  | { kind: 'checkout'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; checkout: CheckoutGroup; open: boolean; parent: string }
  | { kind: 'folder'; key: string; level: 1; tree: 'unknown'; folder: FolderGroup; open: boolean; parent: null }
  | { kind: 'recent'; key: string; level: 1; tree: 'recent'; recent: RecentProject; open: false; parent: null }
  | { kind: 'run'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; run: RunLine; last: boolean; parent: string }
  | { kind: 'work'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; work: WorkRow | null; more: number; parent: string }
  | { kind: 'other'; key: string; level: 1; tree: 'other'; count: number; open: boolean; parent: null }
  | { kind: 'leaf'; key: string; level: 2 | 3; tree: 'projects' | 'unknown' | 'other'; member: ProjectMember; parent: string };

const OTHER_ROW_KEY = 'other-terminals';

/** Recent projects listed before "Show all". */
export const RECENT_PREVIEW = 12;
/** Items of the backlog listed under a project; its page has the rest. */
const WORK_PREVIEW = 5;

/**
 * The visible rows, in order (§5.3 roles): a project (L1) > its run info lines (§6.6) > a checkout
 * (L2, only when it has more than one) > its leaves; then Unknown repository; then Recent (§6.4),
 * the registry's projects with nothing open, most recently active first; then "Other terminals"
 * (§6.6), one row folded unless `otherOpen`, over the terminals in no project. Folded rows hide their
 * children. Pure, so ordering is tested directly.
 */
export function projectRows(view: ProjectsView, isFolded: (key: string) => boolean, recentLimit = RECENT_PREVIEW, otherOpen = false, workOf: (key: string) => WorkRow[] = () => []): ProjectRow[] {
  const rows: ProjectRow[] = [];
  for (const group of view.projects) {
    const work = workOf(group.key);
    const open = (group.checkouts.length > 0 || group.runs.length > 0 || work.length > 0) && !isFolded(group.key);
    rows.push({ kind: 'project', key: `project:${group.key}`, level: 1, tree: 'projects', group, open, parent: null });
    if (!open) continue;
    const parentKey = `project:${group.key}`;
    group.runs.forEach((run, i) => rows.push({
      kind: 'run', key: `${parentKey}/run:${run.id}`, level: 2, tree: 'projects', group, run,
      last: i === group.runs.length - 1, parent: parentKey
    }));
    const shown = work.length > WORK_PREVIEW ? work.slice(0, WORK_PREVIEW - 1) : work;
    for (const w of shown) rows.push({ kind: 'work', key: `${parentKey}/work:${w.key}`, level: 2, tree: 'projects', group, work: w, more: 0, parent: parentKey });
    if (shown.length < work.length) rows.push({ kind: 'work', key: `${parentKey}/work-more`, level: 2, tree: 'projects', group, work: null, more: work.length - shown.length, parent: parentKey });
    if (group.checkouts.length === 0) continue;
    if (group.checkouts.length === 1) {
      for (const member of group.checkouts[0].members)
        rows.push({ kind: 'leaf', key: `${parentKey}/${member.node.key}`, level: 2, tree: 'projects', member, parent: parentKey });
      continue;
    }
    for (const checkout of group.checkouts) {
      const cKey = `checkout:${checkout.key}`;
      const cOpen = !isFolded(cKey);
      rows.push({ kind: 'checkout', key: cKey, level: 2, tree: 'projects', group, checkout, open: cOpen, parent: parentKey });
      if (!cOpen) continue;
      for (const member of checkout.members)
        rows.push({ kind: 'leaf', key: `${cKey}/${member.node.key}`, level: 3, tree: 'projects', member, parent: cKey });
    }
  }
  for (const folder of view.unknown) {
    const fKey = `folder:unknown:${folder.key}`;
    const open = !isFolded(fKey);
    rows.push({ kind: 'folder', key: fKey, level: 1, tree: 'unknown', folder, open, parent: null });
    if (!open) continue;
    for (const member of folder.members)
      rows.push({ kind: 'leaf', key: `${fKey}/${member.node.key}`, level: 2, tree: 'unknown', member, parent: fKey });
  }
  // One with work that waits is listed however long ago it was used.
  for (const recent of view.recent.filter((r, i) => i < recentLimit || workOf(r.key).length > 0))
    rows.push({ kind: 'recent', key: `recent:${recent.key}`, level: 1, tree: 'recent', recent, open: false, parent: null });
  if (view.other.length > 0) {
    rows.push({ kind: 'other', key: OTHER_ROW_KEY, level: 1, tree: 'other', count: view.other.length, open: otherOpen, parent: null });
    if (otherOpen)
      for (const member of view.other)
        rows.push({ kind: 'leaf', key: `${OTHER_ROW_KEY}/${member.node.key}`, level: 2, tree: 'other', member, parent: OTHER_ROW_KEY });
  }
  return rows;
}
