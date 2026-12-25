/**
 * Marks where a terminal is, for a moment: the visible answer to "Go to terminal", also when the user is in that terminal
 * already and nothing else changes. A frame drawn over the page, so no pane's clipping hides it and nothing moves.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';

export const FLASH_MS = 1400;
/** A desktop that comes back as a tab draws its panes a little later. */
const APPEARS_WITHIN_MS = 5000;

const SHOWING = '.desktop-content:not(.hidden)';

/** A pane of a desktop, and the one block of it that is meant when a console shows several terminals. */
export interface TerminalPane { desktopId: string; processId: string; executionId?: string }

/** What shows the terminal now: its block, else its pane, else (alone on its desktop) the desktop's whole area. */
function frameOf(where: string | TerminalPane): HTMLElement | null {
  const at = typeof where === 'string' ? desktopStore.locateDaemonProcessPane(where) : where;
  if (!at || at.desktopId !== desktopStore.activeDesktopId) return null;
  const desktop = document.querySelector<HTMLElement>(SHOWING);
  if (!desktop) return null;
  const block = at.executionId ? desktop.querySelector<HTMLElement>(`[data-execution-id="${CSS.escape(at.executionId)}"]`) : null;
  const pane = desktop.querySelector<HTMLElement>(`[data-testid="layout-pane"][data-process-id="${CSS.escape(at.processId)}"]`);
  return [block, pane, desktop].find((el) => !!el && el.getBoundingClientRect().height > 0) ?? null;
}

let stop: (() => void) | null = null;

/**
 * Flashes the terminal's frame once it is on screen: by its daemon process id, or by the pane that shows it. A later call
 * takes the place of one still showing.
 */
export function flashTerminal(where: string | TerminalPane): void {
  stop?.();
  const from = performance.now();
  let mark: HTMLElement | null = null;
  let frame = 0;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const end = () => {
    cancelAnimationFrame(frame);
    clearTimeout(timer);
    mark?.remove();
    if (stop === end) stop = null;
  };
  stop = end;
  const draw = () => {
    const target = frameOf(where);
    if (target) {
      if (!mark) {
        mark = document.createElement('div');
        mark.className = 'terminal-flash';
        mark.dataset.testid = 'terminal-flash';
        mark.dataset.processId = typeof where === 'string' ? where : where.processId;
        mark.setAttribute('aria-hidden', 'true');
        document.body.append(mark);
        timer = setTimeout(end, FLASH_MS);
      }
      // Followed while it shows: the terminal is still being scrolled into view. Never past the window's edge.
      const r = target.getBoundingClientRect();
      const [left, top] = [Math.max(r.left, 0), Math.max(r.top, 0)];
      Object.assign(mark.style, {
        left: `${left}px`, top: `${top}px`,
        width: `${Math.min(r.right, innerWidth) - left}px`, height: `${Math.min(r.bottom, innerHeight) - top}px`
      });
    } else if (!mark && performance.now() - from > APPEARS_WITHIN_MS) return end();
    frame = requestAnimationFrame(draw);
  };
  frame = requestAnimationFrame(draw);
}
