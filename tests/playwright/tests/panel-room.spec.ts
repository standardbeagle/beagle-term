// e2e: linux
/**
 * The room a page has in the window's one panel (docs/features/surfaces.md): beside the terminals or as a sheet over them, never above
 * one; as high as its content, with one scrollbar at most; as wide as it would like until the user drags the panel's edge, which the
 * terminal beside it follows once, at the end.
 */
import { test, expect, type Browser, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { copyFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { testTempDir } from '../fixtures/temp';
import { clearQuestions } from '../fixtures/questions';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const token = randomUUID().slice(0, 6);
const style = '<style>:root{color-scheme:light dark}body{font:15px/1.6 system-ui;margin:0;padding:16px}td,th{border:1px solid #8888;padding:6px 10px;text-align:left}table{border-collapse:collapse}</style>';
const picture = `<svg xmlns='http://www.w3.org/2000/svg' width='1600' height='500'><rect width='1600' height='500' fill='#47a'/><text x='40' y='260' font-size='90' fill='#fff'>1600 wide</text></svg>`;
const PAGES = {
  short: `<!doctype html><title>s</title>${style}<h1>Short ${token}</h1><p>What changed today, in a few lines.</p><p id=last>That is all.</p>`,
  long: `<!doctype html><title>l</title>${style}<style>body{min-height:100vh}</style><h1>Long ${token}</h1>${Array.from({ length: 36 }, (_, i) => `<h3>Step ${i + 1}</h3><p>What it does, and how you see that it worked.</p>`).join('')}<p id=last>The end.</p>`,
  wide: `<!doctype html><title>w</title>${style}<h1>Wide ${token}</h1><table><tr>${Array.from({ length: 9 }, (_, i) => `<th>Column ${i + 1}</th>`).join('')}</tr>${Array.from({ length: 6 }, (_, r) => `<tr>${Array.from({ length: 9 }, (_, i) => `<td>value ${r + 1}.${i + 1}</td>`).join('')}</tr>`).join('')}</table><p><img alt="Plan" src="data:image/svg+xml,${encodeURIComponent(picture)}"></p><p id=last>The end.</p>`,
  // More than its fixed box holds, and a closed menu beside it.
  beyond: `<!doctype html><title>b</title>${style}<style>body{overflow-x:hidden}main{height:100vh}nav{position:absolute;left:100%;top:0;width:300px}</style><main><h1>Beyond ${token}</h1>${Array.from({ length: 40 }, (_, i) => `<p>Line ${i + 1} of what does not fit in it.</p>`).join('')}<p id=last>The end.</p></main><nav>Closed menu</nav>`,
  // A box that scrolls by itself, a bar fixed to the frame, and a long part that can be folded away.
  boxed: `<!doctype html><title>x</title>${style}<style>pre{max-height:200px;overflow:auto}footer{position:fixed;left:0;right:0;bottom:0}</style><h1>Boxed ${token}</h1><details open><summary>More</summary>${Array.from({ length: 40 }, (_, i) => `<p>Line ${i + 1}.</p>`).join('')}</details><pre>${Array.from({ length: 300 }, (_, i) => `log ${i + 1}`).join('\n')}</pre><p id=last>The end.</p><footer>Bar</footer>`
} as const;
type Name = keyof typeof PAGES;
const titleOf = (n: Name) => `${n[0].toUpperCase()}${n.slice(1)} ${token}`;
const WIDTHS = [390, 820, 1140, 1900] as const;
const HEIGHTS: Record<number, number> = { 390: 844, 820: 1100, 1140: 800, 1900: 1000 };

let context: BrowserContext;
let page: Page;
const dir = testTempDir('panel-room');
const panel = () => page.getByTestId('notice-column');
const frameArea = () => page.getByTestId('notice-frame');
const handle = () => panel().getByRole('separator', { name: 'Resize the panel' });
const iframe = () => panel().locator('iframe');
/** Where a terminal alone on its desktop takes a pane: its whole output, which can be higher than the terminal in it. */
const output = () => page.locator('.desktop-content:not(.hidden) .output-container').first();
const tile = () => page.locator('.desktop-content:not(.hidden) .xterm').first();
const box = async (l: Locator) => (await l.boundingBox())!;
const shoot = (name: string) => page.screenshot({ path: test.info().outputPath(`${name}.png`) });

async function size(width: number) {
  await page.setViewportSize({ width, height: HEIGHTS[width] });
}

async function showPage(name: Name) {
  if (!(await panel().isVisible())) await page.getByTestId('questions-queue-open').click();
  const row = panel().getByTestId('notice-column-row').filter({ hasText: titleOf(name) });
  const fold = panel().getByTestId('notice-column-fold');
  // The list folds and unfolds as the window gets its new size: a row can go while it is being pressed.
  await expect(async () => {
    if (!(await row.isVisible()) && (await fold.isVisible())) await fold.click({ timeout: 2_000 });
    await row.click({ timeout: 2_000 });
  }).toPass({ timeout: 20_000 });
  await expect(iframe().contentFrame().getByRole('heading', { name: titleOf(name) })).toBeVisible({ timeout: 20_000 });
  await settled();
}

/** The frame has the height of its page, and both stand still. */
async function settled() {
  let last = '';
  await expect.poll(async () => {
    const inner = await iframe().contentFrame().locator('html').evaluate(() => [innerWidth, innerHeight, document.documentElement.scrollHeight]);
    const now = JSON.stringify([inner, await box(iframe())]);
    const same = now === last;
    last = now;
    return same;
  }, { intervals: [150] }).toBe(true);
}

/** Every box from the page to the window that can be scrolled now, up and down, and sideways; and what scrolls in the frame itself. */
async function scrollers() {
  const around = await iframe().evaluate((el) => {
    const found: string[] = [];
    const sideways: string[] = [];
    for (let p = el.parentElement; p; p = p.parentElement) {
      const s = getComputedStyle(p);
      const name = p.dataset.testid ?? (p.className || p.tagName);
      if (/auto|scroll/.test(s.overflowY) && p.scrollHeight > p.clientHeight + 1) found.push(name);
      if (/auto|scroll/.test(s.overflowX) && p.scrollWidth > p.clientWidth + 1) sideways.push(name);
    }
    return { found, sideways };
  });
  const inside = await iframe().contentFrame().locator('html').evaluate((root) => {
    const scrolls = (e: HTMLElement) => /auto|scroll/.test(getComputedStyle(e).overflow);
    const boxes = [...document.querySelectorAll<HTMLElement>('body *')].filter(scrolls);
    return {
      down: root.scrollHeight - innerHeight, across: root.scrollWidth - innerWidth, zoom: root.style.zoom,
      boxesDown: boxes.filter((e) => e.scrollHeight > e.clientHeight + 1 && getComputedStyle(e).overflowY !== 'hidden').length,
      boxesAcross: boxes.filter((e) => e.scrollWidth > e.clientWidth + 1).map((e) => e.localName)
    };
  });
  return { ...around, inside };
}

test.beforeAll(async ({ browser, baseURL }: { browser: Browser; baseURL?: string }) => {
  test.setTimeout(240_000);
  context = await browser.newContext({ baseURL, viewport: { width: 1140, height: 800 } });
  page = await context.newPage();
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await clearQuestions(page);
  const posted = dir.file('posted');
  const bc = `& ${psQuote(buildBctl())}`;
  const posts = (Object.keys(PAGES) as Name[]).map((n) => {
    writeFileSync(dir.file(`${n}.html`), PAGES[n]);
    return `${bc} notice post --kind action --title ${psQuote(titleOf(n))} --html-file ${psQuote(dir.file(`${n}.html`))} --option 'yes=Go on' --option 'no=Leave it' --recommend yes`;
  });
  const script = [...posts, `"exit $LASTEXITCODE" | Set-Content ${psQuote(posted)}`, `1..200 | ForEach-Object { "line $_ of the work this terminal does" }`].join('; ');
  // A file, not a long command line: a terminal whose arguments are too long is not kept with its desktop, and is gone after a reload.
  const work = dir.file('work.ps1');
  writeFileSync(work, script);
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -File ${work}`);
  await textarea(page).press('Enter');
  await expect.poll(() => (existsSync(posted) ? readFileSync(posted, 'utf8').trim() : ''), { timeout: 90_000 }).toMatch(/exit 0$/);
  await expect(tile()).toBeVisible();
  await expect(page.getByText('Desktop layout not saved'), 'the terminal is not kept with its desktop').toHaveCount(0);
});

test.afterAll(async () => {
  await context?.close();
  await closeAllSessions().catch(() => {});
  dir.dispose();
});

for (const width of WIDTHS) {
  test(`a page in a window ${width} wide: beside the terminal or a sheet, one scrollbar, nothing cut off`, async () => {
    test.setTimeout(120_000);
    await size(width);
    if (await panel().isVisible()) await panel().getByTestId('notice-column-close').click();
    await expect(panel()).toHaveCount(0);
    const alone = await still(tile()); // the sidebar slides to its new width
    const button = page.locator('.desktop-content:not(.hidden)').getByTestId('post-marker');
    await expect(button, 'no way from the terminal to what it asks').toBeInViewport({ ratio: 1 });
    // One line above the terminal, its title bar, and the button is in it.
    const title = await box(page.locator('.desktop-content:not(.hidden)').getByTestId('tile-title').filter({ visible: true }).first());
    const at = await box(button);
    expect(Math.abs(at.y + at.height / 2 - (title.y + title.height / 2)), 'the button is not in the title bar').toBeLessThan(6);
    await shoot(`${width}-closed`);
    for (const name of ['short', 'long', 'wide'] as const) {
      await showPage(name);
      const [whole, area, beside] = [await box(panel()), await box(frameArea()), await box(tile())];
      expect(whole.height, 'the panel is not as high as the area').toBeGreaterThanOrEqual(area.height - 1);
      if ((await panel().getAttribute('data-placement')) === 'side') {
        expect(beside.x + beside.width, 'the terminal runs under the panel').toBeLessThanOrEqual(whole.x + 1);
        expect(beside.y, 'something stands above the terminal').toBeLessThanOrEqual(alone.y);
      } else {
        expect(whole.width, 'a sheet has the whole width').toBeGreaterThanOrEqual(area.width - 1);
        expect([beside.width, beside.height], 'the terminal was resized under a sheet').toEqual([expect.closeTo(alone.width, 0), expect.closeTo(alone.height, 0)]);
      }
      const s = await scrollers();
      expect(s.found.length, `more than one scrollbar: ${s.found}`).toBeLessThanOrEqual(1);
      expect(s.sideways, 'scrolls sideways').toEqual([]);
      expect(s.inside.down, 'the page scrolls inside its frame').toBeLessThanOrEqual(1);
      expect(s.inside.across, 'the page scrolls sideways').toBeLessThanOrEqual(1);
      expect(s.inside.boxesDown, 'a box of the page scrolls down by itself').toBe(0);
      expect(s.inside.boxesAcross.filter((b) => b !== 'table'), 'something but a table scrolls sideways').toEqual([]);
      expect(s.inside.zoom, 'the page is drawn smaller').toBe('');
      if (name === 'wide') {
        // Never letter under letter: a cell of one or two words is one or two lines high.
        const cells = await iframe().contentFrame().locator('td, th').evaluateAll((all) => Math.max(...all.map((c) => c.getClientRects()[0].height)));
        expect(cells, 'the words of a cell are broken into letters').toBeLessThan(70);
        // A soft edge where there is more, and none at an end that is reached.
        const edges = () => iframe().contentFrame().locator('table').evaluate((t) => [t.scrollWidth > t.clientWidth + 1, t.classList.contains('beagle-more-left'), t.classList.contains('beagle-more-right'), getComputedStyle(t).maskImage !== 'none']);
        const cut = (await edges())[0];
        expect(await edges(), 'nothing shows that the table goes on').toEqual([cut, false, cut, cut]);
        await iframe().contentFrame().locator('table').evaluate((t) => { t.scrollLeft = t.scrollWidth; });
        await expect.poll(edges, { message: 'the soft edge is not at the side that has more' }).toEqual([cut, cut, false, cut]);
        const last = iframe().contentFrame().getByRole('cell', { name: 'value 1.9' });
        await last.scrollIntoViewIfNeeded();
        await expect(last, 'the last column cannot be reached').toBeInViewport({ ratio: 0.9 });
        await iframe().contentFrame().locator('table').evaluate((t) => { t.scrollLeft = 0; });
        await expect.poll(edges).toEqual([cut, false, cut, cut]);
      }
      await expect(panel(), 'a command line stands for a name').not.toContainText('-NoLogo');
      if (width === 390) expect((await box(panel().getByTestId('notice-column-list'))).height, 'the list takes the height of the page').toBeLessThan(40);
      expect((await box(panel().getByTestId('notice-column-top'))).height, 'the top of the panel is more than one line').toBeLessThan(44);
      for (const scheme of ['light', 'dark'] as const) {
        await page.emulateMedia({ colorScheme: scheme });
        await shoot(`${width}-${name}-${scheme}`);
      }
      // The wheel over the page moves the panel, down to the page's end.
      await iframe().hover({ position: { x: 40, y: 40 } });
      for (let i = 0; i < 12; i++) await page.mouse.wheel(0, 900);
      await expect(iframe().contentFrame().locator('#last')).toBeInViewport();
    }
  });
}

for (const width of [1140, 1900]) {
  test(`the panel's edge is dragged in a window ${width} wide: the page follows at once, the terminal once at the end`, async () => {
    await size(width);
    await showPage('wide');
    await handle().dblclick();
    await settled();
    const fits = (await box(panel())).width;
    await tile().evaluate((el) => {
      const w = window as unknown as { tileSizes: number[] };
      w.tileSizes = [];
      new ResizeObserver(() => w.tileSizes.push(Math.round(el.getBoundingClientRect().width))).observe(el);
    });
    const sizes = () => page.evaluate(() => (window as unknown as { tileSizes: number[] }).tileSizes);
    await expect.poll(async () => (await sizes()).length).toBe(1); // an observer's first word
    const grip = await box(handle());
    const [x, y] = [grip.x + grip.width / 2, grip.y + 200];
    await page.mouse.move(x, y);
    await page.mouse.down();
    for (const to of [-60, -160, 40, 90, -120]) {
      await page.mouse.move(x + to, y, { steps: 12 });
      const [whole, inner] = [await box(panel()), await box(iframe())];
      expect(whole.width, 'the edge is not under the pointer').toBeCloseTo(Math.max(300, fits - to), -1);
      expect(whole.width - inner.width, 'the page does not have the panel\'s width').toBeLessThan(60);
      expect(await iframe().contentFrame().locator('html').evaluate(() => innerWidth)).toBe(Math.round(inner.width));
      if (to === 90) await shoot(`drag-${width}-narrow`);
    }
    expect((await sizes()).length, 'the terminal was resized during the drag').toBe(1);
    await shoot(`drag-${width}-held`);
    await page.mouse.up();
    await expect.poll(async () => (await sizes()).length).toBeGreaterThan(1);
    expect(new Set((await sizes()).slice(1)).size, 'more than one new size for the terminal').toBe(1);
    const chosen = (await box(panel())).width;
    expect(chosen).toBeCloseTo(fits + 120, -1);

    // Remembered over a reload, moved by the keys, and given back to its content.
    await page.reload();
    await expect(panel()).toBeVisible({ timeout: 30_000 });
    await expect.poll(async () => Math.round((await box(panel())).width)).toBe(Math.round(chosen));
    await handle().focus();
    await page.keyboard.press('ArrowRight');
    await expect.poll(async () => Math.round((await box(panel())).width)).toBe(Math.round(chosen) - 16);
    await showPage('wide');
    await handle().dblclick();
    await expect.poll(async () => Math.round((await box(panel())).width)).toBe(Math.round(fits));
  });
}

test('a long page keeps its end while the edge is dragged to and fro', async () => {
  await size(1900);
  await showPage('long');
  const grip = await box(handle());
  const [x, y] = [grip.x + grip.width / 2, grip.y + 200];
  await page.mouse.move(x, y);
  await page.mouse.down();
  for (const to of [330, 0, 330, 0, 330]) await page.mouse.move(x + to, y, { steps: 40 });
  await page.mouse.up();
  await settled();
  const inside = await iframe().contentFrame().locator('html').evaluate((r) => r.scrollHeight - innerHeight);
  expect(inside, 'the end of the page is cut off').toBeLessThanOrEqual(1);
  await handle().dblclick();
});

test('a page with more than its box holds stands still, whole and at its own size', async () => {
  await size(1140);
  await showPage('beyond');
  const heights = await iframe().evaluate((el) => new Promise<number>((done) => {
    let changes = 0;
    const watch = new ResizeObserver(() => { changes++; });
    watch.observe(el);
    setTimeout(() => { watch.disconnect(); done(changes); }, 1500);
  }));
  expect(heights, 'its height goes to and fro').toBe(1); // an observer's first word
  expect(await iframe().contentFrame().locator('html').evaluate((r) => ({ cut: r.scrollHeight - innerHeight > 1, zoom: r.style.zoom }))).toEqual({ cut: false, zoom: '' });
});

test('a page that gets shorter leaves no empty room below it, whatever its own boxes hold', async () => {
  await size(1140);
  await showPage('boxed');
  const inner = iframe().contentFrame();
  const spare = () => inner.locator('html').evaluate((r) => innerHeight - Math.ceil(r.getBoundingClientRect().height));
  const tall = (await box(iframe())).height;
  await inner.getByText('More', { exact: true }).click();
  await expect.poll(async () => (await box(iframe())).height).toBeLessThan(tall - 500);
  await inner.locator('pre').evaluate((el) => { el.scrollTop = 2000; });
  await size(1900);
  await settled();
  expect(await spare(), 'empty room below the page').toBeLessThanOrEqual(1);
});

for (const width of WIDTHS) {
  test(`a warning in the corner leaves the panel's buttons free in a window ${width} wide`, async () => {
    await size(width);
    await showPage('short');
    await page.evaluate(async () => {
      const { notificationStore } = (await import('/src/lib/stores/notifications.svelte.ts' as string)) as { notificationStore: { showToast(title: string, message: string, severity: string): void } };
      notificationStore.showToast('A warning', 'It stays until it is closed.', 'warning');
    });
    const toast = page.getByRole('alert').filter({ hasText: 'A warning' });
    await expect(toast).toBeVisible();
    const [warning, acts] = [await still(toast), await still(panel().getByTestId('panel-acts'))];
    expect(warning.y + warning.height, 'the warning lies over the buttons').toBeLessThanOrEqual(acts.y);
    expect(warning.y, 'the warning is cut off at the top').toBeGreaterThanOrEqual(0);
    await toast.getByRole('button', { name: 'Dismiss notification' }).click();
    await expect(toast).toHaveCount(0);
  });
}

test('the panel is taken out as a pane like any other, and put back', async () => {
  await size(1900);
  await showPage('long');
  await panel().getByTestId('notice-column-take-out').click();
  await expect(panel()).toHaveCount(0);
  const pane = page.locator('.desktop-content:not(.hidden)').getByTestId('panel-host').filter({ has: page.getByTestId('post-card') });
  await expect(pane.locator('iframe').contentFrame().getByRole('heading', { name: titleOf('long') })).toBeVisible({ timeout: 20_000 });
  await shoot('own-pane');
  await hasItsLines('beside the panel\'s pane');
  // Its bar stays one line in a narrow pane, with every button whole inside it.
  const bar = pane.getByTestId('panel-host-bar');
  for (const width of [350, 260]) {
    await pane.evaluate((el, w) => { el.style.width = el.style.maxWidth = `${w}px`; }, width);
    await still(pane);
    // All at one moment: read one after another, a pane that still moves makes two buttons that never touch overlap.
    const { head, back, move, close } = await bar.evaluate((el) => {
      const at = (of: Element) => { const { x, width, height } = of.getBoundingClientRect(); return { x, width, height }; };
      const button = (id: string) => at(el.querySelector(`[data-testid="${id}"]`)!);
      return { head: at(el), back: button('panel-put-back'), move: button('panel-move'), close: button('panel-host-close') };
    });
    expect(head.width, 'the pane did not get narrow').toBeCloseTo(width, 0);
    expect(head.height, `the bar is more than one line at ${width}`).toBeLessThan(34);
    for (const b of [back, move, close]) {
      expect(b.x + b.width, `a button stands outside the bar at ${width}`).toBeLessThanOrEqual(head.x + head.width);
      expect(b.height, `a button is more than one line at ${width}`).toBeLessThan(26);
    }
    expect(back.x + back.width, `two buttons overlap at ${width}`).toBeLessThanOrEqual(move.x);
    await bar.screenshot({ path: test.info().outputPath(`own-pane-bar-${width}.png`) });
  }
  await pane.evaluate((el) => { el.style.width = el.style.maxWidth = ''; });
  await pane.getByRole('button', { name: /Back to the side panel/ }).click();
  await expect(pane).toHaveCount(0);
  await expect(iframe().contentFrame().getByRole('heading', { name: titleOf('long') })).toBeVisible({ timeout: 20_000 });
});

/** The terminal has the lines it wrote. It is drawn anew when its place changes, and is empty until its record is played again. */
async function hasItsLines(when: string) {
  const from = Date.now();
  await expect.poll(() => tile().evaluate((el) => {
    const b = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm?.buffer.active;
    return Array.from({ length: b?.length ?? 0 }, (_, i) => b!.getLine(i)?.translateToString(true) ?? '').join('\n');
  }), { message: `the terminal is empty ${when}`, timeout: 20_000, intervals: [50] }).toContain('line 200 of the work');
  await expect.poll(async () => (await box(tile())).height, { message: `the terminal is a line high ${when}`, timeout: 5_000, intervals: [50] }).toBeGreaterThan(200);
  if (process.env.PANEL_CLIP) console.log(`the terminal has its lines ${when}: ${Date.now() - from} ms`);
}

/** A pane that shows the page `name`, taken out of the side panel. */
const paneOf = (name: Name) => page.locator('.desktop-content:not(.hidden)').getByTestId('panel-host').filter({ has: page.getByTestId('post-card').filter({ hasText: titleOf(name) }) });

async function putBackFrom(name: Name) {
  await paneOf(name).getByRole('button', { name: /Back to the side panel/ }).click();
  await expect(page.getByTestId('panel-host')).toHaveCount(0);
  await expect(iframe().contentFrame().getByRole('heading', { name: titleOf(name) })).toBeVisible({ timeout: 20_000 });
}

/** Takes the panel by its top, where no button is, and carries it a little: the drag every pane's title starts. */
async function pickUp() {
  const grab = await panel().getByTestId('notice-column-top').evaluate((el) => {
    const r = el.getBoundingClientRect();
    for (let y = r.top + 3; y < r.bottom - 2; y += 4) for (let x = r.left + 4; x < r.right - 4; x += 4) {
      const hit = document.elementFromPoint(x, y);
      if (hit && el.contains(hit) && !hit.closest('button, a, input')) return { x, y };
    }
    return null;
  });
  expect(grab, 'the panel\'s top has no spot to take it by').not.toBeNull();
  await page.mouse.move(grab!.x, grab!.y);
  await page.mouse.down();
  await page.mouse.move(grab!.x - 30, grab!.y + 12, { steps: 5 });
  await expect(page.getByTestId('process-drag-ghost')).toContainText(token);
}

/** Where `l` stands once it stands still: a dock put away comes out while something is carried, and moves the panes. */
async function still(l: Locator) {
  let last = '';
  await expect.poll(async () => {
    const now = JSON.stringify(await l.boundingBox());
    const same = now === last && now !== 'null';
    last = now;
    return same;
  }, { intervals: [200] }).toBe(true);
  return box(l);
}

test('the panel is dragged by its top onto a pane, and lands on the side it is let go at', async () => {
  await size(1900);
  await showPage('long');
  await pickUp();
  const at = await still(output());
  await page.mouse.move(at.x + at.width / 2, at.y + at.height - 12, { steps: 12 });
  await expect(page.getByTestId('pane-drop-preview')).toHaveAttribute('data-zone', 'bottom');
  expect(await page.evaluate(() => getSelection()?.toString() ?? ''), 'the drag selects text').toBe('');
  const label = await box(page.getByTestId('process-drag-ghost'));
  expect(label.y + label.height, 'the label at the pointer is cut off by the window').toBeLessThanOrEqual(HEIGHTS[1900]);
  await shoot('drag-to-pane');
  await page.mouse.up();
  await expect(panel()).toHaveCount(0);
  await expect(paneOf('long').locator('iframe').contentFrame().getByRole('heading', { name: titleOf('long') })).toBeVisible({ timeout: 20_000 });
  await expect.poll(async () => (await box(paneOf('long'))).y).toBeGreaterThan((await box(tile())).y + 20);
  await putBackFrom('long');
});

test('Esc while the panel is carried leaves it where it was, with the page it showed', async () => {
  await size(1900);
  await showPage('long');
  const before = await box(panel());
  await pickUp();
  const at = await still(output());
  await page.mouse.move(at.x + at.width / 2, at.y + at.height - 12, { steps: 8 });
  await expect(page.getByTestId('pane-drop-preview')).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('process-drag-ghost')).toHaveCount(0);
  await page.mouse.up();
  await expect(page.getByTestId('panel-host')).toHaveCount(0);
  await expect(iframe().contentFrame().getByRole('heading', { name: titleOf('long') })).toBeVisible();
  await expect.poll(async () => (await box(panel())).x).toBeCloseTo(before.x, 0);
});

