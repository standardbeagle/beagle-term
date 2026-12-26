import { test, expect, type Locator, type Page } from '@playwright/test';

export const questionQueue = (page: Page) => page.getByTestId('notice-column');

/** Shows the question titled `text` in the panel: opens it, and chooses it in the list unless it is on screen already. */
export async function showQuestion(page: Page, text: string): Promise<void> {
  const panel = questionQueue(page);
  if (!(await panel.isVisible())) await page.getByTestId('questions-queue-open').click();
  const card = panel.locator('[data-testid="post-card"]');
  await expect(card).toBeVisible();
  if (!(await card.innerText()).includes(text)) {
    const row = panel.getByTestId('notice-column-row').filter({ hasText: text });
    const fold = panel.getByTestId('notice-column-fold');
    if (!(await row.isVisible()) && (await fold.isVisible())) await fold.click();
    await row.click();
  }
  await expect(card).toContainText(text, { timeout: 15_000 });
}

/**
 * Shows what a terminal asks: by the button in its title bar, or as it is when the panel opened with it by itself. With `text`, a panel that shows something else is closed first.
 */
export async function openFromMarker(page: Page, marker: Locator, text?: string | RegExp): Promise<Locator> {
  const panel = questionQueue(page);
  const shown = async () => (await panel.isVisible()) && (!text || (await panel.locator('.item').filter({ hasText: text }).count()) > 0);
  await expect(async () => {
    if (await shown()) return;
    if (await panel.isVisible()) await panel.getByTestId('notice-column-close').click({ timeout: 2_000 });
    await marker.click({ timeout: 2_000 });
    await expect(panel).toBeVisible({ timeout: 5_000 });
  }, 'what the terminal asks is not in the panel, and no marker opens it').toPass({ timeout: 45_000 });
  return panel;
}

/**
 * Waits until the panel no longer shows the question with `text`, answered or put away, and leaves the panel closed. It goes by
 * itself only when nothing else is there to read (question-panel-close.spec.ts), and its list keeps the row until it closes.
 */
export async function goneFromPanel(page: Page, text: string, message = 'the panel still shows it'): Promise<void> {
  const panel = questionQueue(page);
  await expect(panel.locator('.item').filter({ hasText: text }), message).toHaveCount(0, { timeout: 15_000 });
  await expect(async () => {
    if (await panel.isVisible()) await panel.getByTestId('notice-column-close').click({ timeout: 2_000 });
    await expect(panel).toBeHidden({ timeout: 2_000 });
  }).toPass({ timeout: 15_000 });
}

/** Dismisses every question the queue can dismiss. For a spec's own cleanup, too: it never skips. */
export async function dismissQuestions(page: Page): Promise<void> {
  const pill = page.getByTestId('questions-pill');
  for (let i = 0; i < 40 && (await pill.isVisible()); i++) {
    if (!(await questionQueue(page).isVisible())) await page.getByTestId('questions-queue-open').click();
    const card = questionQueue(page).locator('[data-testid="post-card"]');
    const dismiss = card.getByRole('button', { name: 'Dismiss', exact: true });
    if ((await dismiss.count()) === 0) break;
    const id = await card.getAttribute('data-post-id');
    await dismiss.click();
    await expect(questionQueue(page).locator(`[data-testid="post-card"][data-post-id="${id}"]`)).toHaveCount(0, { timeout: 10_000 });
  }
  // Its ×, not Esc: the keyboard need not be in it. What is only to be read stays listed.
  if (await questionQueue(page).isVisible()) await questionQueue(page).getByTestId('notice-column-close').click();
  await expect(questionQueue(page)).toBeHidden({ timeout: 10_000 });
}

/**
 * Takes everything off the lists, what is only to be read too, and leaves the panel closed. For a spec that answers questions,
 * at its end and before `closeAllSessions` (afterwards no host takes it): posts outlive the tiles that asked, and the window
 * remembers what its panel showed, so the next spec's page would open with it over the terminals.
 */
export async function putAllAway(page: Page): Promise<void> {
  await expect.poll(() => page.evaluate(async () => {
    const { posts } = (await import('/src/lib/stores/posts.svelte.ts' as string)) as {
      posts: { inInbox: { title: string | null }[]; dismiss(list: unknown[]): Promise<string | null> } };
    const refused = await posts.dismiss(posts.inInbox);
    return refused ? [refused] : posts.inInbox.map((p) => p.title);
  }), { timeout: 15_000, message: 'posts stay on the lists' }).toEqual([]);
  const panel = questionQueue(page);
  if (await panel.isVisible()) await panel.getByTestId('notice-column-close').click();
  await expect(panel).toBeHidden({ timeout: 10_000 });
}

/**
 * Clears what earlier runs left asking (posts outlive the tiles that posted them). A question the queue cannot dismiss
 * (a terminal at a prompt, a credential question) would sit in the round a spec walks, so the test is skipped with a
 * reason rather than asserting around it. Only before a test's work: a skip after it turns a pass into a failure.
 */
export async function clearQuestions(page: Page): Promise<void> {
  await dismissQuestions(page);
  const pill = page.getByTestId('questions-pill');
  // The pill goes a moment after the last question does.
  await expect(pill).toBeHidden({ timeout: 3_000 }).catch(() => {});
  test.skip(await pill.isVisible(), 'a question this spec cannot dismiss is waiting (a terminal prompt or a credential question)');
}

/**
 * Waits until a press counts again. A question that came by itself takes none for 700 ms (HOLD_MS, utils/question-hold); call it
 * once that question is on screen, where a spec's first press is not one that `pickOption` can repeat.
 */
export const pressesCount = (page: Page): Promise<void> => page.waitForTimeout(800);

/** Picks an option. A press on a question that just came by itself is not taken for an answer to it, so it is pressed again. */
export async function pickOption(option: Locator): Promise<void> {
  const picked = () => option.evaluate((el) => [el.ariaPressed, el.ariaChecked].includes('true'), null, { timeout: 5_000 });
  await expect(async () => {
    if (!(await picked())) await option.click({ timeout: 5_000 });
    expect(await picked()).toBe(true);
  }).toPass({ timeout: 15_000 });
}
