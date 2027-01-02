/** The tabs of a project's page, and which of them each section of the page is on: every way to a section goes through `tabOf`. */
export type ProjectTab = 'now' | 'tasks' | 'pieces' | 'checks' | 'folders' | 'time' | 'prompts';

export const PROJECT_TABS: ReadonlyArray<{ id: ProjectTab; name: string; sections: readonly string[] }> = [
  { id: 'now', name: 'Now', sections: ['project-needs', 'project-agents', 'project-answers', 'project-landing', 'project-running', 'project-up-next', 'project-terminals', 'project-today', 'project-merged'] },
  { id: 'tasks', name: 'Tasks', sections: ['project-backlog'] },
  { id: 'pieces', name: 'Goals and pieces', sections: ['project-work', 'project-issues', 'project-tasks'] },
  { id: 'checks', name: 'Checks', sections: ['project-runs', 'project-pull-requests', 'project-checks', 'more-checks'] },
  { id: 'folders', name: 'Folders and branches', sections: ['project-branches', 'more-folders'] },
  { id: 'time', name: 'Time and resources', sections: ['more-time', 'more-resources', 'project-summaries'] },
  { id: 'prompts', name: 'Prompts', sections: ['more-prompts'] }
];

export const tabOf = (section: string | null): ProjectTab => PROJECT_TABS.find((t) => section !== null && t.sections.includes(section))?.id ?? 'now';