test('the panel is dragged onto the console\'s own targets', async () => {
  await size(1900);
  await page.goto('/?auto-session');
  await page.locator('.desktop-content:not(.hidden)').getByRole('button', { name: 'Close (keeps running on the dock)' }).click();
  await expect(textarea(page)).toBeVisible();
  await showPage('long');
  await pickUp();
  const target = await still(page.getByTestId('drop-pane-right'));
  await page.mouse.move(target.x + target.width / 2, target.y + target.height / 2, { steps: 10 });
  await page.mouse.up();
  await expect(panel()).toHaveCount(0);
  await expect(paneOf('long').locator('iframe')).toBeVisible({ timeout: 20_000 });
  await putBackFrom('long');
  await page.locator('[data-testid="dock-card"]').first().click();
  await expect(tile()).toBeVisible({ timeout: 20_000 });
  // It is taken up again when it comes back, and has all it had.
  await hasItsLines('after it was on the dock');
});

test('the panel is dragged onto the dock, and its row in the list brings it out again', async () => {
  await size(1900);
  await showPage('long');
  await pickUp();
  const dock = await still(page.getByTestId('dock-sidebar'));
  await page.mouse.move(dock.x + dock.width / 2, dock.y + dock.height / 2, { steps: 12 });
  await expect(page.getByTestId('dock-sidebar')).toHaveAttribute('data-drop-target', 'true');
  await page.mouse.up();
  await expect(panel()).toHaveCount(0);
  await expect(page.locator('[data-testid="dock-card"][data-process-type="panel"]')).toHaveCount(1);
  await shoot('on-the-dock');
  await hasItsLines('after the panel went to the dock');
  await shoot('on-the-dock-then');
  await page.getByTestId('questions-queue-open').click();
  const row = panel().getByTestId('notice-column-row').filter({ hasText: titleOf('long') });
  const fold = panel().getByTestId('notice-column-fold');
  if (!(await row.isVisible()) && (await fold.isVisible())) await fold.click();
  await row.click();
  await expect(paneOf('long').locator('iframe')).toBeVisible({ timeout: 20_000 });
  await expect(page.locator('[data-testid="dock-card"][data-process-type="panel"]')).toHaveCount(0);
  await putBackFrom('long');
});

