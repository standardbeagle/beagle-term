/**
 * Links to a page on the computer itself (`http://localhost:5173/`). On a phone that address is the phone's own, where nothing
 * answers, so a tap never follows it: the link sheet says where the page is and offers to open it there. The window that holds the
 * link's terminal does that, as for a page the program itself opens (`process:open-url`).
 */
import { onComputerOnly } from '$lib/utils/link-actions';
import type { MobileTransport } from './transport';

export interface ComputerLink {
  url: string;
  /** The terminal it is from; null when that is not known. */
  processId: string | null;
  sessionManagerId: string | null;
}

/** What a tap was on, when it was a link to a page on the computer. The part of the page a terminal's links are in names it (`data-link-process`, `data-link-route`). */
export function computerLinkOf(target: EventTarget | null, origin: string = location.origin): ComputerLink | null {
  const a = target instanceof Element ? target.closest('a') : null;
  const url = a?.href;
  if (!a || !url || !onComputerOnly({ kind: 'url', url }) || new URL(url).origin === origin) return null;
  const from = a.closest<HTMLElement>('[data-link-process]')?.dataset;
  return { url, processId: from?.linkProcess || null, sessionManagerId: from?.linkRoute || null };
}

/** Null when the computer's window has it, else why not. */
export async function openOnComputer(transport: Pick<MobileTransport, 'request'>, link: ComputerLink): Promise<string | null> {
  const outcome = await transport.request('process:open-url', {
    url: link.url,
    processId: link.processId,
    ...(link.sessionManagerId ? { sessionManagerId: link.sessionManagerId } : {})
  });
  return outcome.ok ? null : `Not opened: ${outcome.error.message}`;
}
