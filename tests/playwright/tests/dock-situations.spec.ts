import { test, expect, type Page } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { addDesktop, closeAllSessions, statusMenu, tabs, textarea, unfoldActiveDesktop } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';
import { DockBench, type Term } from '../fixtures/dock-acts';

/**
 * The dock with several things on it: each way to dock, undock or move, done the way a user does it, with the
 * whole picture checked after every act (fixtures/dock-acts.ts). The rules themselves, over every combination,
 * are dock-placement.test.ts (the window's stores) and LayoutServiceTests (the daemon's record); this is what
 * only a browser shows: which control does it, where the keyboard ends up, and that the terminals live through it.
 */
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;
const active = '.desktop-content:not(.hidden)';

/** Running on this machine, and not a zombie a parent has yet to collect. */
function alive(pid: number): boolean {
  try { return !/^State:\s+[ZX]/m.test(readFileSync(`/proc/${pid}/status`, 'utf8')); } catch { return false; }
}

const dock = (page: Page) => page.locator('aside.dock-sidebar');
const row = (page: Page, id: string) => page.locator(`.children[data-active] [data-testid="process-row"][data-process-id="${id}"]`);
const pane = (page: Page, id: string) => page.locator(`${active} [data-testid="layout-pane"][data-process-id="${id}"]`);

/** The rail's menu on a process: right-click, then the item. */
async function railMenu(page: Page, id: string, item: RegExp): Promise<void> {
  await unfoldActiveDesktop(page);
  await row(page, id).click({ button: 'right' });
  await page.locator('.context-menu .context-menu-item', { hasText: item }).click();
}

async function dragOnto(page: Page, from: { x: number; y: number }, to: () => Promise<{ x: number; y: number }>): Promise<void> {
  await page.mouse.move(from.x, from.y);
  await page.mouse.down();
  await page.mouse.move(from.x + 15, from.y + 15, { steps: 4 }); // picked up: a put-away dock comes out for the drop
  const at = await to();
  await page.mouse.move(at.x, at.y, { steps: 8 });
  await page.mouse.up();
}
async function centre(l: ReturnType<Page['locator']>): Promise<{ x: number; y: number }> {
  const b = (await l.boundingBox())!;
  return { x: b.x + b.width / 2, y: b.y + b.height / 2 };
}

/** The shell the window opened with: the process in front of a fresh window. */
async function frontOf(page: Page): Promise<string> {
  const layout = await waitForLayoutPersisted(page);
  return layout.find((d) => d.isActive)!.foregroundProcessId!;
}

