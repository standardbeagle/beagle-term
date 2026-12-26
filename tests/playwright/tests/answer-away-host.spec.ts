// e2e: windows: types at an SSH prompt, whose session never binds its foreground process on a Linux backend (see ssh-output-routing)
/**
 * An answer to a question of a host that is away (docs/features/process-messaging.md, "Answers and settings"), as the user sees it, over a
 * real SSH host: a program in a terminal there asks, the host drops off the network, the user answers and reads what the answer waits for, also
 * after a reload, and when the host is back the card says that it arrived and the program hears it, once. Or the program takes the question back
 * meanwhile, and the user is told that the answer came too late.
 *
 * The host is a container of this spec's own (`beagleterm-ssh-away`), taken off its network and not stopped: the session server and the
 * program go on there, as they do on a machine whose VPN drops, and a container that was stopped would have ended both. Each order of events is in
 * the models (tests/Statewalk/models/outbox-answer.kdl); only this shows the page, two daemons and the window that carries between them together.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { checkSshFixturePort, closeAllSessions, desktopSidebar, isWindows, sshFixtureSkipReason, textarea, waitForSession } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';
import { openFromMarker, pickOption } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const ALIAS = 'beagle-test-ssh-away';
const CONTAINER = 'beagleterm-ssh-away';
const NETWORK = 'ssh_default';
const HOST = `workspace://testuser@${ALIAS}`;

/** Docker, in WSL on Windows, where a shell reads the arguments again: none here has anything for it to expand. */
function docker(args: string[], input?: Buffer | string): string {
  const [file, argv] = isWindows ? ['wsl', ['docker', ...args]] as const : ['docker', args] as const;
  const began = Date.now();
  const ran = spawnSync(file, argv, { input, encoding: 'utf8', timeout: 60_000, stdio: 'pipe', maxBuffer: 64 * 1024 * 1024 });
  if (ran.status === 0 && !ran.error) return ran.stdout;
  // wsl.exe writes its own errors to stdout, as UTF-16: without it such a failure has no reason at all.
  const told = `${ran.stderr ?? ''}${ran.stdout ?? ''}`.replaceAll('\0', '').trim().slice(-500);
  throw new Error(`${file} ${argv.slice(0, 8).join(' ')} ended with ${ran.error?.message ?? ran.signal ?? ran.status} after ${Date.now() - began} ms: ${told || 'it said nothing'}`);
}
const onHost = (...argv: string[]) => docker(['exec', '-u', 'testuser', CONTAINER, ...argv]);
function writeOnHost(path: string, content: Buffer | string): void {
  // dd and not a shell's redirection; it echoes nothing.
  docker(['exec', '-i', '-u', 'testuser', CONTAINER, 'dd', `of=${path}`, 'status=none'], content);
}
const said = (file: string): string => { try { return onHost('cat', file); } catch { return ''; } };

const leaves = () => docker(['network', 'disconnect', NETWORK, CONTAINER]);
const returns = () => docker(['network', 'connect', NETWORK, CONTAINER]);

/** What asks on the host: it writes what it does to `said` beside it, and takes the question back when `withdraw` appears there. */
const ASKER = `#!/bin/sh
cd "$(dirname "$0")" || exit 1
# Up within milliseconds, when the daemon may not have listed its terminal yet.
n=0
while ./bctl msg peek 2>&1 | grep -q 'not a BeagleTerm terminal' && [ $n -lt 50 ]; do n=$((n+1)); sleep 0.1; done
id=$(./bctl notice post --kind action --title "$(cat title)" --summary 'The build is ready.' --option 'ship=Ship it' --option 'hold=Hold it' 2>>said) || { echo "refused" >>said; exit 1; }
echo "asked" >>said
( while [ ! -e withdraw ]; do sleep 0.2; done; ./bctl notice withdraw --id "$id" >>said 2>&1 && echo "took it back" >>said ) &
echo "heard $(./bctl notice wait "$id" --timeout 10m 2>&1)" >>said
echo "then $(./bctl msg recv --wait 3 2>/dev/null | grep -c 'notice wait')" >>said
sleep 900
`;

const active = '.desktop-content:not(.hidden)';
const column = (page: Page) => page.locator(`[data-testid="notice-column"]`);
const note = (page: Page) => column(page).getByTestId('given-note');

/** The host's connection as the page has it; with `again`, also asks to connect now instead of at the next of its own tries. */
async function connection(page: Page, again = false): Promise<string> {
  return page.evaluate(async ([alias, reconnect]) => {
    const m = (await import('/src/lib/stores/connection.svelte.ts' as string)) as {
      connectionStore: { connectionStates: ReadonlyMap<string, { state: string }>; reconnect(key: string): void };
    };
    const [key, at] = [...m.connectionStore.connectionStates].find(([k]) => k.includes(alias)) ?? [];
    if (key && reconnect) m.connectionStore.reconnect(key);
    return at?.state ?? 'unknown';
  }, [ALIAS, again] as const);
}

async function openInbox(page: Page) {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  return desktopSidebar(page).getByTestId('inbox-lens');
}

let bctl: Buffer;
let up = false;
let dir = '';

test.beforeAll(async () => {
  up = await checkSshFixturePort(2231);
  if (!up) return;
  test.setTimeout(240_000);
  const build = mkdtempSync(join(e2eTmpdir(), 'beagle-away-'));
  execFileSync('go', ['build', '-o', join(build, 'bctl'), '.'], {
    cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe', env: { ...process.env, GOOS: 'linux', GOARCH: 'amd64', CGO_ENABLED: '0' }
  });
  bctl = readFileSync(join(build, 'bctl'));
  rmSync(build, { recursive: true, force: true });
});

