// e2e: windows: not yet tried on Linux
/**
 * One question open in two windows (docs/features/surfaces.md, "First answer wins"): a program in a terminal asks
 * (`bctl surface ask`), and the user presses a different button in each window, before either window heard of the other's
 * press. The program hears one answer, and both windows show that one.
 *
 * Both answers are held between the window and the backend until the second is pressed, then let go together, so each was
 * given to a question that was still open. Each order of two answers is in the model
 * (tests/Statewalk/models/answer-twice-race.kdl); only this shows two pages and the program together.
 */
import { test, expect, type Page, type WebSocketRoute } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, desktopSidebar, isWindows, textarea, waitForSession } from '../fixtures';
import { clearQuestions } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const readText = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^\uFEFF/, '').trim() : '');

let dir = '';
let bctl = '';

test.beforeAll(() => {
  test.setTimeout(240_000);
  dir = mkdtempSync(join(e2eTmpdir(), 'beagle-one-answer-'));
  bctl = join(dir, isWindows ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe' });
});

// Its folder is the run's own temp, which the runner clears.
test.afterAll(() => closeAllSessions());

test('two windows answer one question at once: the program hears one, and both windows show it', async ({ page, context }) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 8);
  const id = `one-${token}`;
  const [answer, more, done] = ['answer.txt', 'more.txt', 'done.txt'].map((f) => join(dir, f));

  /** The answers on their way out of each window, until both are there. */
  const pressed: Array<() => void> = [];
  const holdAnswers = (p: Page) => p.routeWebSocket(/\/ws$/, (ws: WebSocketRoute) => {
    const server = ws.connectToServer();
    server.onMessage((m) => ws.send(m));
    ws.onMessage((m) => {
      const type = (() => { try { return (JSON.parse(String(m)) as { type?: string }).type; } catch { return undefined; } })();
      if (type === 'post:answer' || type === 'surface:action') pressed.push(() => server.send(m));
      else server.send(m);
    });
  });

  await closeAllSessions();
  await holdAnswers(page);
  await waitForSession(page, '/?auto-session');
  // One left by an earlier spec would take the column over once this one is answered.
  await clearQuestions(page);

  // After the answer, the program asks whether anything else was pressed on what it shows.
  const script = `$id = '${id}'; $bc = ${psQuote(bctl)}; `
    + `& $bc surface ask $id 'Ship the build ${token}?' --title 'Ship ${token}' --choice 'ship=Ship it' --choice 'hold=Hold it' --wait 180 | Set-Content ${psQuote(answer)}; `
    + `& $bc surface wait --wait 5 | Set-Content ${psQuote(more)}; 'done' | Set-Content ${psQuote(done)}`;
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');

  const column = (p: Page) => p.locator(`${active} [data-testid="notice-column"]`);
  const card = (p: Page) => column(p).locator(`[data-testid="surface-${id}"]`);
  const openQuestion = async (p: Page) => {
    const inbox = desktopSidebar(p).locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
    await expect(inbox).toBeVisible({ timeout: 30_000 });
    if ((await inbox.getAttribute('aria-selected')) !== 'true') await inbox.click();
    const row = desktopSidebar(p).locator(`[data-testid="inbox-needs"] [data-inbox-key$=":${id}"]`);
    await expect(row, 'the question never reached this window').toBeVisible({ timeout: 60_000 });
    await row.click();
    await expect(card(p)).toContainText(`Ship the build ${token}?`, { timeout: 15_000 });
  };
  await openQuestion(page);
  // The user opens another window while the question stands in this one.
  const other = await context.newPage();
  await holdAnswers(other);
  await other.goto('/');
  await openQuestion(other);

  await card(page).getByRole('button', { name: 'Ship it' }).click();
  await expect.poll(() => pressed.length, { message: 'the first window sent no answer' }).toBe(1);
  await card(other).getByRole('button', { name: 'Hold it' }).click();
  await expect.poll(() => pressed.length, { message: 'the second window sent no answer' }).toBe(2);
  // An answered question with none after it closes its panel within seconds, so both are watched from the start.
  const shown = Promise.all([page, other].map((p) => column(p).getByTestId('post-answered').textContent({ timeout: 60_000 })));
  shown.catch(() => {}); // reported below, where it is awaited
  for (const send of pressed) send();

  await expect.poll(() => readText(answer), { timeout: 60_000, message: 'no answer reached the program' }).toMatch(/^(ship|hold)$/);
  const said = readText(answer) === 'ship' ? 'Ship it' : 'Hold it';
  for (const line of await shown) expect(line, 'a window shows another answer than the program heard').toContain(said);
  for (const p of [page, other]) {
    await expect(card(p).getByRole('button', { name: /Ship it|Hold it/ })).toHaveCount(0);
    await expect(column(p).getByRole('alert')).toHaveCount(0);
  }
  await expect.poll(() => readText(done), { timeout: 60_000, message: 'the program did not finish' }).toBe('done');
  expect(readText(more), 'the program heard a second answer').not.toMatch(/ship|hold/);
});
