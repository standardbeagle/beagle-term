// e2e: linux
/**
 * Finding your way in a long chat: Ctrl+F, Page Up and Page Down, Alt with them from prompt to prompt, and Escape
 * asking before it leaves. In the shared shell, so one agent stands for both. The mock answers "Echo: <message>".
 */
import { test, expect, type Page } from '@playwright/test';
import { claudeChat, closeAllSessions, textarea, waitForSession } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

let dir: TestTempDir;

test.beforeEach(async ({ page }) => {
  dir = testTempDir('chat-find');
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
});

test.afterEach(async () => {
  await closeAllSessions().catch(() => {});
  dir.dispose();
});

const view = (page: Page) => claudeChat(page).locator('.messages');
const scrollTop = (page: Page) => view(page).evaluate((e) => Math.round(e.scrollTop));

/** The marked place, when it is inside the visible part of the transcript, and of the output it stands in. */
const markedInView = (page: Page) => view(page).evaluate((e) => {
  const range = [...(CSS.highlights.get('chat-find-current') ?? [])][0] as Range | undefined;
  if (!range) return null;
  const at = range.getBoundingClientRect();
  const frames = [e, range.startContainer.parentElement!.closest('pre')].flatMap((f) => (f ? [f.getBoundingClientRect()] : []));
  return frames.every((f) => at.top >= f.top && at.bottom <= f.bottom) ? range.toString() : 'out of view';
});

test('Ctrl+F, the page keys and Escape in a long chat', async ({ page }) => {
  test.setTimeout(120_000);
  await textarea(page).fill(`/claude ${dir.path}`);
  await textarea(page).press('Enter');
  const chat = claudeChat(page);
  const input = chat.locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 30_000 });
  const filler = Array.from({ length: 40 }, (_, i) => `row ${i}`).join('\n\n');
  for (const name of ['heron', 'otter', 'beaver']) {
    await input.fill(`${name}\n\n${filler}\n\nend-${name}`);
    await input.press('Enter');
    await expect(chat.locator('.message.assistant:not(.streaming)').filter({ hasText: `end-${name}` })).toBeVisible({ timeout: 20_000 });
    await expect(chat.getByTestId('chat-stop')).toHaveCount(0, { timeout: 20_000 });
  }

  const end = await scrollTop(page);
  await input.press('PageUp');
  await expect.poll(() => scrollTop(page)).toBeLessThan(end - 100);
  await input.press('PageDown');
  await expect.poll(() => scrollTop(page)).toBe(end);

  const promptAtTop = () => view(page).evaluate((e) => {
    const top = e.getBoundingClientRect().top;
    const at = [...e.querySelectorAll('.message.user')].find((m) => Math.abs(m.getBoundingClientRect().top - top) < 3);
    return /end-(\w+)/.exec(at?.textContent ?? '')?.[1] ?? null;
  });
  for (const name of ['beaver', 'otter', 'heron']) {
    await input.press('Alt+PageUp');
    await expect.poll(promptAtTop, `Alt+PageUp to ${name}`).toBe(name);
  }

  await input.press('Control+f');
  const field = chat.getByTestId('chat-find').getByRole('textbox');
  await expect(field).toBeFocused();
  await field.pressSequentially('END-OTTER');
  await expect(chat.getByTestId('chat-find-count')).toHaveText('1 of 2');
  await expect.poll(() => markedInView(page)).toBe('end-otter');
  const first = await scrollTop(page);
  await field.press('Enter');
  await expect(chat.getByTestId('chat-find-count')).toHaveText('2 of 2');
  await expect.poll(() => markedInView(page)).toBe('end-otter');
  expect(await scrollTop(page)).toBeGreaterThan(first);
  await page.screenshot({ path: test.info().outputPath('find.png') });

  // Far down in a long output, which scrolls by itself.
  await field.press('Escape');
  await input.fill('/output 500');
  await input.press('Enter');
  await expect(chat.getByTestId('chat-stop')).toHaveCount(0, { timeout: 20_000 });
  await input.press('Control+f');
  await field.fill('output line 400');
  await expect(chat.getByTestId('chat-find-count')).toHaveText('1 of 1');
  await expect.poll(() => markedInView(page)).toBe('output line 400');
  await page.screenshot({ path: test.info().outputPath('find-long.png') });
  await field.press('Escape');
  await expect(chat.getByTestId('chat-find')).toHaveCount(0);
  await expect(input).toBeFocused();

  await input.press('Escape');
  await expect(chat.getByTestId('chat-escape-hint')).toBeVisible();
  await expect(chat).toBeVisible();
  await input.press('Escape');
  await expect(textarea(page)).toBeFocused({ timeout: 5_000 });
});
