/** The planning pages in the BeagleTerm window. Imported by what shows them there. */
import UiActionButtons from '$lib/components/UiActionButtons.svelte';
import UntakenAnswers from '$lib/components/plan/UntakenAnswers.svelte';
import { leavePlan } from './plan-leave';
import { openAttention, openPlanQuestion, openTerminalOf, openWebPage } from './plan-open';
import { planShell } from './plan-shell';
import { openTalk } from './project-talk-open';
import { pressShowTerminal } from './show-terminal';
import { notices } from './posts.svelte';
import { actionRoute } from './ui-actions-wiring';
import { unplacedStore } from './unplaced.svelte';
import { promptCache } from './prompt-cache-window.svelte';
import { whereOpens } from './where-opens';

planShell.bind({
  openTerminal: (processId) => openTerminalOf(processId),
  openWebPage: (url) => openWebPage(url),
  openAttention: (item) => openAttention(item),
  openPlanQuestion,
  pressShowTerminal: (processId, show) => pressShowTerminal(processId, show),
  leave: () => void leavePlan(),
  watchTerminals: () => unplacedStore.start(),
  actionRoute: (hostKey) => actionRoute(hostKey) ?? undefined,
  Actions: UiActionButtons,
  UntakenAnswers,
  whereOpens,
  promptCache: promptCache.of,
  sharedNotices: notices,
  openNotices: (projectKey) => notices.openPanel(projectKey),
  openTalk
});
