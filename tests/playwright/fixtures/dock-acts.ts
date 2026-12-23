import { expect, type Locator, type Page } from '@playwright/test';
import { DOCK_COLUMNS, expectBlocksReachable } from './blocks';
import { persistedLayout } from './layout-signals';

/**
 * One way to do something to the dock and check ALL of it: `DockBench.act`.
 *
 * The dock's shortcuts shipped broken past tests that looked only at the process they acted on. Every act
 * here compares the whole picture, before and after, in the window AND in the daemon's record:
 *   - exactly the named processes changed place, on every desktop, and no other did;
 *   - which process is in front, the same in both;
 *   - where the keyboard is, proved by typing there and, in a terminal, by the program answering with its pid;
 *   - every terminal is the same process it was, still running, with its screen intact;
 *   - no block covers another, and every block and card can be scrolled to (fixtures/blocks.ts).
 *
 * The page needs the backend socket seam (fixtures/layout-signals.ts `installBackendSocketSeam`).
 */

export type Place = 'drawer' | 'pane';

interface PlacedDesktop {
  front: string | null;
  /** processId -> where it sits. */
  places: Record<string, Place>;
}
type Picture = Record<string, PlacedDesktop>;

/** A shell running in a terminal, known by its pid and by a line it printed. */
export interface Term {
  /** The line only this terminal's screen holds: it is how the terminal is found, wherever it is drawn. */
  mark: string;
  pid: number;
  /** The daemon's id for it. */
  daemonId: string;
}

/** Where the keyboard is expected: a terminal, a shell's command box, a chat's composer, a dock card or a rail row. */
export type Keyboard = { term: Term } | { prompt: true } | { chat: true } | { card: string } | { row: string };

export interface Expected {
  /** What changes place; everything else must not. `gone`: no longer a process (back in its shell's transcript). */
  moved?: Record<string, Place | 'gone'>;
  /** A process that did not exist before (a terminal block becomes one when it is docked): its place. */
  added?: Place;
  /** In front on the active desktop afterwards. Absent: the same one as before. */
  front?: string;
  /** Docked, in a column the user closed: no card is drawn, and the status bar counts it. Absent: every card is drawn. */
  closed?: string[];
  keyboard: Keyboard;
}

/**
 * Docks a terminal from its own header, as a user does: the Dock button, or in a tile too narrow for it (TileHeader.svelte:
 * under 440 px its buttons are in ⋯) the same act in the header's ⋯ menu.
 */
export async function dockFromHeader(tile: Locator): Promise<void> {
  await expect(tile.getByTestId('pane-more')).toBeVisible();
  const button = tile.getByTestId('pane-dock');
  if (await button.isVisible()) return button.click();
  await tile.getByTestId('pane-more').click();
  await tile.page().getByTestId('pane-menu-dock').click();
}

const stores = '/src/lib/stores';

async function windowPicture(page: Page): Promise<Picture> {
  return page.evaluate(async (base) => {
    const { desktopStore } = await import(`${base}/desktop.svelte.ts` as string);
    const { dockStore } = await import(`${base}/dock.svelte.ts` as string);
    return Object.fromEntries(desktopStore.desktops.map((d: { id: string; foregroundProcessId: string | null; processes: { id: string }[] }) => [d.id, {
      front: d.foregroundProcessId,
      places: Object.fromEntries(d.processes.map((p) => [p.id, dockStore.isDocked(d.id, p.id) ? 'drawer' : 'pane']))
    }]));
  }, stores);
}

async function daemonPicture(page: Page): Promise<Picture> {
  const desktops = await persistedLayout(page);
  return Object.fromEntries(desktops.filter((d) => !d.detachedAt).map((d) => [d.id, {
    front: d.foregroundProcessId ?? null,
    places: Object.fromEntries(d.processes.map((p) => [p.id, p.placement?.kind === 'drawer' ? 'drawer' : 'pane']))
  }]));
}

/** The text of every terminal on the page, drawn or parked, with the element that holds the keyboard marked. */
async function screens(page: Page): Promise<Array<{ text: string; focused: boolean }>> {
  return page.evaluate(() => [...document.querySelectorAll('.xterm')].flatMap((el) => {
    const t = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string; isWrapped: boolean } | undefined } } } }).__beagleXterm;
    if (!t) return [];
    let text = '';
    for (let i = 0; i < t.buffer.active.length; i++) {
      const line = t.buffer.active.getLine(i);
      // A long line wrapped by a narrow pane is still one line.
      if (line) text += (line.isWrapped || i === 0 ? '' : '\n') + line.translateToString(true);
    }
    return [{ text: text.trimEnd(), focused: el.contains(document.activeElement) }];
  }));
}

