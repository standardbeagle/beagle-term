// e2e: linux
/**
 * The page "All projects", from the sidebar's Projects list: on a desktop, a tablet and a phone, light and dark, every state it
 * has; what is cut off, what is too small to touch, what axe finds, and the way through it by keyboard.
 *
 * Needs only the frontend: the page's socket is answered with a fixed desktop and the invented scenes of plan-fixtures.ts.
 *
 * It makes the pictures too, into BEAGLE_E2E_UI_SWEEP_OUT. BEAGLE_PLAN_SCENE_FILE names a JSON file with one `PlanScene` to
 * draw in place of the invented ones; then only the pictures are made. Such a file and its pictures stay out of the repo.
 */
import { readFileSync } from 'node:fs';
import AxeBuilder from '@axe-core/playwright';
import { test, expect, type Browser, type Locator, type Page } from '@playwright/test';
import { answerPlan, NOW, scenes, type PlanScene, type SceneName } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { routeFixedHost, type FixedHost, type FixedTerminal } from '../fixtures/fixed-desktop';

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 180_000 });

const SIZES = [
  { name: 'desktop', width: 1500, height: 950, touch: false },
  { name: 'tablet', width: 1180, height: 820, touch: true },
  { name: 'phone', width: 390, height: 844, touch: true }
] as const;
type Size = (typeof SIZES)[number];

const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
const SCENE_FILE = process.env.BEAGLE_PLAN_SCENE_FILE;
const picture = async (page: Page, name: string) => { if (OUT) await page.screenshot({ path: `${OUT}/${name}.png` }); };

/** The scene's agents as terminals of the window, so the sidebar has the same projects. */
const terminalsOf = (scene: PlanScene): FixedTerminal[] => scene.overview.filter((h) => h.kind === 'local').flatMap((h) => h.result?.projects ?? []).flatMap((p) =>
  p.pieces.flatMap((x) => x.terminals.map((t) => ({
    id: t.processId, name: t.name, command: t.agent ?? 'claude',
    activity: { state: t.state, agent: t.agent, name: t.name, nameSource: 'title', title: x.title, commandLine: t.agent ?? 'claude', project: { key: p.key, name: p.name, branch: x.branch ?? 'main' } }
  }))));

class World {
  host: FixedHost;
  constructor(public page: Page, public size: Size, public scene: PlanScene, prefs: Record<string, string> = {}) {
    this.host = { terminals: terminalsOf(scene), seen: [], prefs: { 'sidebar.introSeen': 'true', 'rail.lensIntroSeen': 'true', ...prefs },
      replies: (type, payload) => (type.startsWith('plan:') ? answerPlan(this.scene, type, payload) : undefined) };
  }
  frame = () => this.page.getByTestId('plan-frame');
  press = (l: Locator) => (this.size.touch ? l.tap() : l.click());

  async openProjects() {
    const collapse = this.page.getByTestId('rail-collapse');
    await expect(collapse).toBeVisible({ timeout: 60_000 });
    if ((await collapse.getAttribute('aria-label')) === 'Expand sidebar') await this.press(collapse);
    await this.press(this.page.locator('nav.sidebar [data-lens="projects"]'));
    await expect(this.page.getByTestId('plan-nav')).toBeVisible();
  }
  async openPage() {
    await this.openProjects();
    await this.press(this.page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }));
    await expect(this.frame()).toBeVisible({ timeout: 30_000 });
  }
  /** Another answer from the hosts, read by the page's own "Read again". */
  async change(scene: PlanScene, sign: Locator) {
    this.scene = scene;
    await this.press(this.frame().getByRole('button', { name: 'Read again' }).first());
    await expect(sign).toBeVisible();
  }
}

async function open(browser: Browser, baseURL: string | undefined, size: Size, scene: PlanScene, run: (w: World) => Promise<void>, prefs?: Record<string, string>) {
  const context = await browser.newContext({
    baseURL, viewport: { width: size.width, height: size.height }, hasTouch: size.touch, isMobile: false, deviceScaleFactor: 2, locale: 'en-GB', timezoneId: 'UTC', reducedMotion: 'reduce'
  });
  try {
    const page = await context.newPage();
    const at = scene.overview.find((h) => h.result)?.result?.at;
    await page.clock.setFixedTime(SCENE_FILE && at ? at : NOW);
    const world = new World(page, size, scene, prefs);
    await routeFixedHost(page, world.host);
    await page.goto('/');
    await run(world);
  } finally {
    await context.close();
  }
}

/** What is wider than the page, or runs out of its own box without being meant to scroll or to end in "…". */
const overflowing = (frame: Locator) => frame.evaluate((el) => {
  const right = el.getBoundingClientRect().right + 1;
  return [...el.querySelectorAll<HTMLElement>('*')].filter((e) => {
    const r = e.getBoundingClientRect();
    if (r.width === 0 || r.height === 0 || e.closest('.plan-sr')) return false;
    // A bar may go on past the edge of its lane, which cuts it.
    let clipped = false;
    for (let a = e.parentElement; a && a !== el; a = a.parentElement) if (getComputedStyle(a).overflowX !== 'visible') { clipped = true; break; }
    const scrolls = e.scrollWidth > e.clientWidth + 1 && ['auto', 'scroll'].includes(getComputedStyle(e).overflowX);
    return scrolls || (!clipped && r.right > right);
  }).map((e) => `${e.tagName}.${e.className} ${e.textContent?.trim().slice(0, 40)}`);
});

