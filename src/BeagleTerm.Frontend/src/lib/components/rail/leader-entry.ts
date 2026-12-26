/**
 * The Inbox's, the Backlog's and the project details' commands in the leader's tree (leader/tree.ts) and in Go to;
 * App.svelte collects this file. The backlog is part of the planning pages: its commands open Next days unless a page with
 * the backlog is there already. Each opens its view and asks it by name (stores/view-nav.ts): the views decide.
 */
import { tick } from 'svelte';
import { contributeLeaderGroup, type LeaderLeafSpec } from '$lib/leader/tree';
import { askNavView, type NavView } from '$lib/stores/view-nav';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { projectPanel, projectSummaryStore, projectWithTerminal } from '$lib/stores/project-summary.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { addWork } from '$lib/stores/add-work.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { inSidebar } from '$lib/utils/rail-keys';
import { registerSearchSource, type SearchHit } from '$lib/utils/search-sources';

interface NavItem extends Omit<LeaderLeafSpec, 'run'> {
  run: (fromSearch: boolean) => Promise<void>;
}
interface NavGroup {
  id: string;
  label: string;
  mnemonic: string;
  items: NavItem[];
}

/** Show a rail list and give it the command. Leaving it (Esc) goes back to where the keyboard was. */
async function inLens(view: NavView, command: string, fromSearch: boolean): Promise<void> {
  const from = document.activeElement as HTMLElement | null;
  const overlay = !!from?.closest('[role="dialog"]') || from === document.body;
  // Not over a place still remembered: from Go to, over a list, the return is where that list was entered from.
  if (!inSidebar(from) && !overlay) railStore.rememberReturn(from);
  projectPanel.close();
  if (railStore.filterOpen) railStore.closeFilter();
  railStore.showLens(view);
  await tick();
  const said = await askNavView(view, command, { fromSearch });
  if (said) railStore.notice(said);
}

function tell(text: string) {
  notificationStore.showToast(text, '', 'info');
}

/** The project of the terminal in front: its own process, or a program running in one of its blocks. */
function projectInFront(): string | null {
  const front = desktopStore.activeForegroundProcess;
  if (!front) return null;
  return projectWithTerminal((id) => id === front.daemonProcessId)
    ?? projectWithTerminal((id) => desktopStore.locateDaemonProcessPane(id)?.processId === front.id);
}

/** Show the page of a project: `step` from the one shown, or the active terminal's. */
async function inProject(step: -1 | 0 | 1, command: string | null, fromSearch: boolean): Promise<void> {
  const shown = planView.page === 'project';
  // While the page is open its list is polled; otherwise ask when it does not know this terminal yet.
  if (!shown && !projectInFront()) await projectSummaryStore.refresh();
  const { projects } = projectSummaryStore;
  if (projects.length === 0 && (!shown || step !== 0)) {
    tell(projectSummaryStore.error ? 'The hosts could not say which projects they have' : 'No project has anything running now');
    return;
  }
  projectPanel.close();
  // The first press opens the project the user is on; the ones after it step.
  let ask = command;
  if (shown) ask ??= step === 0 ? null : step === 1 ? 'nextProject' : 'prevProject';
  else {
    const front = projectInFront();
    if (!front) tell('No project is known for this terminal: showing another one');
    const last = planView.lastProjectKey;
    planView.open('project', { projectKey: front ?? (last && projectSummaryStore.byKey(last) ? last : projects[0].key) });
  }
  if (!ask) return;
  await tick();
  const said = await askNavView('project', ask, { fromSearch });
  if (said) tell(said);
}

const inbox = (command: string) => (s: boolean) => inLens('inbox', command, s);

/** Ask the planning page that is open for one of the backlog's commands; Next days where none with the backlog is. */
async function inBacklog(command: string, fromSearch: boolean): Promise<void> {
  projectPanel.close();
  if (planView.page !== 'days' && planView.page !== 'project') planView.open('days');
  await tick();
  const said = await askNavView('backlog', command, { fromSearch });
  if (said) tell(said);
}
const backlog = (command: string) => (s: boolean) => inBacklog(command, s);

