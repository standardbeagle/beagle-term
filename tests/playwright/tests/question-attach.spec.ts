// e2e: linux
/**
 * Files on the answer to a question (docs/design/file-transfer.md, section 5): a program in a terminal asks (`bctl surface ask` and
 * `bctl interview ask`), the user drops, pastes and chooses files on the question, and the waiting command is told where they are.
 *
 * A real OS drag or clipboard cannot be scripted, so a drop and a paste are the DOM events the browser would send. What
 * arrived is read at the path the program was given.
 */
import { test, expect, devices, type Locator, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { checkSshFixture, closeAllSessions, isWindows, sshFixtureSkipReason, textarea, waitForSession } from '../fixtures';
import { hostInFront, putOnHost, readOnHost } from '../fixtures/file-table';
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

async function dispatchFile(target: Locator, kind: 'drop' | 'paste', name: string, content: string, type = 'image/png'): Promise<void> {
  await target.evaluate((el, { kind, name, content, type }) => {
    const data = new DataTransfer();
    data.items.add(new File([content], name, { type }));
    if (kind === 'paste') {
      el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
      return;
    }
    for (const event of ['dragenter', 'dragover', 'drop']) {
      el.dispatchEvent(new DragEvent(event, { dataTransfer: data, bubbles: true, cancelable: true }));
    }
  }, { kind, name, content, type });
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

/** An agent asks for a PDF and nothing else; the answer goes to `out`. */
const wantsPdf = (token: string, out: string) => `$id = & $bc notice post --title 'Which plan is the right one, ${token}?' --want-file .pdf --no-free-text; `
  + `& $bc notice wait $id --json --timeout 200s | Set-Content ${psQuote(out)}`;
const pdfReply = (out: string) => (readReply(out) as { answer?: Reply } | null)?.answer?.files;

test('a question that asks for a PDF says so, leaves another kind out, and gives the PDF to the agent', async ({ page }) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 8);
  const out = join(dir, `want-${token}.json`);
  const panel = await askInTile(page, wantsPdf(token, out), token);
  await expect(panel.getByTestId('question-files-asked')).toHaveText('Asks for a file: .pdf');
  const card = panel.locator('[data-testid="post-card"]');
  await dispatchFile(card, 'drop', `picture-${token}.png`, 'no plan');
  await expect(panel.getByTestId('chat-attachment-note')).toContainText(`This question takes .pdf. Not attached: picture-${token}.png.`);
  await expect(panel.getByTestId('chat-attachment')).toHaveCount(0);
  await dispatchFile(card, 'drop', `plan-${token}.pdf`, `plan ${token}`, 'application/pdf');
  await expect(panel.getByTestId('chat-attachment')).toHaveAttribute('data-state', 'complete', { timeout: 30_000 });
  await panel.screenshot({ path: 'test-results/pr-shots/question-want-file.png' });
  await panel.getByTestId('post-send').click();

  await expect.poll(() => pdfReply(out)?.length, { timeout: 60_000, message: 'no answer reached the agent' }).toBe(1);
  expectArrived(pdfReply(out), { [`plan-${token}.pdf`]: `plan ${token}` });
});

test('the phone answers a question that asks for a PDF, and says so when it may not send files', async ({ page, browser, baseURL }) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 8);
  const out = join(dir, `phone-${token}.json`);
  await askInTile(page, wantsPdf(token, out), token);
  const { defaultBrowserType: _, ...iphone } = devices['iPhone 13'];
  const open = async (search: string) => {
    const phone = await (await browser.newContext({ ...iphone, baseURL })).newPage();
    await phone.goto(`/m/${search}`);
    const row = phone.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: token });
    await expect(row, 'the question never reached the phone').toBeVisible({ timeout: 45_000 });
    return { phone, row };
  };
  const denied = await open('');
  const phone = await open('?scopes=files');
  try {
    await expect(denied.row.getByTestId('mobile-files-denied')).toContainText('Transfer files');
    await expect(denied.row.getByTestId('question-files')).toHaveCount(0);

    const { row } = phone;
    await expect(row.getByTestId('question-files-asked')).toHaveText('Asks for a file: .pdf');
    await expect(row.getByTestId('mobile-files-denied')).toHaveCount(0);
    const input = row.getByTestId('question-attach-input');
    await input.setInputFiles({ name: `picture-${token}.png`, mimeType: 'image/png', buffer: Buffer.from('no plan') });
    await expect(row.getByTestId('chat-attachment-note')).toContainText('This question takes .pdf.');
    await input.setInputFiles({ name: `plan-${token}.pdf`, mimeType: 'application/pdf', buffer: Buffer.from(`plan ${token}`) });
    await expect(row.getByTestId('chat-attachment')).toHaveAttribute('data-state', 'complete', { timeout: 30_000 });
    await phone.phone.screenshot({ path: 'test-results/pr-shots/question-want-file-phone.png' });
    await pressesCount(phone.phone);
    await row.getByTestId('mobile-send').tap();

    await expect.poll(() => pdfReply(out)?.length, { timeout: 60_000, message: 'no answer reached the agent' }).toBe(1);
    expectArrived(pdfReply(out), { [`plan-${token}.pdf`]: `plan ${token}` });
  } finally {
    await denied.phone.context().close();
    await phone.phone.context().close();
  }
});

test('files on a question asked on another host go to that host', async ({ page }) => {
  test.skip(isWindows, 'the host is Linux, and this spec builds bctl for the computer it runs on');
  test.skip(!(await checkSshFixture()), sshFixtureSkipReason());
  test.setTimeout(300_000);
  const token = randomUUID().slice(0, 8);
  await closeAllSessions();
  await waitForSession(page, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh-ed25519')}`);
  await clearQuestions(page);
  const host = await hostInFront(page);
  const program = await putOnHost(page, host, 'bctl', readFileSync(bctl));
  const script = await putOnHost(page, host, 'ask.sh', `chmod +x '${program}'
n=0
while '${program}' msg peek 2>&1 | grep -q 'not a BeagleTerm terminal' && [ $n -lt 50 ]; do n=$((n+1)); sleep 0.1; done
'${program}' surface ask far-${token} 'What does it look like there, ${token}?' --title 'Far ${token}' --choice 'here=It is in the files' --json --wait 180 > "$0.out"
sleep 600
`);
  await textarea(page).fill(`/tile sh '${script}'`);
  await textarea(page).press('Enter');
  const marker = page.locator(active).getByTestId('post-marker');
  await expect(marker, 'the terminal that asked has no marker').toBeAttached({ timeout: 60_000 });
  const panel = await openFromMarker(page, marker, token);
  await pressesCount(page);
  const wanted = await attachThree(panel, panel.getByTestId(`surface-far-${token}`), token);
  await panel.getByRole('button', { name: 'It is in the files' }).click();

  const reply = async (): Promise<Reply | null> => {
    try { return JSON.parse(await readOnHost(page, host, `${script}.out`)) as Reply; } catch { return null; }
  };
  await expect.poll(async () => (await reply())?.answer, { timeout: 60_000, message: 'no answer reached the program' }).toBe('here');
  const files = (await reply())!.files!;
  expect(files).toHaveLength(3);
  for (const [i, content] of Object.values(wanted).entries()) {
    expect((await readOnHost(page, host, files[i].path)) === content, `${files[i].path} is not what was attached`).toBe(true);
    expect(existsSync(files[i].path), 'the file is on the wrong computer').toBe(false);
  }
});
