// e2e: linux
/**
 * Every question BeagleTerm shows ends with an open field for the user's own words, also when the asker did not ask for
 * one (docs/features/surfaces.md): what is written reaches the program with the option chosen, or alone. In a narrow
 * window and on the phone, for each of the three ways a program asks: a notice, a document to approve, an interview.
 */
import { test, expect, devices, type Locator, type Page } from '@playwright/test';
import { existsSync, readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { openFromMarker, putAllAway } from '../fixtures/questions';
import { testTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const read = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^\uFEFF/, '') : '');
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

test('a question ends with a field for the user\'s own words, in the window and on the phone', async ({ page, browser, baseURL }, testInfo) => {
  test.setTimeout(300_000);
  const token = randomUUID().slice(0, 8);
  const dir = testTempDir('own-words');
  const bctl = psQuote(buildBctl());
  const shoot = (p: Page, name: string) => p.screenshot({ path: testInfo.outputPath(`${name}.png`) });
  await page.setViewportSize({ width: 960, height: 1040 });
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });

  /** Runs a command that asks in a terminal of its own; what it printed is read back. */
  const ask = async (name: string, command: string) => {
    const [out, done] = [dir.file(`${name}.txt`), dir.file(`${name}.done`)];
    // The tile before this one has the whole width: back to the shell, whose command bar starts the next.
    await expect(async () => {
      if (!(await textarea(page).isVisible())) await processRows(page).first().click();
      await expect(textarea(page)).toBeVisible({ timeout: 1_000 });
    }).toPass({ timeout: 20_000 });
    const before = await processRows(page).count();
    const script = `$bc = ${bctl}; ${command} | Set-Content ${psQuote(out)}; 'done' | Set-Content ${psQuote(done)}`;
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await expect.poll(() => processRows(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
    return async () => {
      await expect.poll(() => read(done).trim(), { timeout: 30_000, message: `${name}: the program heard no answer` }).toBe('done');
      return read(out).trim().split(/\r?\n/);
    };
  };
  const column = page.locator(`[data-testid="notice-column"]`);
  const openInWindow = async (title: string) => {
    await openFromMarker(page, page.locator(`${active} [data-testid="post-marker"]:visible`).last(), title);
    await expect(column).toContainText(title, { timeout: 15_000 });
  };
  const onPhone = (title: string) => phone.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: title });
  /**
   * The phone lists the question, and nothing else: the one before went with its answer, its terminal's wait too. A tap
   * within HOLD_MS (question-hold) of a list that changed by itself is dropped on purpose, so the tap comes after that.
   */
  const settled = async (row: Locator) => {
    await expect(row).toBeVisible({ timeout: 45_000 });
    await expect(phone.getByTestId('mobile-section-needs').getByTestId('mobile-row')).toHaveCount(1);
    await phone.waitForTimeout(800);
  };
  const notice = (title: string) => `$id = & $bc notice post --title ${psQuote(title)} --option 'ship=Ship it' --option 'hold=Hold it' --recommend ship; & $bc notice wait $id --free-text --timeout 200s`;
  const review = (id: string, title: string) => `& $bc surface ask ${id} 'The plan has three steps.' --title ${psQuote(title)} --comment --wait 200`;

  try {
    // A notice in the window: nothing is chosen for the user, and an option chosen after the first word keeps the words.
    let heard = await ask('notice', notice(`Ship ${token}?`));
    await openInWindow(`Ship ${token}?`);
    const words = column.locator('[data-testid="post-round-text"], [data-testid="post-text"]').first();
    await expect(words).toBeVisible();
    await words.fill('after lunch');
    await expect(column.getByRole('radio', { name: /Ship it/ })).toHaveAttribute('aria-checked', 'false');
    await column.getByRole('radio', { name: /Hold it/ }).click();
    await expect(words).toHaveValue('after lunch');
    await expect(column.getByTestId('optional-mark')).toBeVisible();
    await expect(column.getByRole('button', { name: /^(Answer|Send)/ })).toBeEnabled(); // the picture is of the button as it is pressed
    await shoot(page, 'window-notice');
    await column.getByRole('button', { name: /^(Answer|Send)/ }).click();
    expect((await heard()).slice(-2)).toEqual(['hold', 'after lunch']);

    // And a notice on the phone: the same options and words, sized for a thumb.
    heard = await ask('phone', notice(`Deploy ${token}?`));
    const asked = onPhone(`Deploy ${token}?`);
    await settled(asked);
    await expect(asked.locator('[aria-checked="true"]')).toHaveCount(0);
    await asked.getByTestId('post-round-text').fill('not on a Friday');
    await asked.getByRole('radio', { name: /Hold it/ }).tap();
    for (const box of await asked.locator('button, textarea').all()) expect((await box.boundingBox())!.height).toBeGreaterThanOrEqual(44);
    await expect(asked.getByTestId('optional-mark')).toBeVisible();
    await expect(asked.getByTestId('mobile-round-send')).toBeEnabled();
    await shoot(phone, 'phone-notice');
    await asked.getByTestId('mobile-round-send').tap();
    expect((await heard()).slice(-2)).toEqual(['hold', 'not on a Friday']);

    // The same from the phone's side: a document to approve, with words beside the button, then words alone.
    heard = await ask('review', review(`rev-${token}`, `Review ${token}`));
    const row = onPhone(`Review ${token}`);
    await settled(row);
    await expect(row.getByRole('button', { name: 'Send only my words' })).toHaveCount(0);
    await row.getByTestId('mobile-own-words').fill('drop step two');
    await expect(row.getByRole('button', { name: 'Send only my words' })).toBeVisible();
    await shoot(phone, 'phone-review');
    await row.getByRole('button', { name: 'Approve' }).tap();
    expect(await heard()).toEqual(['approve', 'drop step two']);

    heard = await ask('alone', review(`alone-${token}`, `Alone ${token}`));
    await openInWindow(`Alone ${token}`);
    await expect(column.getByRole('button', { name: 'Send only my words' })).toHaveCount(0);
    await column.getByRole('textbox').last().fill('neither, ask me tomorrow');
    await shoot(page, 'window-review');
    await column.getByRole('button', { name: 'Send only my words' }).click();
    expect(await heard()).toEqual(['own-words', 'neither, ask me tomorrow']);

    // An interview's round ends with one, and it can go alone.
    const round = JSON.stringify([{ id: 'store', title: 'Where does it keep its log?', kind: 'choice', options: [{ id: 'db', label: 'SQLite' }, { id: 'files', label: 'Files' }] }]);
    heard = await ask('interview', `${psQuote(round)} | & $bc interview ask iv-${token} --title 'Importer ${token}' --questions - --wait 200`);
    await openInWindow(`Importer ${token}`);
    const last = column.getByTestId('interview-own-words');
    await last.scrollIntoViewIfNeeded();
    await last.fill('it needs no log');
    await shoot(page, 'window-interview');
    await column.getByRole('button', { name: 'Send only my words' }).click();
    expect((await heard()).join('\n')).toContain('it needs no log');

    // "Anything else?" as the asker's last question is that field, marked Optional: the round goes without it, and the
    // program hears it was left empty.
    const more = JSON.stringify([...JSON.parse(round), { id: 'more', title: 'Anything else?', kind: 'text' }]);
    heard = await ask('optional', `${psQuote(more)} | & $bc interview ask io-${token} --title 'Optional ${token}' --questions - --wait 200`);
    await openInWindow(`Optional ${token}`);
    await expect(column.locator('section.q')).toHaveCount(1);
    await expect(column.locator('.own-words').getByTestId('optional-mark')).toHaveText('Optional');
    await expect(column.getByTestId('interview-count')).toHaveText('0 of 1 answered');
    await column.getByText('SQLite', { exact: true }).click();
    await expect(column.getByTestId('interview-count')).toHaveText('1 of 1 answered');
    await shoot(page, 'window-optional');
    await column.getByRole('button', { name: 'Send answers' }).click();
    expect((await heard()).join('\n')).toContain('left empty');

    heard = await ask('optional-phone', `${psQuote(more)} | & $bc interview ask oq-${token} --title 'Phoned ${token}' --questions - --wait 200`);
    const optional = onPhone(`Phoned ${token}`);
    await settled(optional);
    await expect(optional.getByTestId('interview')).toBeVisible();
    await expect(optional.locator('.own-words').getByTestId('optional-mark')).toBeVisible();
    // An option of one line is no taller than a thumb needs, and the note's hint is not cut off.
    expect((await optional.locator('.opt').first().boundingBox())!.height).toBeLessThanOrEqual(48);
    const cut = await optional.locator('textarea.note').evaluate((el: HTMLTextAreaElement) => {
      el.value = el.placeholder;
      const over = el.scrollHeight - el.clientHeight;
      el.value = '';
      return over;
    });
    expect(cut).toBeLessThanOrEqual(0);
    await optional.getByText('Files', { exact: true }).tap();
    await shoot(phone, 'phone-optional');
    await optional.getByRole('button', { name: 'Send answers' }).scrollIntoViewIfNeeded();
    await shoot(phone, 'phone-optional-end');
    await optional.getByRole('button', { name: 'Send answers' }).tap();
    expect((await heard()).join('\n')).toContain('left empty');

    // The same round on the phone, chosen with a thumb.
    heard = await ask('interview-phone', `${psQuote(round)} | & $bc interview ask ip-${token} --title 'Exporter ${token}' --questions - --wait 200`);
    const onIt = onPhone(`Exporter ${token}`);
    await settled(onIt);
    await expect(onIt.getByTestId('interview')).toBeVisible();
    await onIt.getByText('Files', { exact: true }).tap();
    await onIt.getByTestId('interview-own-words').fill('one file a day');
    for (const b of await onIt.locator('button:visible, textarea:visible').all()) expect((await b.boundingBox())!.height).toBeGreaterThanOrEqual(44);
    await shoot(phone, 'phone-interview');
    await onIt.getByRole('button', { name: 'Send answers' }).tap();
    const said = (await heard()).join('\n');
    expect(said).toContain('one file a day');
    expect(said).toContain('Files');
  } finally {
    await context.close();
    await page.setViewportSize({ width: 1280, height: 720 }).catch(() => {});
    // What was answered stays to be read, and the panel with it would take its room from the next spec's terminals.
    await putAllAway(page).catch(() => {});
    await closeAllSessions().catch(() => {});
    dir.dispose();
  }
});
