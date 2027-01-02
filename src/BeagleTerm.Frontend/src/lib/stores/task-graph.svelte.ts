/** The tasks of every host as one picture (`backlog.graph`), read while something shows it and again after each change of a backlog. */
import { answerOf, createSource } from './plan-source.svelte';
import { silentHosts } from '$lib/utils/project-plan';
import { parseTaskGraph } from '$lib/utils/task-graph-parse';
import { pictureOf } from '$lib/utils/task-graph';
import type { TaskGraphResult } from '$lib/types/task-graph';

const source = createSource<TaskGraphResult>(() => answerOf('plan:tasks', {}, parseTaskGraph), 15_000, { changedBy: ['backlog:changed', 'backlog:removed', 'backlog:state'] });

export const taskGraphStore = {
  /** `project`: the window's key of the only one wanted. */
  picture: (project: string | null = null) => pictureOf(source.hosts, project),
  get loaded(): boolean { return source.loaded; },
  get error(): string | null { return source.error; },
  /** The hosts whose tasks are missing, or as they were. */
  get silent() { return silentHosts(source.hosts); },
  start: () => source.start(),
  refresh: () => source.refresh({ anew: true }),
  reset: () => source.reset()
};
