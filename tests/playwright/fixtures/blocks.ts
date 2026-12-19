import { expect, type Page } from '@playwright/test';

const ACTIVE = '.desktop-content:not(.hidden)';

export interface ColumnShape {
  /** The scroller of one column; every match is checked. */
  column: string;
  /** Its blocks, inside the column. */
  block: string;
  /** A block's header, inside the block; omitted, the block's own top edge is checked. */
  header?: string;
}

/** The desktop's output: the whole view, or each pane of a split. */
export const OUTPUT_COLUMNS: ColumnShape = {
  column: `${ACTIVE} .output-container:not(.split), ${ACTIVE} .pane:not(.glanced)`,
  block: '.exec-slot:not(.parked) > .execution-block',
  header: '[data-block-header]',
};

/** The dock's columns of cards. */
export const DOCK_COLUMNS: ColumnShape = {
  column: 'aside.dock-sidebar .dock-column',
  block: '[data-testid="dock-card"]',
};

/**
 * Every block of every column on screen can be got at: no two blocks of a column overlap, and each block's
 * header, scrolled to, is the topmost thing at its own centre. Puts the scroll positions back. Not for a
 * block the user made Fullscreen, which covers the others on purpose.
 */
export async function expectBlocksReachable(page: Page, shape: ColumnShape = OUTPUT_COLUMNS): Promise<void> {
  await expect.poll(() => blockProblems(page, shape), { timeout: 10_000, message: 'blocks overlap, or a header cannot be reached' }).toEqual([]);
}

/** What is wrong, in words; empty when nothing is. */
export function blockProblems(page: Page, shape: ColumnShape = OUTPUT_COLUMNS): Promise<string[]> {
  return page.evaluate(({ column, block, header }) => {
    const problems: string[] = [];
    for (const col of document.querySelectorAll<HTMLElement>(column)) {
      if (col.clientHeight === 0) continue;
      const blocks = Array.from(col.querySelectorAll<HTMLElement>(block)).filter((b) => b.getBoundingClientRect().height > 0);
      const nameOf = (b: HTMLElement) => (b.querySelector('.command, [data-testid="pty-name"], [data-testid="pane-name"]')?.textContent ?? b.textContent ?? '').trim().slice(0, 40);
      const boxes = blocks.map((b) => b.getBoundingClientRect());
      for (let i = 0; i < blocks.length; i++)
        for (let j = i + 1; j < blocks.length; j++) {
          const [a, b] = [boxes[i], boxes[j]];
          const w = Math.min(a.right, b.right) - Math.max(a.left, b.left);
          const h = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
          if (w > 1 && h > 1) problems.push(`"${nameOf(blocks[i])}" and "${nameOf(blocks[j])}" overlap by ${Math.round(w)}x${Math.round(h)}`);
        }
      // Only a scroller the user can scroll counts: scrollIntoView also moves one with overflow hidden.
      const scrollers: [HTMLElement, number][] = [];
      for (let n: HTMLElement | null = col; n; n = n.parentElement) if (n.scrollHeight > n.clientHeight) scrollers.push([n, n.scrollTop]);
      const restore = () => { for (const [n, top] of scrollers) if (n.scrollTop !== top) n.scrollTop = top; };
      const locked = scrollers.filter(([n]) => !/auto|scroll/.test(getComputedStyle(n).overflowY));
      for (const b of blocks) {
        const head = header ? b.querySelector<HTMLElement>(header) : b;
        if (!head) { problems.push(`"${nameOf(b)}" has no header`); continue; }
        head.scrollIntoView({ block: 'nearest' });
        for (const [n, top] of locked) if (n.scrollTop !== top) n.scrollTop = top;
        const r = head.getBoundingClientRect();
        const y = r.top + (header ? r.height / 2 : Math.min(10, r.height / 2));
        const top = document.elementFromPoint(r.left + r.width / 2, y);
        if (!top || !(head.contains(top) || top === head)) problems.push(`the header of "${nameOf(b)}" is not on top at its place`);
      }
      restore();
    }
    return problems;
  }, shape);
}
