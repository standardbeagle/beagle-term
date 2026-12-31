// e2e: linux and windows: runs bctl.exe there
/**
 * One act puts the question panel away (model `question-panel-close`, NoticeColumn). It used to stay open on the
 * finished item and need a second click on ×.
 *
 * One real terminal posts, with bctl and under a project of its own (a fresh folder, so nothing earlier runs left waits
 * beside them; the panel's next item is from the same project): a notice that is only to be read and a question. At a
 * desktop size and at a phone size (the terminal is started at a desktop size either way):
 *
 *   1. The question is answered while the notice waits: the panel moves to the notice instead of closing.
 *   2. × (at the phone size, one tap) or Esc closes the panel in one act, whatever waits, and dismisses nothing: the
 *      notice stays in the queue (panel-close.ts). Its card keeps its own Dismiss.
 *   3. A second question, alone, is answered: "All caught up", and the panel closes by itself.
 *   4. The notice the × closed over is still posted on its host: closing lost nothing.
 *
 * bctl is built from source (question-advance.spec.ts).
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';
import { clearQuestions, openFromMarker, putAllAway } from '../fixtures/questions';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const panelOf = (page: Page) => page.locator(`[data-testid="notice-column"]`);

/** The terminal's text (the inline PTY's xterm buffer). */
const terminalText = (page: Page) => page.locator(`${active} .inline-pty .xterm`).last().evaluate((el) => {
  const x = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!x) return '';
  const b = x.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('');
});

const SIZES = [
  { name: 'desktop', width: 1600, height: 900, placement: 'side', closeBy: 'escape' },
  { name: 'phone', width: 390, height: 844, placement: 'sheet', closeBy: 'tap' }
] as const;

