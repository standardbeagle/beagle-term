/**
 * The terminal or chat a post or a surface leads to: the one it says it is about, else the one that posted it. What "Go to
 * terminal" brings forward. Kept apart from post-open.ts, which every terminal's strip loads, because it reads the desktop store.
 */
import type { Post } from '$lib/stores/posts.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { railSources } from '$lib/stores/rail-sources';
import { windowOverlayManager } from '$lib/stores/overlay-manager.svelte';
import { canShowTerminal, pressShowTerminal, showTerminal } from '$lib/stores/show-terminal';
import { flashTerminal } from './flash-terminal';
import { openNode } from './rail-open';

/** `name`: what its poster was told it is called. Null for the poster's own, which the card names already. */
export interface LedTo { processId: string; name: string | null }

/** Where a post leads: undefined when nothing it names is a terminal (the daemon's own posts). */
export function terminalOf(p: Pick<Post, 'from' | 'terminal'>): LedTo | undefined {
  if (p.terminal) return p.terminal;
  return p.from.processId ? { processId: p.from.processId, name: null } : undefined;
}

/** What an `/acp` agent posts as: this and its chat's session id (`AgentChatCallers.Prefix`). */
const ACP_CALLER = 'acp-';

/** An `/acp` chat's id, which names no terminal, wherever the chat is. */
export const isChatCaller = (processId: string): boolean => processId.startsWith(ACP_CALLER);

/** The chat with this id on a desktop of this window: an `/acp` chat by what its agent posts as, a `/claude` one by its process. */
function chatShown(processId: string) {
  for (const [desktopId, slots] of railSources.allSlots()) {
    if (!desktopStore.desktops.some((d) => d.id === desktopId)) continue;
    const slot = slots.find(({ kind, session: { sessionId } }) =>
      !!sessionId && (kind === 'acp' ? ACP_CALLER + sessionId : sessionId) === processId);
    if (slot) return { desktopId, slot };
  }
  return undefined;
}

/** Whether it leads to a chat that a desktop of this window shows. */
export const leadsToChat = (t: LedTo): boolean => !!chatShown(t.processId);

/** A terminal it names is always offered: pressing says where it went. The poster's own only while it can be shown. */
export const offersTerminal = (t: LedTo | undefined): t is LedTo =>
  !!t && (t.name !== null || leadsToChat(t) || canShowTerminal(t.processId));

/** The words of the way there: the terminal's name as it is now, when it is another than the poster's. */
export const goLabel = (t: LedTo): string =>
  t.name === null ? (leadsToChat(t) ? 'Show chat' : 'Show terminal') : `Go to ${processActivity.nameOf(t.processId)?.name ?? t.name}`;

/**
 * Goes to a terminal, wherever it is: its desktop comes forward (back as a tab, when it was detached), it has the keyboard, and
 * its frame flashes, so a press while the user is there already is answered too. A chat comes forward with its composer focused. Null, or why it could not, in the user's words.
 */
export async function goToTerminal(t: LedTo): Promise<string | null> {
  const chat = chatShown(t.processId);
  if (chat) {
    const { slot, desktopId } = chat;
    openNode({ to: 'chat', desktopId, ownerProcessId: slot.ownerProcessId, provider: slot.kind, slotId: slot.id }, windowOverlayManager());
    return null;
  }
  const why = await pressShowTerminal(t.processId, () => showTerminal(t.processId), t.name === null ? undefined : `“${t.name}”`);
  if (why) return why;
  // Also while its desktop is still coming back as a tab: a planning page would hide it.
  planView.close();
  const pane = desktopStore.locateDaemonProcessPane(t.processId);
  if (pane) {
    // On a post's own way to its terminal: another question of that terminal does not come up over it.
    openNode({ to: 'process', desktopId: pane.desktopId, processId: pane.processId, executionId: pane.executionId }, undefined, { ask: false });
  }
  flashTerminal(t.processId);
  return null;
}