const tooSmall = (root: Locator) => root.evaluate((el) => [...el.querySelectorAll<HTMLElement>('button')].filter((b) => {
  const r = b.getBoundingClientRect();
  return r.width > 0 && (r.height < 43.5 || r.width < 43.5);
}).map((b) => { const r = b.getBoundingClientRect(); return `${b.textContent?.trim().slice(0, 40)} ${Math.round(r.width)}x${Math.round(r.height)}`; }));

const faults = async (page: Page) => (await new AxeBuilder({ page }).include('[data-testid="plan-frame"]').analyze()).violations
  .map((v) => `${v.id}: ${v.nodes.map((n) => `${n.target} ${n.failureSummary?.split('\n')[1] ?? ''}`).join(' | ')}`);

if (SCENE_FILE) {
  for (const size of SIZES) for (const scheme of ['dark', 'light'] as const) {
    test(`pictures of the scene in the file: ${size.name}, ${scheme}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, JSON.parse(readFileSync(SCENE_FILE, 'utf8')) as PlanScene, async (w) => {
        await w.page.emulateMedia({ colorScheme: scheme });
        await w.openPage();
        await expect(w.frame().getByTestId('plan-say')).toBeVisible();
        await picture(w.page, `scene-${size.name}-${scheme}`);
      });
    });
  }
} else {
  const SIGNS: Array<[SceneName, (f: Locator) => Locator]> = [
    ['nothingWaits', (f) => f.getByText('No question, permission or sign-in waits for you')],
    ['hostAway', (f) => f.getByTestId('plan-say').getByText('does not answer.')],
    ['olderHost', (f) => f.getByText('needs a newer BeagleTerm').first()],
    ['oldData', (f) => f.getByTestId('plan-caution').getByText('last read')],
    ['firstRead', (f) => f.getByTestId('plan-caution').getByText('still being read')],
    ['longTitles', (f) => f.getByTestId('plan-say')],
    ['many', (f) => f.getByTestId('plan-resting').first()],
    ['noSources', (f) => f.getByRole('list', { name: 'Machines' }).getByText('laptop')],
    ['empty', (f) => f.getByText('No projects yet')]
  ];

  for (const size of SIZES) {
    test(`every state fits and can be used: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.normal(), async (w) => {
        const check = async (name: string) => {
          expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
          if (size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
        };
        await w.page.emulateMedia({ colorScheme: 'dark' });
        await w.openProjects();
        await expect(w.page.getByTestId('project-plan-line').first()).toBeVisible();
        await picture(w.page, `sidebar-${size.name}`);
        if (size.touch) expect(await tooSmall(w.page.getByTestId('plan-nav'))).toEqual([]);
        await w.press(w.page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }));
        await expect(w.frame().getByTestId('plan-piece').first()).toBeVisible({ timeout: 30_000 });
        // A sidebar that lay over the page is gone.
        if (size.name === 'phone') await expect(w.page.getByTestId('plan-nav')).toBeHidden();

        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          await check(`normal, ${scheme}`);
          expect(await faults(w.page), scheme).toEqual([]);
          await picture(w.page, `normal-${size.name}-${scheme}`);
        }
        await w.press(w.frame().getByTestId('plan-piece').nth(1));
        await expect(w.page.getByTestId('plan-detail')).toBeVisible();
        await check('detail');
        expect(await faults(w.page), 'detail').toEqual([]);
        await picture(w.page, `detail-${size.name}`);
        await w.press(w.page.getByRole('button', { name: 'Close the detail' }));

        await w.page.emulateMedia({ colorScheme: 'dark' });
        for (const [name, sign] of SIGNS) {
          await w.change(scenes[name](), sign(w.frame()));
          await check(name);
          await picture(w.page, `${name}-${size.name}`);
        }
      });
    });
  }

  test('all the way through by keyboard', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.normal(), async (w) => {
      const { page } = w;
      await w.openProjects();
      const entry = page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ });
      await entry.focus();
      await page.keyboard.press('Enter');
      await expect(w.frame().getByRole('heading', { name: 'All projects' })).toBeFocused();
      await expect(entry).toHaveAttribute('aria-current', 'page');
      const piece = w.frame().getByTestId('plan-piece').first();
      await expect(piece).toBeVisible();
      const met: string[] = [];
      for (let i = 0; i < 40 && !(await piece.evaluate((e) => e === document.activeElement)); i++) {
        await page.keyboard.press('Tab');
        met.push(await page.evaluate(() => document.activeElement?.textContent?.trim() ?? ''));
      }
      await expect(piece).toBeFocused();
      expect(met).toContain('Answer');
      expect(await piece.evaluate((e) => getComputedStyle(e).outlineStyle)).not.toBe('none');
      await page.keyboard.press('Enter');
      await expect(page.getByTestId('plan-detail')).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(page.getByTestId('plan-detail')).toHaveCount(0);
      await expect(piece).toBeFocused();
      await page.keyboard.press('Escape');
      await expect(w.frame()).toHaveCount(0);
    });
  });

  test('larger text: the page folds, and nothing is cut off', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.normal(), async (w) => {
      await w.openPage();
      await expect(w.frame().getByTestId('plan-piece').first()).toBeVisible();
      expect(await w.frame().evaluate((e) => parseFloat(getComputedStyle(e.querySelector('h3')!).fontSize))).toBeGreaterThan(20);
      expect(await overflowing(w.frame())).toEqual([]);
      await picture(w.page, 'large-text-desktop');
    }, { 'settings.font.uiSize': '24' });
  });
}