test.describe('the question panel goes with one act', () => {
  test.setTimeout(240_000);
  let tmp: TestTempDir | undefined;
  test.afterEach(async ({ page }) => {
    // Its notice outlives the terminal, and would be on the lists of the next spec.
    await putAllAway(page).catch(() => {});
    await closeAllSessions().catch(() => {});
    // After the sessions: the bctl the terminal ran lives in it.
    try { tmp?.dispose(); } catch { /* a bctl still exiting holds it on Windows; the run's root goes with the run */ }
    tmp = undefined;
  });

  for (const size of SIZES) {
    test(`at a ${size.name} size: answer moves on, × or Esc closes and keeps the notice, the last answer closes it`, async ({ page }, testInfo) => {
      const token = randomUUID().slice(0, 6);
      tmp = testTempDir('qclose');
      const dir = tmp.path;
      const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
      execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
      const go2 = join(dir, 'go2');
      // A path, not a name: a name must already be registered on the host ("No such project on this host").
      const project = join(dir, `qclose-${token}`);
      mkdirSync(project);
      // A page: a plain notice is read by looking at its terminal for two seconds (InboxRule), so on a slow machine it
      // was gone from the queue before the answer had landed.
      const note = join(dir, 'note.html');
      writeFileSync(note, '<!doctype html><title>Note</title><p>Nothing to answer here.</p>');
      const shoot = (name: string) => page.screenshot({ path: testInfo.outputPath(`${size.name}-${name}.png`) });

      await page.setViewportSize({ width: 1600, height: 900 });
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      // A question an earlier spec left open would be the one the panel moves on to.
      await clearQuestions(page);

      const ctl = `& ${psQuote(bc)}`;
      const ask = (name: string) => `(${ctl} notice post --project ${psQuote(project)} --kind action --key ${token}-${name}`
        + ` --title ${psQuote(`Pick for ${name} ${token}?`)} --option ${psQuote('a=Alpha')} --option ${psQuote('b=Bravo')} --recommend a | Select-Object -First 1)`;
      const script = [
        `$u1 = (${ctl} notice post --project ${psQuote(project)} --kind update --key ${token}-read --title ${psQuote(`Read me ${token}`)} --html-file ${psQuote(note)} | Select-Object -First 1)`,
        `$q1 = ${ask('one')}`,
        // Said only when both went out: a refused post prints its error instead of an id.
        `if ($u1 -and $q1) { Write-Host 'asked-${token}' } else { Write-Host 'post-failed-${token}' }`,
        `Write-Host ('answer1-${token}=' + ((${ctl} notice wait $q1 --timeout 4m) -join '|'))`,
        // The second question waits for the test: posted any earlier, the panel would rightly move on to it.
        `while (-not (Test-Path ${psQuote(go2)})) { Start-Sleep -Milliseconds 200 }`,
        `$q2 = ${ask('two')}`,
        `if ($q2) { Write-Host 'asked2-${token}' } else { Write-Host 'post-failed-${token}' }`,
        `Write-Host ('answer2-${token}=' + ((${ctl} notice wait $q2 --timeout 4m) -join '|'))`,
        `Write-Host ('left-${token}=[' + ((${ctl} notice list --project ${psQuote(project)}) -join ';') + ']')`
      ].join('; ');
      const before = await processRows(page).count();
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processRows(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
      await expect.poll(() => terminalText(page), { timeout: 60_000, message: 'the posts never went out' }).toMatch(new RegExp(`(asked|post-failed)-${token}`));
      expect(await terminalText(page), 'bctl refused a post').toContain(`asked-${token}`);
      if (size.width !== 1600) await page.setViewportSize({ width: size.width, height: size.height });

      const panel = panelOf(page);
      const card = panel.getByTestId('post-card');
      const closeButton = panel.getByTestId('notice-column-close');
      try {
        // ---- 1. the question answered while the notice waits: the panel moves to the notice ----------------------------
        await openFromMarker(page, page.locator(active).getByTestId('post-marker').first(), `Pick for one ${token}?`);
        await expect(card).toContainText(`Pick for one ${token}?`, { timeout: 15_000 });
        await expect(panel).toHaveAttribute('data-placement', size.placement);
        await panel.getByTestId('post-send').click();
        await expect.poll(() => terminalText(page), { timeout: 20_000, message: 'the answer never reached the terminal' }).toContain(`answer1-${token}=a`);
        await expect(card, 'answering did not move on to the notice waiting').toContainText(`Read me ${token}`, { timeout: 10_000 });
        await expect(panel).toBeVisible();
        await shoot('moved-to-the-notice');

        // ---- 2. × or Esc closes the panel in one act and dismisses nothing --------------------------------------------
        await expect(card.getByRole('button', { name: 'Dismiss', exact: true }), 'the card lost its own Dismiss').toHaveCount(1);
        await expect(closeButton).toHaveAttribute('data-panel-close', '');
        if (size.closeBy === 'escape') {
          await panel.focus();
          await page.keyboard.press('Escape');
        } else {
          await closeButton.click();
        }
        await expect(panel, 'one act did not close the panel').toHaveCount(0, { timeout: 10_000 });

        // ---- 3. the last question answered: All caught up, then it goes by itself -------------------------------------
        // The notice has been read by now: a page nobody read would be what the panel moves on to.
        await page.evaluate(async (title) => {
          const { posts } = (await import('/src/lib/stores/posts.svelte.ts' as string)) as {
            posts: { inInbox: { title: string | null }[]; markRead(list: unknown[]): Promise<string | null> };
          };
          const refused = await posts.markRead(posts.inInbox.filter((p) => p.title === title));
          if (refused) throw new Error(refused);
        }, `Read me ${token}`);
        writeFileSync(go2, '');
        await expect.poll(() => terminalText(page), { timeout: 30_000 }).toContain(`asked2-${token}`);
        expect(await terminalText(page), 'bctl refused the second question').not.toContain(`post-failed-${token}`);
        // The way to the terminal shows what it asks, though the terminal is in front already (terminal-press-shows-question).
        if (size.name === 'desktop') await processRows(page).last().click();
        else await openFromMarker(page, page.locator(active).getByTestId('post-marker').first(), `Pick for two ${token}?`);
        await expect(card, 'the press on the terminal did not show its question').toContainText(`Pick for two ${token}?`, { timeout: 15_000 });
        await panel.getByTestId('post-send').click();
        await expect(panel.getByTestId('notice-column-caught-up')).toBeVisible({ timeout: 15_000 });
        await expect(panel, 'the panel stayed open after the last answer').toHaveCount(0, { timeout: 10_000 });

        // ---- 4. the notice the × closed over is still posted: closing lost nothing ---------------------------------
        await expect.poll(() => terminalText(page), { timeout: 30_000 }).toMatch(new RegExp(`left-${token}=\\[[^\\]]*\\]`));
        const left = /left-[0-9a-f]+=\[([^\]]*)\]/.exec(await terminalText(page))?.[1] ?? '';
        expect(left, 'closing the panel dismissed the notice').toContain(`Read me ${token}`);
      } catch (error) {
        await shoot('failure').catch(() => {});
        console.log(`[question-panel-close] terminal:\n${(await terminalText(page).catch(() => '')).slice(-2000)}`);
        throw error;
      } finally {
        if (!existsSync(go2)) writeFileSync(go2, '');
      }
    });
  }
});
