// e2e: linux
/**
 * Files on the answer to a question (docs/design/file-transfer.md, section 5): a program in a terminal asks (`bctl surface ask` and
 * `bctl interview ask`), the user drops, pastes and chooses files on the question, and the waiting command is told where they are.
 *
 * A real OS drag or clipboard cannot be scripted, so a drop and a paste are the DOM events the browser would send. What
 * arrived is read at the path the program was given.
 */
import { test, expect, type Locator, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, isWindows, textarea, waitForSession } from '../fixtures';
import { clearQuestions, openFromMarker, pressesCount, putAllAway } from '../fixtures/questions';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

interface Reply { answer?: string; status?: string; answers?: Record<string, unknown>[]; files?: { path: string; name: string; size: number }[] }

let temp: TestTempDir | null = null;
let dir = '';
let bctl = '';

test.beforeAll(() => {
  test.setTimeout(240_000);
  temp = testTempDir('question-attach');
  dir = temp.path;
  bctl = join(dir, isWindows ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe' });
});

// A test that failed keeps its own error: what could not be put away is only logged.
test.afterEach(async ({ page }) => {
  await putAllAway(page).catch((e) => console.log(`[question-attach] not put away: ${e}`));
  await closeAllSessions().catch(() => {});
});

test.afterAll(() => temp?.dispose());

function readReply(path: string): Reply | null {
  if (!existsSync(path)) return null;
  const text = readFileSync(path, 'utf8').replace(/^\uFEFF/, '').trim();
  try { return text ? JSON.parse(text) as Reply : null; } catch { return null; }
}

/** Runs `ask` in a terminal of its own, as an agent there would, and opens what it asks. */
async function askInTile(page: Page, ask: string, text: string): Promise<Locator> {
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
  await clearQuestions(page);
  const script = Buffer.from(`$bc = ${psQuote(bctl)}; ${ask}`, 'utf16le').toString('base64');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
  await textarea(page).press('Enter');
  const marker = page.locator(active).getByTestId('post-marker');
  await expect(marker, 'the terminal that asked has no marker').toBeAttached({ timeout: 45_000 });
  const panel = await openFromMarker(page, marker, text);
  await pressesCount(page);
  return panel;
}

async function dispatchFile(target: Locator, kind: 'drop' | 'paste', name: string, content: string): Promise<void> {
  await target.evaluate((el, { kind, name, content }) => {
    const data = new DataTransfer();
    data.items.add(new File([content], name, { type: 'image/png' }));
    if (kind === 'paste') {
      el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
      return;
    }
    for (const type of ['dragenter', 'dragover', 'drop']) {
      el.dispatchEvent(new DragEvent(type, { dataTransfer: data, bubbles: true, cancelable: true }));
    }
  }, { kind, name, content });
}

/** Drops, pastes and chooses a file on the question at `target`, and waits until all three are on the host. */
async function attachThree(panel: Locator, target: Locator, token: string): Promise<Record<string, string>> {
  const wanted = {
    [`dropped "${token}" 図.png`]: `dropped ${token}`,
    [`pasted-${token}.png`]: `pasted ${token}`,
    // Several slices, so the end is only right when every one of them arrived in order.
    [`chosen-${token}.txt`]: `${token} `.repeat(60_000)
  };
  const [dropped, pasted, chosen] = Object.keys(wanted);
  await expect(panel.getByTestId('question-files')).toHaveCount(1);
  await dispatchFile(target, 'drop', dropped, wanted[dropped]);
  await dispatchFile(target, 'paste', pasted, wanted[pasted]);
  await panel.getByTestId('question-attach-input').setInputFiles({ name: chosen, mimeType: 'text/plain', buffer: Buffer.from(wanted[chosen]) });
  const items = panel.getByTestId('chat-attachment');
  await expect(items).toHaveCount(3);
  for (let i = 0; i < 3; i++) await expect(items.nth(i)).toHaveAttribute('data-state', 'complete', { timeout: 30_000 });
  return wanted;
}

function expectArrived(files: Reply['files'], wanted: Record<string, string>): void {
  // The host's name for a file: what a shell would read as syntax is `_` there (PasteRpcHandler.SafeName).
  expect(files?.map((f) => f.name)).toEqual(Object.keys(wanted).map((name) => name.replace(/[ "]/g, '_')));
  for (const [i, content] of Object.values(wanted).entries()) {
    expect(readFileSync(files![i].path, 'utf8') === content, `${files![i].path} is not what was attached`).toBe(true);
  }
}

test('files dropped, pasted and chosen on a question reach the program that asked', async ({ page }) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 8);
  const out = join(dir, `card-${token}.json`);
  const panel = await askInTile(page, `& $bc surface ask card-${token} 'What does the fault look like, ${token}?' --title 'Fault ${token}' `
    + `--choice 'here=It is in the files' --choice 'none=Nothing to show' --json --wait 180 | Set-Content ${psQuote(out)}`, token);
  const card = panel.getByTestId(`surface-card-${token}`);
  const wanted = await attachThree(panel, card, token);
  await panel.screenshot({ path: 'test-results/pr-shots/question-attach-card.png' });
  await panel.getByRole('button', { name: 'It is in the files' }).click();

  await expect.poll(() => readReply(out)?.answer, { timeout: 60_000, message: 'no answer reached the program' }).toBe('here');
  expectArrived(readReply(out)!.files, wanted);
});

test('files on an interview go with its answers, also when nothing else is answered', async ({ page }) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 8);
  const out = join(dir, `interview-${token}.json`);
  const questions = join(dir, `round-${token}.json`);
  writeFileSync(questions, JSON.stringify([{ id: 'look', title: `What does it look like, ${token}?`, kind: 'text' }]));
  const panel = await askInTile(page, `Get-Content ${psQuote(questions)} -Raw | & $bc interview ask iv-${token} --title 'Look ${token}' `
    + `--questions - --wait 180 | Set-Content ${psQuote(out)}`, token);
  const interview = panel.getByTestId('interview');
  await expect(interview.getByText(token).first()).toBeVisible({ timeout: 45_000 });
  const wanted = await attachThree(panel, interview, token);
  await panel.screenshot({ path: 'test-results/pr-shots/question-attach-interview.png' });
  await panel.getByRole('button', { name: 'Send only my files' }).click();

  await expect.poll(() => readReply(out)?.status, { timeout: 60_000, message: 'no answer reached the program' }).toBe('answered');
  expectArrived(readReply(out)!.files, wanted);
});
