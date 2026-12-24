/**
 * What the planning pages need of where they are shown: the BeagleTerm window (plan-shell-window.ts) or the phone
 * (mobile/phone-plan.svelte.ts). The pages are the same in both and import neither, so a phone never loads the window's desktop.
 */
import type { Component } from 'svelte';
import type { PlanAttentionItem } from '$lib/utils/project-plan';
import type { ActionPlace } from './ui-actions.svelte';

export interface PlanShell {
  /** These three answer null when it worked, else what to tell the user. */
  openTerminal(processId: string): Promise<string | null>;
  openWebPage(url: string): Promise<string | null>;
  openAttention(item: PlanAttentionItem): Promise<string | null>;
  /** Looks the terminal up first where it has to, then `show`. Null when shown, else why not. Without it, `show` alone. */
  pressShowTerminal?(processId: string, show: () => boolean): Promise<string | null>;
  /** X and Escape. */
  leave(): void;
  /** While a page is open that opens terminals which stand on no desktop; returns the stop. */
  watchTerminals?(): () => void;
  /** Actions of a place (docs/features/ui-actions.md): the route to its host, and what draws the buttons. */
  actionRoute?(hostKey: string): string | undefined;
  Actions?: Component<{ place: ActionPlace; label?: string }>;
  /** The project panel from before the planning pages. */
  earlierPanel?: { open(projectKey: string): void; readonly isOpen: boolean };
}

const NOWHERE = 'It cannot be opened from here.';
let bound: PlanShell | null = null;

export const planShell = {
  bind(shell: PlanShell): void { bound = shell; },
  openTerminal: (processId: string): Promise<string | null> => bound?.openTerminal(processId) ?? Promise.resolve(NOWHERE),
  openWebPage: (url: string): Promise<string | null> => bound?.openWebPage(url) ?? Promise.resolve(NOWHERE),
  openAttention: (item: PlanAttentionItem): Promise<string | null> => bound?.openAttention(item) ?? Promise.resolve(NOWHERE),
  pressShowTerminal: (processId: string, show: () => boolean): Promise<string | null> =>
    bound?.pressShowTerminal?.(processId, show) ?? Promise.resolve(show() ? null : NOWHERE),
  leave: (): void => bound?.leave(),
  watchTerminals: (): (() => void) => bound?.watchTerminals?.() ?? (() => {}),
  actionRoute: (hostKey: string): string | undefined => bound?.actionRoute?.(hostKey),
  get Actions() { return bound?.Actions; },
  get earlierPanel() { return bound?.earlierPanel; }
};