test.afterEach(async () => {
  if (!up) return;
  try { returns(); } catch { /* it is on the network */ }
  if (dir) { try { onHost('rm', '-rf', dir); } catch { /* its container is gone */ } }
  await closeAllSessions().catch(() => {});
});

/** A terminal on the host asks, the question is open beside it, and then the host is gone. */
async function askThenLose(page: Page, title: string): Promise<void> {
  dir = `/tmp/away-${randomUUID().slice(0, 8)}`;
  onHost('mkdir', dir);
  writeOnHost(`${dir}/bctl`, bctl);
  writeOnHost(`${dir}/title`, title);
  writeOnHost(`${dir}/ask.sh`, ASKER);
  onHost('chmod', '+x', `${dir}/bctl`, `${dir}/ask.sh`);

  await closeAllSessions();
  await installBackendSocketSeam(page);
  await waitForSession(page, `/?auto-session=${encodeURIComponent(HOST)}`);
  await textarea(page).fill(`/tile ${dir}/ask.sh`);
  await textarea(page).press('Enter');
  await expect.poll(() => said(`${dir}/said`), { timeout: 60_000, message: 'the program on the host never asked' }).toContain('asked');

  const marker = page.locator(`${active} [data-testid="post-marker"]`).first();
  await expect(marker, 'its terminal has no question').toBeAttached({ timeout: 45_000 });
  await openFromMarker(page, marker, title);
  await expect(column(page)).toContainText(title, { timeout: 15_000 });
  await waitForLayoutPersisted(page);

  leaves();
  await expect.poll(() => connection(page), { timeout: 60_000, message: 'the window never noticed that the host is gone' }).not.toBe('connected');
}

/** The user answers, and sees that the answer waits for the host. */
async function answerMeanwhile(page: Page, choice: string): Promise<void> {
  await pickOption(column(page).locator(`[data-testid="post-question"] [data-option="${choice}"]`));
  await column(page).getByTestId('post-send').click();
  await expect(note(page)).toContainText('Waiting for', { timeout: 60_000 });
  await expect(note(page)).toContainText(ALIAS);
  await expect(column(page).getByTestId('post-send'), 'it can be answered a second time').toHaveCount(0);
  expect(said(`${dir}/said`), 'the host was reached after all').not.toContain('heard');
}

/** The host is back on the network, and the window connects to it again. */
async function comeBack(page: Page): Promise<void> {
  returns();
  await connection(page, true);
}

test('an answer given while its host is away waits, through a reload too, and arrives once when the host is back', async ({ page }) => {
  test.skip(!up, sshFixtureSkipReason());
  test.setTimeout(420_000);
  const title = `Ship build ${randomUUID().slice(0, 6)}?`;
  await askThenLose(page, title);
  await answerMeanwhile(page, 'hold');
  const waiting = (await openInbox(page)).getByTestId('given-item').filter({ hasText: title });
  await expect(waiting).toContainText('Hold it');

  await page.goto('/');
  await waitForRestoreSettled(page, 120_000);
  await openInbox(page);
  await expect(waiting, 'the answer that waits is gone after a reload').toContainText('Waiting for', { timeout: 30_000 });
  await expect(waiting).toContainText('Hold it');

  await comeBack(page);
  await expect.poll(() => said(`${dir}/said`), { timeout: 200_000, message: 'the program never heard the answer' }).toContain('heard hold');
  await expect(column(page).getByTestId('post-answered')).toContainText('Hold it', { timeout: 60_000 });
  await expect(note(page)).toContainText('Delivered to');
  await expect(waiting, 'it arrived and is still listed as waiting').toHaveCount(0);
  await expect.poll(() => said(`${dir}/said`), { timeout: 30_000 }).toContain('then ');
  const all = said(`${dir}/said`);
  expect(all.match(/heard/g), all).toHaveLength(1);
  expect(all, 'it was told a second time').toContain('then 0');
});

test('an answer to a question that was taken back before its host returned came too late, and the user is told', async ({ page }) => {
  test.skip(!up, sshFixtureSkipReason());
  test.setTimeout(420_000);
  const title = `Drop build ${randomUUID().slice(0, 6)}?`;
  await askThenLose(page, title);
  await answerMeanwhile(page, 'ship');

  onHost('touch', `${dir}/withdraw`);
  await expect.poll(() => said(`${dir}/said`), { timeout: 30_000 }).toContain('took it back');
  await expect(note(page), 'nobody here can know yet').toContainText('Waiting for');

  await comeBack(page);
  await expect(note(page)).toContainText('Your answer came too late: the agent took the question back', { timeout: 200_000 });
  // This computer's own notice of it, though the window has no terminal here.
  const notice = (await openInbox(page)).locator('[data-kind="project-notice"]').filter({ hasText: 'Your answer came too late' }).first();
  await expect(notice, 'the Inbox does not say so').toBeVisible({ timeout: 30_000 });
  await notice.click();
  const body = page.getByTestId('notice-column-body').filter({ hasText: title });
  await expect(body).toContainText(/took the question back/i, { timeout: 15_000 });
  expect(said(`${dir}/said`)).not.toContain('heard ship');
});
