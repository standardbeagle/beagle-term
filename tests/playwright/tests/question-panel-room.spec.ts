// e2e: linux
/**
 * What an interview gets of the question panel, at the window sizes people have: a laptop at 1280×720, tablets both ways
 * round, and a window as narrow as a phone. The panel's fixed rows and the interview's own footer leave the questions
 * most of its height, the terminal keeps rows of its own, and nothing the keyboard reaches ends up behind the footer.
 */
import { test, expect, type Locator, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { closeAllSessions, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { testTempDir } from '../fixtures/temp';
import { clearQuestions, dismissQuestions } from '../fixtures/questions';

const active = '.desktop-content:not(.hidden)';
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

const SIZES = [
  { name: 'laptop', width: 1280, height: 720 },
  { name: 'laptop-wide', width: 1366, height: 768 },
  { name: 'tablet-landscape', width: 1024, height: 768 },
  { name: 'tablet-landscape-large', width: 1180, height: 820 },
  { name: 'tablet-portrait', width: 768, height: 1024 },
  { name: 'tablet-portrait-large', width: 820, height: 1180 },
  { name: 'phone', width: 390, height: 844 },
];

/** What is on screen of the questions: the panel's scrolling part, less the footer that stays at its bottom. */
async function roomOf(panel: Locator) {
  return panel.evaluate((el) => {
    const rect = (sel: string) => el.querySelector(sel)!.getBoundingClientRect();
    const scroll = rect('.post-card > .scroll');
    const footer = rect('[data-testid="interview"] footer');
    const first = rect('[data-testid="interview"] .questions');
    const whole = el.getBoundingClientRect();
    const tiles = el.parentElement!.querySelector('.desktop-main')!.getBoundingClientRect();
    const bottom = Math.min(scroll.bottom, footer.top);
    return {
      placement: el.getAttribute('data-placement'),
      panel: Math.round(whole.height),
      questions: Math.round(bottom - scroll.top),
      atFirst: Math.round(bottom - Math.max(scroll.top, first.top)),
      tiles: `${Math.round(tiles.width)}x${Math.round(tiles.height)}`,
      tilesWidth: tiles.width, tilesHeight: tiles.height,
      sendVisible: footer.bottom <= scroll.bottom + 1 && footer.top >= scroll.top
    };
  });
}

test.describe('the room an interview has in the question panel', () => {
  test.setTimeout(240_000);

  test('questions get most of the panel at every size, and nothing in reach of the keyboard is behind the footer', async ({ page }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = testTempDir('panel-room');
    const bctl = buildBctl();
    const round = dir.file('round.json');
    writeFileSync(round, JSON.stringify([
      { id: 'store', title: `Where does the importer keep its log ${token}?`, kind: 'choice',
        options: [{ id: 'sqlite', label: 'SQLite', recommended: true, description: 'Nothing to install' }, { id: 'files', label: 'Files', description: 'Easy to read by hand' }] },
      { id: 'scope', title: 'What belongs in the first version?', kind: 'buckets', buckets: ['Must', "Won't"],
        options: [{ id: 'auth', label: 'Login' }, { id: 'export', label: 'Export' }, { id: 'import', label: 'Import' }] },
      { id: 'name', title: 'What is it called?', kind: 'text', body: 'The [list of names](https://example.com/names) in use.' },
      { id: 'later', title: 'What comes later?', kind: 'text' }
    ]));
    try {
      await page.setViewportSize({ width: 1280, height: 720 });
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await clearQuestions(page);
      const before = await processRows(page).count();
      const script = `Get-Content ${psQuote(round)} -Raw | & ${psQuote(bctl)} interview ask iv-${token} --title 'Importer ${token}' `
        + `--intro 'Four things to settle before the importer can go on.' --questions - --wait 200`;
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processRows(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
      await page.locator(active).getByTestId('post-marker').first().click({ timeout: 45_000 });
      const panel = page.locator(`${active} [data-testid="notice-column"]`);
      const iv = panel.getByTestId('interview');
      await expect(iv.locator('section[data-question]')).toHaveCount(4, { timeout: 30_000 });
      await expect(iv.locator('.questions a[href]')).toHaveCount(1);

      const faults: string[] = [];
      for (const { name, width, height } of SIZES) {
        await page.setViewportSize({ width, height });
        await page.waitForTimeout(400);
        await panel.locator('.post-card > .scroll').evaluate((el) => (el.scrollTop = 0));
        const room = await roomOf(panel);
        console.log(`[panel-room] ${name} ${width}x${height} ${JSON.stringify(room)}`);
        await page.screenshot({ path: testInfo.outputPath(`${name}.png`) });
        if (room.questions < room.panel * 0.5) faults.push(`${name}: the questions have ${room.questions} of the panel's ${room.panel} px`);
        if (room.questions < 200) faults.push(`${name}: the questions have only ${room.questions} px`);
        if (!room.sendVisible) faults.push(`${name}: the footer with Send is not in view`);
        if (room.tilesHeight < 150) faults.push(`${name}: the terminal has only ${room.tilesHeight} px`);

        // Every control of the questions, as Tab reaches it: wholly above the footer.
        const hidden = await iv.evaluate(async (el) => {
          const out: string[] = [];
          const footer = el.querySelector('footer')!;
          const scroll = el.closest('.scroll')!.getBoundingClientRect();
          for (const c of el.querySelectorAll<HTMLElement>('.questions button:not(:disabled), .questions textarea, .questions input, .questions select, .questions a[href], .questions [tabindex="0"]')) {
            if (!c.offsetParent) continue;
            c.focus();
            await new Promise((r) => requestAnimationFrame(r));
            const [b, f] = [c.getBoundingClientRect(), footer.getBoundingClientRect()];
            // One higher than the room itself cannot fit; everything else must, above the footer and below the top.
            const by = Math.max(b.bottom - f.top, scroll.top - b.top);
            if (b.height <= f.top - scroll.top && by > 0.5) out.push(`${c.tagName} "${(c.textContent || c.getAttribute('aria-label') || '').trim().slice(0, 30)}" by ${Math.round(by)} px`);
          }
          return out;
        });
        if (hidden.length) faults.push(`${name}: behind the footer when focused: ${hidden.join('; ')}`);
      }

      // The last size is the narrow one. The first word typed brings "Send what I've answered", and with it a higher
      // footer: not over the field. And a press on a field half behind the footer leaves everything where it is.
      const name = iv.locator('section[data-question="name"]').locator('textarea, input').first();
      const overName = () => name.evaluate((el) => el.getBoundingClientRect().bottom
        - el.closest('[data-testid="interview"]')!.querySelector('footer')!.getBoundingClientRect().top);
      const low = await iv.locator('footer').evaluate((el) => (el as HTMLElement).offsetHeight);
      await iv.locator('section[data-question="scope"] input, section[data-question="scope"] textarea').last().focus();
      while (!(await name.evaluate((el) => el === document.activeElement))) await page.keyboard.press('Tab');
      await page.keyboard.type('Importer');
      await expect(iv.getByRole('button', { name: "Send what I've answered" })).toBeVisible();
      expect(await iv.locator('footer').evaluate((el) => (el as HTMLElement).offsetHeight), 'the footer did not grow: this proves nothing').toBeGreaterThan(low);
      await expect.poll(overName, { message: `the field typed in is behind the footer (${low} px before)`, timeout: 3_000 }).toBeLessThanOrEqual(0.5);

      await page.locator(`${active} .command-input textarea`).focus();
      const scroller = panel.locator('.post-card > .scroll');
      await scroller.evaluate((el, by) => (el.scrollTop += by), -(await name.evaluate((el) => el.getBoundingClientRect().height)) + 8);
      const [at, box] = [await scroller.evaluate((el) => el.scrollTop), (await name.boundingBox())!];
      await page.mouse.click(box.x + 20, box.y + 4);
      expect(await name.evaluate((el) => el === document.activeElement), 'the press did not reach the field').toBe(true);
      expect(await scroller.evaluate((el) => el.scrollTop), 'the press moved the questions').toBe(at);
      // Out of the panel after that press, and back in with Shift+Tab from what follows the questions.
      await iv.locator('footer button:not(:disabled)').first().evaluate((el) => (el as HTMLElement).focus());
      const later = iv.locator('section[data-question="later"]').locator('textarea, input').last();
      await scroller.evaluate((el) => (el.scrollTop = 0));
      while (!(await later.evaluate((el) => el === document.activeElement))) await page.keyboard.press('Shift+Tab');
      expect(await later.evaluate((el) => el.getBoundingClientRect().bottom
        - el.closest('[data-testid="interview"]')!.querySelector('footer')!.getBoundingClientRect().top), 'Tab after a press stopped behind the footer').toBeLessThanOrEqual(0.5);
      expect(faults, faults.join('\n')).toEqual([]);
    } finally {
      await page.setViewportSize({ width: 1280, height: 720 }).catch(() => {});
      await dismissQuestions(page).catch(() => {});
      await closeAllSessions().catch(() => {});
      dir.dispose();
    }
  });
});
