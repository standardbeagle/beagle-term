/**
 * The planning pages (sidebar, Projects) in a browser test: a window with a fixed desktop whose hosts answer with one of the
 * invented scenes of plan-fixtures.ts, and what every one of these pages is checked for.
 */
import AxeBuilder from '@axe-core/playwright';
import { expect, type Browser, type Locator, type Page } from '@playwright/test';
import { answerPlan, NOW, summaryFor, summaryOf, type PlanScene } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { routeFixedHost, type FixedHost, type FixedTerminal } from './fixed-desktop';

export const SIZES = [
  { name: 'desktop', width: 1500, height: 950, touch: false },
  { name: 'tablet', width: 1180, height: 820, touch: true },
  { name: 'phone', width: 390, height: 844, touch: true }
] as const;
export type Size = (typeof SIZES)[number];

const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
export const SCENE_FILE = process.env.BEAGLE_PLAN_SCENE_FILE;
export const picture = async (page: Page, name: string) => { if (OUT) await page.screenshot({ path: `${OUT}/${name}.png` }); };

/** The window is connected to this computer: whose backlog it lists, and through which id. */
const HERE = { sessionManagerId: 'host:local', connectionKey: 'local', hostLabel: 'workbench', connectionKind: 'local', epoch: 1 };

/** The scene's agents as terminals of the window, so the sidebar has the same projects. */
const terminalsOf = (scene: PlanScene): FixedTerminal[] => scene.overview.filter((h) => h.kind === 'local').flatMap((h) => h.result?.projects ?? []).flatMap((p) =>
  p.pieces.flatMap((x) => x.terminals.map((t) => ({
    id: t.processId, name: t.name, command: t.agent ?? 'claude',
    activity: { state: t.state, agent: t.agent, name: t.name, nameSource: 'title', title: x.title, commandLine: t.agent ?? 'claude', project: { key: p.key, name: p.name, branch: x.branch ?? 'main' } }
  }))));

export class World {
  host: FixedHost;
  constructor(public page: Page, public size: Size, public scene: PlanScene, prefs: Record<string, string> = {}) {
    this.host = { terminals: terminalsOf(scene), seen: [], prefs: { 'sidebar.introSeen': 'true', 'rail.lensIntroSeen': 'true', ...prefs },
      replies: (type, payload) => (type === 'host:links' ? { links: [HERE] } : type === 'project:list' ? this.scene.registered : type === 'backlog:start' ? {} : type === 'post:list' && this.scene.posts ? { posts: this.scene.posts } : type.startsWith('plan:') || type.startsWith('goal:') || type === 'piece:correct' || (type === 'backlog:list' && this.scene.listed) ? answerPlan(this.scene, type, payload) : type === 'project:summary' ? summaryFor(summaryOf(this.scene), payload) : undefined) };
  }
  frame = () => this.page.getByTestId('plan-frame');
  press = (l: Locator) => (this.size.touch ? l.tap() : l.click());

  async openProjects() {
    const collapse = this.page.getByTestId('rail-collapse');
    await expect(collapse).toBeVisible({ timeout: 60_000 });
    if ((await collapse.getAttribute('aria-label')) === 'Expand sidebar') await this.press(collapse);
    await this.press(this.page.locator('nav.sidebar [data-lens="projects"]'));
    await expect(this.page.getByTestId('plan-nav')).toBeVisible();
    // The desktops come some seconds after the connection; until then the sidebar has no project of its own.
    await expect(this.page.getByTestId('sidebar-desktops-empty')).toHaveCount(0, { timeout: 30_000 });
  }
  async openPage() {
    await this.openProjects();
    await this.press(this.page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }));
    await expect(this.frame()).toBeVisible({ timeout: 30_000 });
  }
  /** A tab of the project page. */
  async openTab(id: string) {
    const tab = this.frame().locator(`[role="tab"][data-tab="${id}"]`);
    await this.press(tab);
    await expect(tab).toHaveAttribute('aria-selected', 'true');
  }
  /** Another answer from the hosts, read by the page's own "Read again". */
  async change(scene: PlanScene, sign: Locator) {
    this.scene = scene;
    await this.press(this.frame().getByRole('button', { name: 'Read again' }).first());
    await expect(sign).toBeVisible();
  }
}

export async function open(browser: Browser, baseURL: string | undefined, size: Size, scene: PlanScene, run: (w: World) => Promise<void>, prefs?: Record<string, string>, path = '/') {
  const context = await browser.newContext({
    baseURL, viewport: { width: size.width, height: size.height }, hasTouch: size.touch, isMobile: false, deviceScaleFactor: 2, locale: 'en-US', timezoneId: 'UTC', reducedMotion: 'reduce'
  });
  try {
    const page = await context.newPage();
    const at = scene.overview.find((h) => h.result)?.result?.at;
    await page.clock.setFixedTime(SCENE_FILE && at ? at : NOW);
    const world = new World(page, size, scene, prefs);
    await routeFixedHost(page, world.host);
    await page.goto(path);
    await run(world);
  } finally {
    await context.close();
  }
}

/** What is wider than the page, runs out of its own box without being meant to scroll or to end in "…", or lies over the text beside it. */
export const overflowing = (frame: Locator) => frame.evaluate((el) => {
  const right = el.getBoundingClientRect().right + 1;
  return [...el.querySelectorAll<HTMLElement>('*')].filter((e) => {
    const r = e.getBoundingClientRect();
    if (r.width === 0 || r.height === 0 || e.closest('.plan-sr')) return false;
    // A bar may go on past the edge of its lane, which cuts it.
    let clipped = false;
    for (let a = e.parentElement; a && a !== el; a = a.parentElement) if (getComputedStyle(a).overflowX !== 'visible') { clipped = true; break; }
    // More tabs than fit scroll; the one that is open, and what needs the user, stay in sight.
    const scrolls = e.getAttribute('role') !== 'tablist' && e.scrollWidth > e.clientWidth + 1 && ['auto', 'scroll'].includes(getComputedStyle(e).overflowX);
    // Buttons kept at the right of their column run out of it at the left.
    const covers = e.parentElement?.classList.contains('acts') && r.left < e.parentElement.getBoundingClientRect().left - 1;
    return scrolls || covers || (!clipped && r.right > right);
  }).map((e) => `${e.tagName}.${e.className} ${e.textContent?.trim().slice(0, 40)}`);
});

export const tooSmall = (root: Locator) => root.evaluate((el) => [...el.querySelectorAll<HTMLElement>('button, select')].filter((b) => {
  const r = b.getBoundingClientRect();
  return r.width > 0 && (r.height < 43.5 || r.width < 43.5);
}).map((b) => { const r = b.getBoundingClientRect(); return `${b.textContent?.trim().slice(0, 40)} ${Math.round(r.width)}x${Math.round(r.height)}`; }));

/** Times on a 24-hour clock, where the page's own language has AM and PM. */
const on24Hours = async (page: Page) => (await page.locator('body').innerText()).match(/.{0,20}\b(?:00|1[3-9]|2[0-3]):[0-5]\d\b.{0,10}/g) ?? [];

export const faults = async (page: Page) => [
  ...(await new AxeBuilder({ page }).include('[data-testid="plan-frame"]').analyze()).violations
    .map((v) => `${v.id}: ${v.nodes.map((n) => `${n.target} ${n.failureSummary?.split('\n')[1] ?? ''}`).join(' | ')}`),
  ...(await on24Hours(page)).map((t) => `24-hour time: ${t}`)
];