test.describe('the dock with several terminals on it', () => {
  let page: Page;
  let bench: DockBench;
  let shell: string;

  test.beforeEach(async ({ browser }) => {
    test.setTimeout(150_000);
    await closeAllSessions();
    page = await (await browser.newContext()).newPage();
    page.setDefaultTimeout(15_000); // a step that cannot be done says which, instead of using up the test
    await installBackendSocketSeam(page);
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    // Only where /proc says it (elsewhere it would call every terminal ended); each one answering with its pid is checked everywhere.
    bench = new DockBench(page, process.platform === 'linux' ? { alive } : {});
    shell = await frontOf(page);
  });
  test.afterEach(async () => {
    // How this window draws its dock is kept by the backend, for the next page as well.
    await page.evaluate(async () => {
      const { dockStore } = await import('/src/lib/stores/dock.svelte.ts' as string);
      dockStore.setCollapsed(false);
      dockStore.setView('both');
    });
    await waitForLayoutPersisted(page);
    await page.context().close();
  });
  test.afterAll(closeAllSessions);

  /** `n` terminals of their own; the last one is in front, with the keyboard. */
  async function tiles(n: number): Promise<{ id: string; term: Term }[]> {
    const made = [];
    for (let i = 0; i < n; i++) made.push(await bench.addTile());
    return made;
  }

  test('docked by the header, the rail and a drag; back by a click, Space, the menu and an icon', async () => {
    const [a, b, c] = await tiles(3);

    // In: the header's Dock on the one in front, the rail's menu on one behind and on the one in front, a drag.
    await bench.act('the header docks c, in front', () => page.locator(`${active} .exec-slot:not(.parked)`).getByTestId('pane-dock').click(),
      { moved: { [c.id]: 'drawer' }, front: shell, keyboard: { prompt: true } });
    await bench.act('the rail docks a, behind', () => railMenu(page, a.id, /Dock to right rail/),
      { moved: { [a.id]: 'drawer' }, keyboard: { row: a.id } });
    await row(page, b.id).click();
    await bench.expectKeyboard({ term: b.term }, 'b picked on the rail');
    await bench.act('the rail docks b, in front', () => railMenu(page, b.id, /Dock to right rail/),
      { moved: { [b.id]: 'drawer' }, front: shell, keyboard: { row: b.id } });

    // Out: a click on a card in the middle of three, and back in by its grip.
    await bench.act('a click on a', () => bench.card(a.id).locator('.dock-name').click(),
      { moved: { [a.id]: 'pane' }, front: a.id, keyboard: { term: a.term } });
    await bench.act('a dragged by its grip onto the dock', async () => {
      await dragOnto(page, await centre(page.locator(`${active} .exec-slot:not(.parked)`).getByTestId('pane-drag-handle')), () => centre(dock(page)));
    }, { moved: { [a.id]: 'drawer' }, front: shell, keyboard: { prompt: true } });

    // From inside the dock, with the keyboard. Escape first: looking at the cards changes nothing.
    await bench.act('into the dock, up, and Escape', async () => {
      await page.keyboard.press('Control+Shift+F');
      await expect(bench.card(a.id)).toBeFocused();
      await page.keyboard.press('Home');
      await expect(bench.card(c.id)).toBeFocused();
      await page.keyboard.press('Escape');
    }, { keyboard: { prompt: true } });
    await bench.act('Space on the first card', async () => {
      await page.keyboard.press('Control+Shift+F');
      await page.keyboard.press('Home');
      await expect(bench.card(c.id)).toBeFocused();
      await page.keyboard.press(' ');
    }, { moved: { [c.id]: 'pane' }, front: c.id, keyboard: { term: c.term } });

    // A card's menu: to a compact column (it stays docked), then out of it by a click on the icon.
    await bench.act('b to a new compact column', async () => {
      await bench.card(b.id).getByTestId('dock-tile-menu').click();
      await page.getByTestId('dock-move-to-new-compact').click();
      await expect(bench.card(b.id)).toHaveAttribute('data-view', 'compact');
      await row(page, c.id).click();
    }, { keyboard: { term: c.term } });
    await bench.act('a click on the icon', () => bench.card(b.id).click(),
      { moved: { [b.id]: 'pane' }, front: b.id, keyboard: { term: b.term } });
    await bench.act('a, from its menu', async () => {
      await bench.card(a.id).getByTestId('dock-tile-menu').click();
      await page.getByTestId('dock-tile-restore').click();
    }, { moved: { [a.id]: 'pane' }, front: a.id, keyboard: { term: a.term } });
  });

  test('an agent chat docked and brought back among docked terminals', async () => {
    test.skip(!ACP_MOCK, 'the backend was started without BEAGLE_ACP_COMMAND');
    const [a, b] = await tiles(2);
    for (const t of [a, b]) await railMenu(page, t.id, /Dock to right rail/);
    await expect(textarea(page)).toBeVisible();
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    const composer = page.locator(`${active} [data-testid="agent-host"] .chat-slot .input-area textarea`);
    await expect(composer).toBeEnabled({ timeout: 30_000 });
    const chat = await frontOf(page);
    expect(chat).not.toBe(shell);
    await composer.focus();

    await bench.act('the chat\'s own Dock', () => page.locator(`${active} .chat-header`).getByRole('button', { name: 'Dock', exact: true }).click(),
      { moved: { [chat]: 'drawer' }, front: shell, keyboard: { prompt: true } });
    await bench.act('the shell too: everything is docked', () => railMenu(page, shell, /Dock to right rail/),
      { moved: { [shell]: 'drawer' }, keyboard: { row: shell } });
    await bench.act('the chat\'s card', () => bench.card(chat).locator('.dock-name').click(),
      { moved: { [chat]: 'pane' }, front: chat, keyboard: { chat: true } });
    await bench.act('a terminal\'s card, with the chat in front', () => bench.card(a.id).locator('.dock-name').click(),
      { moved: { [a.id]: 'pane' }, front: a.id, keyboard: { term: a.term } });
  });

  test('a terminal typed at the prompt: docked from its block, and back into its shell when the shell can take it', async () => {
    const [other] = await tiles(1);
    await bench.act('another terminal is docked already', () => railMenu(page, other.id, /Dock to right rail/),
      { moved: { [other.id]: 'drawer' }, front: shell, keyboard: { row: other.id } });
    await textarea(page).fill('/x bash --norc --noprofile');
    await textarea(page).press('Enter');
    const term = await bench.watchFocusedTerminal();
    const block = page.locator(`${active} .exec-slot:not(.parked) .execution-block`).last();

    const tile = (await bench.act('the block\'s Dock', () => block.getByTestId('pane-dock').click(), { added: 'drawer', keyboard: { prompt: true } }))!;
    await bench.act('its card: back into the transcript', () => bench.card(tile).locator('.dock-name').click(),
      { moved: { [tile]: 'gone' }, keyboard: { term } });

    const again = (await bench.act('docked again', () => block.getByTestId('pane-dock').click(), { added: 'drawer', keyboard: { prompt: true } }))!;
    await bench.act('its shell is docked as well', () => railMenu(page, shell, /Dock to right rail/),
      { moved: { [shell]: 'drawer' }, keyboard: { row: shell } });
    // The shell that could take it is on the dock, and stays there: the terminal comes out by itself.
    await bench.act('its card, with its shell docked', () => bench.card(again).locator('.dock-name').click(),
      { moved: { [again]: 'pane' }, front: again, keyboard: { term } });
  });

  test('two terminals docked one after the other from their blocks, the first onto an empty dock', async () => {
    const block = page.locator(`${active} .exec-slot:not(.parked) .execution-block`).last();
    const start = async () => {
      await textarea(page).fill('/x bash --norc --noprofile');
      await textarea(page).press('Enter');
      return bench.watchFocusedTerminal();
    };
    await start();
    // The dock comes out under the pointer, which stays where the button was; the card there must not open its
    // details over the next terminal's own button.
    await bench.act('the first, onto an empty dock', () => block.getByTestId('pane-dock').click(), { added: 'drawer', keyboard: { prompt: true } });
    await start();
    await bench.act('the second, the pointer still on the first card', () => block.getByTestId('pane-dock').click(), { added: 'drawer', keyboard: { prompt: true } });
  });

  test('from three panes and from fullscreen, with the dock put away and as a strip', async () => {
    const [a, b, c] = await tiles(3);
    await railMenu(page, c.id, /Dock to right rail/);
    await row(page, a.id).click();
    await page.evaluate(async ([desktop, second, third]) => {
      const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
      desktopStore.tileProcess(desktop, second);
      desktopStore.tileProcess(desktop, third);
    }, [await bench.active(), b.id, shell]);
    await expect(page.locator(`${active} [data-testid="layout-pane"]`)).toHaveCount(3);

    // Hidden, the dock comes out for what the user docks; the two other panes stay on screen.
    await dock(page).getByTestId('dock-hide').click();
    await expect(dock(page)).toBeHidden();
    await bench.act('a pane\'s Dock, the dock hidden', () => pane(page, a.id).getByTestId('pane-dock').click(),
      { moved: { [a.id]: 'drawer' }, front: shell, keyboard: { prompt: true } });
    await expect(dock(page)).toBeVisible();
    await expect(page.locator(`${active} [data-testid="layout-pane"]`)).toHaveCount(2);

    await dock(page).getByTestId('dock-collapse').click();
    await expect(dock(page)).toHaveClass(/collapsed/);
    await bench.act('a card on the strip', () => bench.card(c.id).click(),
      { moved: { [c.id]: 'pane' }, front: c.id, keyboard: { term: c.term } });

    const fullscreen = page.locator(`${active} .exec-slot:not(.parked) .execution-block`).filter({ has: page.locator('[data-action="fullscreen"]') });
    if (!(await fullscreen.first().evaluate((el) => el.classList.contains('fullscreen')))) await fullscreen.first().locator('[data-action="fullscreen"]').click();
    await expect(fullscreen.first()).toHaveClass(/fullscreen/);
    await bench.act('a fullscreen terminal\'s Dock', () => fullscreen.first().getByTestId('pane-dock').click(),
      { moved: { [c.id]: 'drawer' }, front: shell, keyboard: { prompt: true } });
  });

  test('icons only, minis only, and a closed column: the same acts move the same one terminal', async () => {
    const [a, b, c] = await tiles(3);
    const view = async (v: 'both' | 'icons' | 'minis') => {
      await dock(page).getByTestId('dock-view-menu').click();
      await page.getByTestId(`dock-view-${v}`).click();
    };
    const header = () => page.locator(`${active} .exec-slot:not(.parked)`).getByTestId('pane-dock').click();
    for (const t of [a, b]) await railMenu(page, t.id, /Dock to right rail/);
    await bench.card(b.id).getByTestId('dock-tile-menu').click();
    await page.getByTestId('dock-move-to-new-compact').click();
    const columnOf = (id: string) => dock(page).getByTestId('dock-column').filter({ has: page.locator(`[data-process-id="${id}"]`) });
    const icons = (await columnOf(b.id).getAttribute('data-column-id'))!;

    // The menu had the keyboard; the rail's row for c takes it back to the terminal in front.
    await bench.act('icons only', async () => { await view('icons'); await row(page, c.id).click(); }, { keyboard: { term: c.term } });
    await expect(bench.card(a.id)).toHaveAttribute('data-view', 'compact');
    await bench.act('icons only: c docked', header, { moved: { [c.id]: 'drawer' }, front: shell, keyboard: { prompt: true } });
    await bench.act('icons only: a\'s icon', () => bench.card(a.id).click(), { moved: { [a.id]: 'pane' }, front: a.id, keyboard: { term: a.term } });

    await bench.act('minis only', async () => { await view('minis'); await row(page, a.id).click(); }, { keyboard: { term: a.term } });
    await expect(bench.card(b.id)).toHaveAttribute('data-view', 'preview');
    await bench.act('minis and icons again', async () => { await view('both'); await row(page, a.id).click(); }, { keyboard: { term: a.term } });
    await expect(columnOf(b.id)).toHaveAttribute('data-column-id', icons);

    await bench.act('the icons closed', async () => {
      await columnOf(b.id).getByTestId('dock-column-hide').click();
      await row(page, a.id).click();
    }, { closed: [b.id], keyboard: { term: a.term } });
    await bench.act('a docked beside the closed column', header,
      { moved: { [a.id]: 'drawer' }, front: shell, closed: [b.id], keyboard: { prompt: true } });
    await bench.act('the count brings b back', async () => {
      await page.getByTestId('status-dock-hidden').click();
      await textarea(page).click();
    }, { keyboard: { prompt: true } });
    await bench.act('b\'s icon', () => bench.card(b.id).click(), { moved: { [b.id]: 'pane' }, front: b.id, keyboard: { term: b.term } });
  });

  test('another client\'s dock and undock, a program that exits on the dock, and Delete', async () => {
    const [a, b, c] = await tiles(3);
    /** What `bctl desktop dock|undock` becomes when this window's backend performs it. */
    const remotely = (id: string, placement: 'drawer' | 'pane') => page.evaluate(({ processId, to }) => {
      (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket.send(JSON.stringify({
        type: 'desktop:setPlacement', payload: { processId, placement: to, originRequestId: crypto.randomUUID() }
      }));
    }, { processId: id, to: placement });

    await bench.act('docked elsewhere: a, behind', () => remotely(a.id, 'drawer'),
      { moved: { [a.id]: 'drawer' }, keyboard: { term: c.term } });
    await bench.act('docked elsewhere: c, in front with the keyboard', () => remotely(c.id, 'drawer'),
      { moved: { [c.id]: 'drawer' }, front: shell, keyboard: { prompt: true } });
    await bench.act('undocked elsewhere: a. Nobody here asked to see it', () => remotely(a.id, 'pane'),
      { moved: { [a.id]: 'pane' }, keyboard: { prompt: true } });

    await railMenu(page, b.id, /Dock to right rail/);
    await railMenu(page, a.id, /Dock to right rail/);
    // Delete asks first; "no" ends nothing and leaves the keyboard on the card.
    const no = page.waitForEvent('dialog').then((d) => d.dismiss());
    await bench.act('Delete on a, declined', async () => {
      await page.keyboard.press('Control+Shift+F');
      await expect(bench.card(a.id)).toBeFocused();
      await page.keyboard.press('Delete');
      await no;
    }, { keyboard: { card: a.id } });
    await page.keyboard.press('Escape');

    // Ended from outside. Off Linux the pid it printed is its shell's own numbering, so the daemon is asked instead.
    if (process.platform === 'linux') process.kill(b.term.pid, 'SIGKILL');
    else await page.evaluate(async (processId) => {
      const { send } = (await import('/src/lib/stores/messages.ts' as string)) as { send: (t: string, p: unknown) => void };
      send('process:kill', { processId });
    }, b.term.daemonId);
    bench.terms.splice(bench.terms.indexOf(b.term), 1);
    await expect(bench.card(b.id).getByTestId('dock-clear')).toBeVisible({ timeout: 15_000 });
    // Escape went back to the rail's row, where the keyboard was before the dock.
    await bench.act('b has exited: its card stays, nothing else moves', async () => {}, { keyboard: { row: a.id } });
    await bench.act('cleared', () => bench.card(b.id).getByTestId('dock-clear').click(),
      { moved: { [b.id]: 'gone' }, keyboard: { row: a.id } });
  });

  test('two desktops: each keeps its own dock, through a close, a reattach and a reload', async () => {
    const [a, b] = await tiles(2);
    await railMenu(page, a.id, /Dock to right rail/);
    const first = await bench.active();
    await addDesktop(page);
    const second = await bench.active();
    expect(second).not.toBe(first);
    const secondShell = await frontOf(page);
    const [d] = await tiles(1);
    await bench.act('docking on the second desktop', () => railMenu(page, d.id, /Dock to right rail/),
      { moved: { [d.id]: 'drawer' }, front: secondShell, keyboard: { row: d.id } });

    await tabs(page).nth(0).click();
    await expect(bench.card(a.id)).toBeVisible();
    await expect(bench.card(d.id)).toHaveCount(0);
    await bench.act('back on the first: b docked beside a', () => railMenu(page, b.id, /Dock to right rail/),
      { moved: { [b.id]: 'drawer' }, front: shell, keyboard: { row: b.id } });

    // The second desktop closed (its work goes on) and brought back.
    const reattach = (id: string) => page.evaluate(async (desktop) => {
      const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
      desktopStore.closeDesktop(desktop);
      await new Promise((r) => setTimeout(r));
      desktopStore.reattachDesktop(desktop);
    }, id);
    await reattach(second);
    await expect(tabs(page)).toHaveCount(2, { timeout: 15_000 });
    await expect(bench.card(d.id)).toBeVisible({ timeout: 15_000 });
    await bench.act('d\'s card, after the reattach', () => bench.card(d.id).locator('.dock-name').click(),
      { moved: { [d.id]: 'pane' }, front: d.id, keyboard: { term: d.term } });

    // A reload on the first desktop, both its terminals docked.
    await tabs(page).nth(0).click();
    await expect(bench.card(a.id)).toBeVisible();
    await page.goto('/');
    await waitForRestoreSettled(page);
    await tabs(page).nth(0).click();
    await bench.act('a\'s card, after the reload', () => bench.card(a.id).locator('.dock-name').click(),
      { moved: { [a.id]: 'pane' }, front: a.id, keyboard: { term: a.term } });
  });
});
