/**
 * The project view's data: every connected host's own `project.summary`, asked through the backend's
 * `project:summary` (one reply, a part per host) and merged by the window's project key
 * (utils/project-summary.ts). The daemons decide what a project is doing; this store holds the latest
 * answer and nothing else.
 *
 * Asked while something shows it: the sidebar's mini view and the detail panel each `start()` a viewer
 * (counted), and the store polls every `PROJECT_SUMMARY_POLL_MS` while the window is visible, at once on
 * becoming visible. The detail panel asks the hosts its project lives on for that project in detail
 * (turns, commits) — `detail(view)` — on its own, faster, cadence.
 *
 * `projectPanel` is the one flag for the detail panel, like `fleetPanel`. Nothing in the window opens it any more: a
 * project opens on its page (plan-view.svelte.ts).
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';
import { planAccess } from './plan-access.svelte';
import { stepIndex } from './view-nav';
import { mergeProjects, parseSummaryHosts } from '$lib/utils/project-summary';
import { answerPrompt, type PromptAnswerResult } from '$lib/utils/prompt-answer';
import type { ProjectSummaryHost, ProjectView, PromptChoice } from '$lib/types/project-summary';

export const PROJECT_SUMMARY_POLL_MS = 10_000;
/** The panel's detail cadence: its timeline is what someone is reading now. */
export const PROJECT_DETAIL_POLL_MS = 5_000;
const REQUEST_TIMEOUT_MS = 25_000;

function createProjectSummaryStore() {
  let hosts = $state<ProjectSummaryHost[]>([]);
  let projects = $state<ProjectView[]>([]);
  let error = $state<string | null>(null);
  let loaded = $state(false);
  /** When each host was last read, kept while a later read of it fails. */
  let readAt = $state.raw<Record<string, number>>({});
  let viewers = 0;
  let stopPoll: (() => void) | undefined;
  let lastRaw = '';
  let inFlight: Promise<void> | null = null;

  async function refreshNow() {
    const outcome = await tryRequest<unknown>('project:summary', {}, { timeoutMs: REQUEST_TIMEOUT_MS });
    if (!outcome.ok) {
      // Could not ask is not "no projects": keep the last answer, and say why.
      error = outcome.error.message;
      flushSync();
      return;
    }
    // An unchanged answer changes nothing: no new arrays, no flush, no re-render of the sidebar every poll.
    const raw = JSON.stringify(outcome.value);
    if (loaded && error === null && raw === lastRaw) return;
    lastRaw = raw;
    apply(parseSummaryHosts(outcome.value));
  }

  function apply(next: ProjectSummaryHost[]) {
    hosts = next;
    readAt = { ...readAt, ...Object.fromEntries(next.flatMap((h) => (h.summary ? [[h.hostKey, h.summary.at]] : []))) };
    projects = mergeProjects(next);
    error = null;
    loaded = true;
    flushSync();
  }

  function refresh(): Promise<void> {
    inFlight ??= refreshNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  function onVisible() {
    if (pageVisibility.isVisible()) void refresh();
  }

  function start(): () => void {
    if (viewers++ === 0) {
      void refresh();
      stopPoll = whileInUse(onVisible, PROJECT_SUMMARY_POLL_MS);
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      if (--viewers === 0) {
        stopPoll?.();
        stopPoll = undefined;
      }
    };
  }

  /**
   * One project in detail: each host it lives on asked for it by that host's own key, merged. Resolves to
   * the merged view (null when no host answered for it) and the hosts' errors.
   */
  async function detail(view: Pick<ProjectView, 'key' | 'parts'>): Promise<{ view: ProjectView | null; errors: string[] }> {
    const answers = await Promise.all(view.parts.map((part) =>
      tryRequest<unknown>('project:summary', { hostKey: part.hostKey, key: part.summary.key }, { timeoutMs: REQUEST_TIMEOUT_MS })));
    const got: ProjectSummaryHost[] = [];
    const errors: string[] = [];
    answers.forEach((a, i) => {
      if (!a.ok) { errors.push(`${view.parts[i].hostLabel}: ${a.error.message}`); return; }
      for (const h of parseSummaryHosts(a.value)) {
        if (h.error) errors.push(`${h.label}: ${h.error}`);
        got.push(h);
      }
    });
    const merged = mergeProjects(got).find((p) => p.key === view.key) ?? null;
    return { view: merged, errors };
  }

  /** The user's press on a choice of the question a terminal shows, sent to that terminal's host. */
  async function answer(at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice): Promise<PromptAnswerResult> {
    const result = await answerPrompt(tryRequest, at, promptId, choice);
    // Taken away while the question stood there: the sentence takes the place of its buttons.
    if (result.barred) planAccess.answerRefused();
    return result;
  }

  return {
    get hosts(): ProjectSummaryHost[] { return hosts; },
    get projects(): ProjectView[] { return projects; },
    get error(): string | null { return error; },
    get loaded(): boolean { return loaded; },
    lastRead(hostKey: string): number | null { return readAt[hostKey] ?? null; },
    byKey(key: string): ProjectView | undefined { return projects.find((p) => p.key === key); },
    start,
    refresh,
    apply,
    detail,
    answer,
    /** Test reset. */
    reset() {
      hosts = [];
      readAt = {};
      projects = [];
      error = null;
      loaded = false;
    }
  };
}

export const projectSummaryStore = createProjectSummaryStore();

let panelKey = $state<string | null>(null);
let lastKey: string | null = null;

/** Whether the project detail panel is open, and on which project (the window's key). */
export const projectPanel = {
  get isOpen() { return panelKey !== null; },
  get key() { return panelKey; },
  open(key: string) { panelKey = key; lastKey = key; },
  close() { panelKey = null; },
  /** The project the panel showed last, while a host still has it. */
  get last() { return lastKey !== null && projectSummaryStore.byKey(lastKey) ? lastKey : null; },
  /** The next or previous project, in the Projects lists' order. False at the end of the list. */
  step(step: 1 | -1): boolean {
    const projects = projectSummaryStore.projects;
    const to = stepIndex(projects.findIndex((p) => p.key === panelKey), step, projects.length);
    if (to === null) return false;
    this.open(projects[to].key);
    return true;
  }
};

/** The project of the first terminal `on` picks, by the daemon's id of its process. */
export function projectWithTerminal(on: (daemonProcessId: string) => boolean): string | null {
  return projectSummaryStore.projects.find((p) => p.terminals.some((t) => on(t.processId)))?.key ?? null;
}