// The seeds are low on purpose: each group weighs less than any built-in one, so these take the keys left over and no
// command already in someone's fingers moves (leader-entry.test.ts). Use raises them like any other.
export const NAV_GROUPS: readonly NavGroup[] = [
  {
    id: 'inbox', label: 'inbox', mnemonic: 'in',
    items: [
      { id: 'inbox:open', label: 'Open the inbox', detail: 'Arrows move, Enter opens, Esc goes back', mnemonic: 'oi', seed: 3, run: inbox('open') },
      { id: 'inbox:next', label: 'Next item', mnemonic: 'n', seed: 3, run: inbox('next') },
      { id: 'inbox:prev', label: 'Previous item', mnemonic: 'p', seed: 1, run: inbox('prev') },
      { id: 'inbox:next-needing', label: 'Next that needs an answer', detail: 'Selects it, without opening it', mnemonic: 'wq', seed: 2.5, run: inbox('nextNeeding') },
      { id: 'inbox:answer', label: 'Answer the selected item', detail: 'Its own button: answer, review, reconnect, retry', mnemonic: 'a', seed: 2.5, run: inbox('act') },
      { id: 'inbox:terminal', label: "Go to the item's terminal", mnemonic: 'tg', seed: 1.5, run: inbox('terminal') },
      { id: 'inbox:dismiss', label: 'Dismiss the selected item', mnemonic: 'dx', seed: 0.5, run: inbox('dismiss') },
    ],
  },
  {
    id: 'backlog', label: 'backlog', mnemonic: 'b',
    items: [
      { id: 'backlog:open', label: 'Open the backlog', detail: 'Next days: arrows move, Enter shows the item, Esc goes back', mnemonic: 'ob', seed: 4, run: backlog('open') },
      { id: 'backlog:next', label: 'Next item', mnemonic: 'n', seed: 3, run: backlog('next') },
      { id: 'backlog:prev', label: 'Previous item', mnemonic: 'p', seed: 1.5, run: backlog('prev') },
      { id: 'backlog:terminal', label: "Go to the item's terminal", mnemonic: 'tg', seed: 2, run: backlog('terminal') },
      { id: 'backlog:up', label: 'Move the item up', mnemonic: 'uk', seed: 1, run: backlog('up') },
      { id: 'backlog:down', label: 'Move the item down', mnemonic: 'dj', seed: 1, run: backlog('down') },
      { id: 'backlog:retry', label: 'Retry the item', mnemonic: 'r', seed: 0.8, run: backlog('retry') },
      { id: 'backlog:add', label: 'Add work', mnemonic: 'a', seed: 1, run: async () => addWork.open() },
      { id: 'backlog:pause-project', label: "Pause or resume the item's project", mnemonic: 's', seed: 0.7, run: backlog('pauseProject') },
      { id: 'backlog:pause-host', label: 'Pause or resume the whole backlog', detail: "On the selected item's host", mnemonic: 'hz', seed: 0.5, run: backlog('pauseHost') },
      { id: 'backlog:remove', label: 'Remove the item', detail: 'Asks first', mnemonic: 'x', seed: 0.3, run: backlog('remove') },
    ],
  },
  {
    id: 'project', label: 'projects', mnemonic: 'jo',
    items: [
      { id: 'project:open', label: 'Open project details', detail: "The active terminal's project", mnemonic: 'od', seed: 4, run: (s) => inProject(0, null, s) },
      { id: 'project:next', label: 'Next project', mnemonic: 'n', seed: 3, run: (s) => inProject(1, null, s) },
      { id: 'project:prev', label: 'Previous project', mnemonic: 'p', seed: 1.2, run: (s) => inProject(-1, null, s) },
      { id: 'project:next-section', label: 'Next section of the details', mnemonic: 's', seed: 2, run: (s) => inProject(0, 'nextSection', s) },
      { id: 'project:prev-section', label: 'Previous section of the details', mnemonic: 'ab', seed: 0.8, run: (s) => inProject(0, 'prevSection', s) },
      { id: 'project:terminal', label: "Go to the project's terminal", detail: 'The one selected in the details, else the first', mnemonic: 'tg', seed: 2, run: (s) => inProject(0, 'terminal', s) },
      { id: 'project:list', label: 'Open the list of projects', mnemonic: 'l', seed: 1.2, run: (s) => inLens('projects', 'open', s) },
    ],
  },
];

for (const g of NAV_GROUPS) {
  contributeLeaderGroup({ ...g, items: g.items.map((i) => ({ ...i, run: () => void i.run(false) })) });
}

/** The same commands in Go to. Every word typed has to be in the command's name or its group's. */
export function navCommandHits(query: string): SearchHit[] {
  const words = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  if (!words.length) return [];
  return NAV_GROUPS.flatMap((g) => g.items.flatMap((i) => {
    const name = `${g.label}: ${i.label}`;
    if (!words.every((w) => name.toLowerCase().includes(w))) return [];
    return [{ key: i.id, title: name, subtitle: i.detail, badge: 'command', score: i.label.toLowerCase().startsWith(words[0]) ? 0.85 : 0.75,
      activate: { to: 'call' as const, run: () => void i.run(true) } }];
  }));
}

registerSearchSource({
  id: 'view-nav', label: 'Inbox, backlog and projects', owner: 'builtin', minQueryLength: 2, maxHits: 11,
  search: async ({ query }) => navCommandHits(query)
});
