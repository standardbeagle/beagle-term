/**
 * Links to a page on the computer itself (`http://localhost:5173/`). On a phone that address is the phone's own, where nothing
 * answers, so a tap never follows it: the link sheet says where the page is and offers to open it there. The window that holds the
 * link's terminal does that, as for a page the program itself opens (`process:open-url`).
 */
import { onComputerOnly } from '$lib/utils/link-actions';
import { isRemoteRoute } from './inbox-model';
import type { MobileTransport } from './transport';

export interface ComputerLink {
  url: string;
  /** The terminal it is from; null when that is not known. */
  processId: string | null;
  sessionManagerId: string | null;
}

/** Svelte context: shows the link sheet, for a link that is not in this document (a page's frame). */
export const ASK_COMPUTER_LINK = Symbol('ask-computer-link');
export type AskComputerLink = (link: ComputerLink) => void;

/** The route to the computer a card's terminal is on (`data-link-route`): the first of `ids` that names another one. */
export const linkRouteOf = (...ids: unknown[]): string | undefined => ids.find(isRemoteRoute);

/** What a tap was on, when it was a link to a page on the computer. The part of the page a terminal's links are in names it (`data-link-process`, `data-link-route`). */
export function computerLinkOf(target: EventTarget | null, origin: string = location.origin): ComputerLink | null {
  const a = target instanceof Element ? target.closest('a') : null;
  const url = a?.href;
  if (!a || !url || !onComputerOnly({ kind: 'url', url }) || new URL(url).origin === origin) return null;
  const from = a.closest<HTMLElement>('[data-link-process]')?.dataset;
  return { url, processId: from?.linkProcess || null, sessionManagerId: from?.linkRoute || null };
}

/** What the link sheet gets for links from `from`: having the computer open one, or why this phone may not. */
export function computerOffer(transport: Pick<MobileTransport, 'request'> | null, from: Omit<ComputerLink, 'url'>, scopes: readonly string[]):
  { oncomputer?: (url: string) => Promise<string | null>; computerWhy?: string } {
  if (!transport || !from.processId) return {};
  if (!scopes.includes('respond')) return { computerWhy: 'This phone may only look, so it cannot have the computer open it.' };
  return { oncomputer: (url) => openOnComputer(transport, { url, processId: from.processId, sessionManagerId: from.sessionManagerId }) };
}

/** Null when the computer's window has it, else why not. */
export async function openOnComputer(transport: Pick<MobileTransport, 'request'>, link: ComputerLink): Promise<string | null> {
  const outcome = await transport.request('process:open-url', {
    url: link.url,
    processId: link.processId,
    ...(link.sessionManagerId ? { sessionManagerId: link.sessionManagerId } : {})
  });
  if (outcome.ok) return null;
  // Sent, and no answer: the page may be open.
  if (outcome.error.code === 'timeout' || outcome.error.code === 'disconnected') return 'The computer did not answer. The page may have opened there.';
  return `Not opened: ${outcome.error.message}`;
}
