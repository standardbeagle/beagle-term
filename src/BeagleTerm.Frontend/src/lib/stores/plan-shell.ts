/**
 * What the planning pages need of where they are shown: the BeagleTerm window (plan-shell-window.ts) or the phone
 * (mobile/phone-plan.svelte.ts). The pages are the same in both and import neither, so a phone never loads the window's desktop.
 */
import type { Component } from 'svelte';
import type { PlanAttentionItem } from '$lib/utils/project-plan';
import type { SharedNoticeRead } from '$lib/utils/project-summary';
import type { TalkLaunch } from '$lib/utils/project-talk';
import type { PromptCacheRecord } from './prompt-cache.svelte';
import type { ActionPlace } from './ui-actions.svelte';

export interface PlanShell {
  /** These four answer null when it worked, else what to tell the user. */
  openTerminal(processId: string): Promise<string | null>;
  openWebPage(url: string): Promise<string | null>;
  openAttention(item: PlanAttentionItem): Promise<string | null>;
  /** Opens the round that asks what a backlog item's plan asks, where every other question is answered. */
  openPlanQuestion(hostKey: string, itemId: string): Promise<string | null>;
  /** Looks the terminal up first where it has to, then `show`. Null when shown, else why not. Without it, `show` alone. */
  pressShowTerminal?(processId: string, show: () => boolean): Promise<string | null>;
  /** X and Escape. */
  leave(): void;
  /** While a page is open that opens terminals which stand on no desktop; returns the stop. */
  watchTerminals?(): () => void;
  /** Actions of a place (docs/features/ui-actions.md): the route to its host, and what draws the buttons. */
  actionRoute?(hostKey: string): string | undefined;
  Actions?: Component<{ place: ActionPlace; label?: string }>;
  /** A project's answers nobody has taken yet, by the window's key. */
  UntakenAnswers?: Component<{ windowKey: string; now: number; manyHosts?: boolean }>;
  /** Where a terminal is, or would open, as a sentence. Null when it is in front already, or not known. */
  whereOpens?(processId: string): string | null;
  /** Reactive: what answering a paused agent costs, when its host says that it does. */
  promptCache?(processId: string): PromptCacheRecord | undefined;
  /** The notices as they are read here, live. Without it the summary's own count is all there is. */
  sharedNotices?: SharedNoticeRead;
  /** Shows a project's notices, by the window's key. */
  openNotices?(projectKey: string): void;
  /** Opens a talk about a project on its host. Null when it is opening, else why not. */
  openTalk?(hostKey: string, launch: TalkLaunch): Promise<string | null>;
}

/** No round for a question that its item says it asks. */
export const NO_ROUND = 'Its question has not come through. If this stays so, update BeagleTerm on its computer.';
const NOWHERE = 'It cannot be opened from here.';
let bound: PlanShell | null = null;

export const planShell = {
  bind(shell: PlanShell): void { bound = shell; },
  openTerminal: (processId: string): Promise<string | null> => bound?.openTerminal(processId) ?? Promise.resolve(NOWHERE),
  openWebPage: (url: string): Promise<string | null> => bound?.openWebPage(url) ?? Promise.resolve(NOWHERE),
  openAttention: (item: PlanAttentionItem): Promise<string | null> => bound?.openAttention(item) ?? Promise.resolve(NOWHERE),
  openPlanQuestion: (hostKey: string, itemId: string): Promise<string | null> => bound?.openPlanQuestion(hostKey, itemId) ?? Promise.resolve(NOWHERE),
  pressShowTerminal: (processId: string, show: () => boolean): Promise<string | null> =>
    bound?.pressShowTerminal?.(processId, show) ?? Promise.resolve(show() ? null : NOWHERE),
  leave: (): void => bound?.leave(),
  watchTerminals: (): (() => void) => bound?.watchTerminals?.() ?? (() => {}),
  actionRoute: (hostKey: string): string | undefined => bound?.actionRoute?.(hostKey),
  get Actions() { return bound?.Actions; },
  get UntakenAnswers() { return bound?.UntakenAnswers; },
  whereOpens: (processId: string): string | null => bound?.whereOpens?.(processId) ?? null,
  promptCache: (processId: string): PromptCacheRecord | undefined => bound?.promptCache?.(processId),
  get sharedNotices() { return bound?.sharedNotices; },
  get openNotices() { return bound?.openNotices; },
  get openTalk() { return bound?.openTalk; }
};