/** The daemon's own screen of a terminal, whether or not the window draws it. */
async function daemonScreen(page: Page, daemonId: string): Promise<string> {
  return page.evaluate(async ([base, id]) => {
    const { desktopStore } = await import(`${base}/desktop.svelte.ts` as string);
    const { processStore } = await import(`${base}/process.svelte.ts` as string);
    const { tryRequest } = await import(`${base}/rpc.ts` as string);
    const row = desktopStore.desktops.flatMap((d: { processes: { daemonProcessId?: string; sessionManagerId?: string }[] }) => d.processes)
      .find((p: { daemonProcessId?: string }) => p.daemonProcessId === id);
    const reply = await tryRequest('process:preview', { processIds: [id], sessionManagerId: row?.sessionManagerId ?? processStore.getProcess(id)?.sessionManagerId });
    return reply.ok ? (reply.value.result?.previews?.[id]?.lines ?? []).join('\n') : `no answer: ${reply.error.message}`;
  }, [stores, daemonId]);
}

/** What has the keyboard, in the words of {@link Keyboard}. */
async function focusedAt(page: Page, terms: readonly Term[]): Promise<string> {
  const where = await page.evaluate(() => {
    const el = document.activeElement as HTMLElement | null;
    if (!el || el === document.body) return 'nothing';
    if (el.closest('.xterm')) return 'terminal';
    if (el.matches('.command-input textarea')) return el.closest('.desktop-content.hidden') ? 'a hidden prompt' : 'prompt';
    if (el.closest('.chat-slot') && el.matches('.input-area textarea')) return 'chat';
    const card = el.closest<HTMLElement>('.dock-card');
    if (card) return `card ${card.dataset.processId}`;
    if (el.dataset.testid === 'process-row') return `row ${el.dataset.processId}`;
    return `${el.tagName.toLowerCase()}.${el.className}`.slice(0, 120);
  });
  if (where !== 'terminal') return where;
  const text = (await screens(page)).find((s) => s.focused)?.text ?? '';
  return terms.find((t) => text.includes(t.mark))?.mark ?? `an unknown terminal: ${text.slice(-120)}`;
}

let typed = 0;

export class DockBench {
  readonly terms: Term[] = [];

  constructor(readonly page: Page, private readonly opts: {
    /** Is the pid alive on this machine? Absent for a terminal on another host (its answer still proves it). */
    alive?: (pid: number) => boolean;
  } = {}) {}

  active(): Promise<string> {
    return this.page.evaluate(async (base) => (await import(`${base}/desktop.svelte.ts` as string)).desktopStore.activeDesktopId, stores);
  }

  card(id: string): Locator { return this.page.locator(`aside.dock-sidebar [data-testid="dock-card"][data-process-id="${id}"]`); }