test('the panel is dragged onto another desktop\'s row, and is there', async () => {
  await size(1900);
  const [here, there] = await page.evaluate(async () => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string; createDesktop(): string; setActiveDesktop(id: string): void } };
    const from = desktopStore.activeDesktopId;
    const to = desktopStore.createDesktop();
    desktopStore.setActiveDesktop(from);
    return [from, to];
  });
  const row = (id: string) => page.locator(`[data-desktop-block="${id}"]`);
  await expect(row(there)).toBeVisible();
  await showPage('long');
  await pickUp();
  const at = await still(row(there));
  await page.mouse.move(at.x + at.width / 2, at.y + Math.min(at.height / 2, 14), { steps: 12 });
  await expect(page.getByTestId('process-drag-ghost')).toContainText('Release: move to');
  await page.mouse.up();
  await expect(panel()).toHaveCount(0);
  await expect(paneOf('long')).toHaveCount(0);
  const show = (id: string) => page.evaluate(async (to) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { setActiveDesktop(id: string): void } };
    desktopStore.setActiveDesktop(to);
  }, id);
  await show(there);
  await expect(paneOf('long').locator('iframe').contentFrame().getByRole('heading', { name: titleOf('long') })).toBeVisible({ timeout: 20_000 });
  await putBackFrom('long');
  await show(here);
  await expect(tile()).toBeVisible();
});

test('a clip of the drag', async ({ browser, baseURL }) => {
  test.skip(!process.env.PANEL_CLIP, 'made for people to look at');
  // A window of its own, so that the recording is the drag and nothing before it.
  await context.close();
  context = await browser.newContext({ baseURL, viewport: { width: 1140, height: 800 }, recordVideo: { dir: dir.file('clips'), size: { width: 1140, height: 800 } } });
  page = await context.newPage();
  await page.goto('/');
  await expect(tile()).toBeVisible({ timeout: 30_000 });
  await showPage('wide');
  const grip = await box(handle());
  const [x, y] = [grip.x + grip.width / 2, grip.y + 200];
  await page.mouse.move(x, y);
  await page.mouse.down();
  for (const to of [-200, 120, -60]) await page.mouse.move(x + to, y, { steps: 60 });
  await page.mouse.up();
  await page.waitForTimeout(800);
  const video = page.video();
  await page.close();
  const to = test.info().outputPath('drag.webm');
  copyFileSync(await video!.path(), to);
});
