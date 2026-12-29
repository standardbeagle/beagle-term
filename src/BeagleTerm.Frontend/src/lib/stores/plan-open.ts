/**
 * The ways out of a planning page into the work: the question an item asks, the terminal a piece runs in, a page on the web.
 * What is opened stands on the desktop, which is hidden while a planning page is open, so the page closes first, and only once
 * it is known that there is something to show. Each answers null when it worked, else what to tell the user.
 */
import { tick } from 'svelte';
import { attentionAct, type AttentionAct } from '$lib/utils/plan-overview';
import type { PlanAttentionItem } from '$lib/utils/project-plan';
import { openPostInColumn } from '$lib/utils/post-open';
import { openPage } from './browser-open';
import { desktopStore } from './desktop.svelte';
import { openPlanItem } from './plan-item-open';
import { NO_ROUND } from './plan-shell';
import { planView } from './plan-view.svelte';
import { planRoundOf } from './post-model';
import { posts, type Post } from './posts.svelte';
import { questionsStore } from './questions.svelte';
import { pressShowTerminal, showTerminal } from './show-terminal';

/** Leaves the page for the desktop; the keyboard goes to what is opened there. */
async function toDesktop(): Promise<void> {
  planView.close();
  await tick();
}

function postOf(i: PlanAttentionItem): Post | undefined {
  const all: Post[] = [...posts.all, ...posts.closed].filter((p) => p.hostKey === i.hostKey);
  return all.find((p) => (i.noticeId !== null && p.id === i.noticeId)
    || (i.surfaceId !== null && p.surface?.id === i.surfaceId && (i.owner === null || p.from.processId === i.owner.processId)));
}

export async function openTerminalOf(processId: string): Promise<string | null> {
  const refused = await pressShowTerminal(processId, () => showTerminal(processId));
  if (refused) return refused;
  await toDesktop();
  // It could not take the keyboard while the desktop was hidden.
  if (desktopStore.locateDaemonProcessPane(processId)) showTerminal(processId);
  return null;
}

/** A web page the user asked for by name goes to their own browser, where they are signed in, and the planning page stays. */
export const openWebPage = (url: string): Promise<string | null> => openPage({ url, target: 'system' });

/** Any wait, from outside the planning pages too: a plan's question of an older daemon in its item, the rest as `openAttention`. */
export async function openWait(i: PlanAttentionItem): Promise<string | null> {
  return attentionAct(i).act === 'item' ? openPlanItem(i) : openAttention(i);
}

export async function openAttention(i: PlanAttentionItem): Promise<string | null> {
  const act: AttentionAct = attentionAct(i).act;
  if (act === 'page') return openWebPage(i.url!);
  if (act === 'terminal') return openTerminalOf(i.owner!.processId);
  if (act === 'held') {
    questionsStore().show(i.heldKey);
    return null;
  }
  const post = postOf(i);
  if (!post) return i.owner ? openTerminalOf(i.owner.processId) : 'This window does not have it any more. It may have been answered already.';
  return openPost(post);
}

export async function openPlanQuestion(hostKey: string, itemId: string): Promise<string | null> {
  const round = planRoundOf(posts.all, hostKey, itemId);
  return round ? openPost(round) : NO_ROUND;
}

async function openPost(post: Post): Promise<string | null> {
  if (!desktopStore.activeDesktopId) return 'There is no open desktop to show it on. Open a new tab, then press again.';
  await toDesktop();
  openPostInColumn(post);
  return null;
}
