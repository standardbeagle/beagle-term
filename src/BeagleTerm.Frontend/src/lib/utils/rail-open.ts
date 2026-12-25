/**
 * Opening what a rail row names (spec v11 §5.1 Rule 3): one place for the tree and the filter's
 * results, so a child opened from either does the same thing. Where focus goes afterwards (the
 * work, or back to the row) is the caller's, because only it knows which row it was.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { attentionStore } from '$lib/stores/attention.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import type { ActivateRef, AgentProvider } from './rail-nodes';
import { requestRevealLatest } from './reveal-latest';

/** The part of the overlay manager that selects a chat; absent where no app is mounted (tests). */
export interface ChatSelector {
  getOrCreateOverlay(desktopId: string): { selectChat(provider: AgentProvider, slotId: string): void };
}

/** Makes a desktop the open one, in sight also from a planning page, and puts down its attention signal. */
export function openDesktop(desktopId: string): void {
  planView.close();
  desktopStore.setActiveDesktop(desktopId);
  attentionStore.clearDesktop(desktopId);
}

/** A process whose panel is a CLI's scrolling output: a shell, or a terminal tile. */
function isCli(desktopId: string, processId: string): boolean {
  const type = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId)?.type;
  return type === 'powershell' || type === 'pty';
}

/**
 * Opens a child: its desktop, then the process that owns it brought to the foreground, then — for
 * a chat — the chat selected. An owner that is no longer on the desktop is not brought forward.
 */
export function openNode(a: ActivateRef, chats?: ChatSelector): void {
  openDesktop(a.desktopId);
  const owns = (processId: string | null) =>
    !!processId && !!desktopStore.desktops.find((d) => d.id === a.desktopId)?.processes.some((p) => p.id === processId);
  if (a.to === 'process') {
    if (!owns(a.processId)) return;
    desktopStore.foregroundProcess(a.desktopId, a.processId);
    // A CLI (a shell's console, or a terminal tile) opens at its latest output, not wherever it
    // was last scrolled — once, after the panel is laid out (reveal-latest.ts).
    if (isCli(a.desktopId, a.processId)) requestRevealLatest(a.desktopId, a.processId, a.executionId);
  } else if (a.to === 'task') {
    if (owns(a.ownerProcessId)) desktopStore.foregroundProcess(a.desktopId, a.ownerProcessId);
  } else {
    if (owns(a.ownerProcessId)) desktopStore.foregroundProcess(a.desktopId, a.ownerProcessId!);
    // Selecting a chat asks it to take focus; open-and-stay takes it straight back.
    chats?.getOrCreateOverlay(a.desktopId).selectChat(a.provider, a.slotId);
  }
}
