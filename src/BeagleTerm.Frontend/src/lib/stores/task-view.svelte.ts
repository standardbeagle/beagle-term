/** How the tasks are looked at, for as long as the window lives: as a picture or a list, and by what they are grouped on a project's page and on All projects. */
import type { GroupBy } from '$lib/utils/task-graph';

export type TaskLook = 'picture' | 'list' | 'line';
const first = { look: null as TaskLook | null, one: 'none' as GroupBy, all: 'project' as GroupBy };
let chosen = $state({ ...first });

export const taskView = {
  /** Null: the page chooses by its width. */
  get look(): TaskLook | null { return chosen.look; },
  set look(to) { chosen.look = to; },
  /** One project's tasks start without groups, all of them by project. */
  groupBy: (ofAll: boolean): GroupBy => (ofAll ? chosen.all : chosen.one),
  setGroupBy(ofAll: boolean, by: GroupBy) { chosen[ofAll ? 'all' : 'one'] = by; },
  /** Test reset. */
  reset() { chosen = { ...first }; }
};