  /** Takes the bash in front, which has the keyboard, into the bench: from here on it must live and keep its screen. */
  async watchFocusedTerminal(): Promise<Term> {
    const mark = `bench-${++typed}-${Math.random().toString(36).slice(2, 8)}`;
    await expect.poll(() => focusedAt(this.page, []), { message: 'a terminal has the keyboard', timeout: 20_000 }).toMatch(/^an unknown terminal/);
    // The prompt first: what is typed before bash reads its terminal is echoed twice.
    await expect.poll(async () => (await screens(this.page)).find((s) => s.focused)?.text ?? '', { timeout: 20_000 }).toMatch(/[$#]$/);
    await this.page.keyboard.type(`echo ${mark}=$$`);
    await this.page.keyboard.press('Enter');
    const answer = new RegExp(`${mark}=(\\d+)`);
    let pid = 0;
    await expect.poll(async () => {
      pid = Number((await screens(this.page)).map((s) => answer.exec(s.text)?.[1]).find(Boolean) ?? 0);
      return pid;
    }, { message: `${mark} answered with its pid`, timeout: 15_000 }).toBeGreaterThan(0);
    // The spawn is answered by now: the program has.
    const daemonId = await this.page.evaluate(async (base) => {
      const { desktopStore } = await import(`${base}/desktop.svelte.ts` as string);
      return desktopStore.getLiveInlinePtySession(document.activeElement?.closest('.execution-block')?.getAttribute('data-execution-id')) as string | undefined;
    }, stores);
    expect(daemonId, 'the terminal\'s daemon process').toBeTruthy();
    const term = { mark: `${mark}=${pid}`, pid, daemonId: daemonId! };
    this.terms.push(term);
    return term;
  }

  /** A terminal of its own on the active desktop, in front, running bash. Returns its process id. */
  async addTile(): Promise<{ id: string; term: Term }> {
    const id = await this.page.evaluate(async (base) => {
      const { desktopStore } = await import(`${base}/desktop.svelte.ts` as string);
      const { centerFocus } = await import(`${base}/center-focus.svelte.ts` as string);
      const desktop = desktopStore.activeDesktopId;
      const made = desktopStore.createPtyProcess(desktop, 'bash', ['--norc', '--noprofile']);
      centerFocus.request(desktop);
      return made as string;
    }, stores);
    await expect.poll(async () => (await windowPicture(this.page))[await this.active()].front, { timeout: 30_000 }).toBe(id);
    return { id, term: await this.watchFocusedTerminal() };
  }

  /** Types where the keyboard is and proves it arrived there: a terminal's program answers with its pid. */
  async expectKeyboard(at: Keyboard, why: string): Promise<void> {
    const { page } = this;
    const want = 'term' in at ? at.term.mark : 'prompt' in at ? 'prompt' : 'chat' in at ? 'chat' : 'card' in at ? `card ${at.card}` : `row ${at.row}`;
    await expect.poll(() => focusedAt(page, this.terms), { message: `${why}: where the keyboard is`, timeout: 10_000 }).toBe(want);
    if ('card' in at || 'row' in at) return; // nothing to type into: its keys are the next act
    const word = `k${++typed}x`;
    if ('term' in at) {
      await page.keyboard.type(`echo ${word}=$$`);
      await page.keyboard.press('Enter');
      await expect.poll(async () => (await screens(page)).filter((s) => s.text.includes(`${word}=${at.term.pid}`)).map((s) => s.text.includes(at.term.mark)),
        { message: `${why}: the same program answers what is typed, in its one terminal`, timeout: 10_000 }).toEqual([true]);
      return;
    }
    await page.keyboard.type(word);
    const box = 'prompt' in at
      ? page.locator('.desktop-content:not(.hidden) .command-input textarea')
      : page.locator('.desktop-content:not(.hidden) [data-testid="agent-host"] .chat-slot .input-area textarea');
    await expect(box, `${why}: typing lands in the ${want}`).toHaveValue(word);
    for (let i = 0; i < word.length; i++) await page.keyboard.press('Backspace');
    await expect(box).toHaveValue('');
  }

  /**
   * Every terminal of the bench still runs, and no screen was lost or doubled: the window draws it at most once,
   * with everything it had, and the daemon's own screen, which is what an undrawn one comes back from, has its
   * last answer (each one ends in the program's pid).
   */
  async expectTerminalsIntact(why: string): Promise<void> {
    await expect.poll(async () => {
      const all = await screens(this.page);
      const wrong: string[] = [];
      for (const t of this.terms) {
        const drawn = all.filter((s) => s.text.includes(t.mark)).length;
        if (drawn > 1) wrong.push(`${t.mark} is drawn ${drawn} times`);
        const held = await daemonScreen(this.page, t.daemonId);
        if (!held.includes(`=${t.pid}`)) wrong.push(`${t.mark}: the daemon's screen has "${held.slice(-160)}"`);
      }
      return wrong;
    }, { message: `${why}: every terminal keeps its screen`, timeout: 15_000 }).toEqual([]);
    const { alive } = this.opts;
    if (alive) expect(this.terms.filter((t) => !alive(t.pid)), `${why}: terminals that ended`).toEqual([]);
  }

  /** Does `fn` and checks the whole picture (see the header). Returns the id of the process `added` names. */
  async act(why: string, fn: () => Promise<unknown>, expected: Expected): Promise<string | null> {
    const { page } = this;
    const desktop = await this.active();
    const before = await windowPicture(page);
    expect(await daemonPicture(page), `before "${why}": window and daemon agree`).toEqual(before);

    await fn();

    let after = before;
    let added: string | null = null;
    if (expected.added) {
      await expect.poll(async () => {
        after = await windowPicture(page);
        added = Object.keys(after[desktop].places).find((id) => !(id in before[desktop].places)) ?? null;
        return added;
      }, { message: `${why}: a process for the terminal`, timeout: 10_000 }).not.toBeNull();
    }
    const places: Record<string, Place> = { ...before[desktop].places, ...(added ? { [added]: expected.added! } : {}) };
    for (const [id, to] of Object.entries(expected.moved ?? {})) {
      if (to === 'gone') delete places[id];
      else places[id] = to;
    }
    const want: Picture = { ...before, [desktop]: { front: expected.front ?? before[desktop].front, places } };
    await expect.poll(() => windowPicture(page), { message: `${why}: places and fronts in the window`, timeout: 10_000 }).toEqual(want);
    await expect.poll(() => daemonPicture(page), { message: `${why}: places and fronts in the daemon's record`, timeout: 10_000 }).toEqual(want);
    // What is drawn says the same: one card for each docked process of this desktop, less what is in a closed column.
    const closed = expected.closed ?? [];
    await expect.poll(() => page.locator('aside.dock-sidebar [data-testid="dock-card"]')
      .evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.processId).sort()), { message: `${why}: the cards` })
      .toEqual(Object.entries(places).filter(([id, p]) => p === 'drawer' && !closed.includes(id)).map(([id]) => id).sort());
    const count = page.getByTestId('status-dock-hidden');
    if (closed.length > 0) await expect(count, `${why}: the count of hidden ones`).toHaveAttribute('data-count', String(closed.length));
    else await expect(count, `${why}: nothing counted as hidden`).toHaveCount(0);

    await this.expectKeyboard(expected.keyboard, why);
    await this.expectTerminalsIntact(why);
    await expectBlocksReachable(page);
    if (await page.locator('aside.dock-sidebar').isVisible()) await expectBlocksReachable(page, DOCK_COLUMNS);
    return added;
  }
}
