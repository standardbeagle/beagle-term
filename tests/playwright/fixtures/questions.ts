import { test, expect, type Page } from '@playwright/test';

export const questionQueue = (page: Page) => page.getByTestId('question-queue');

/**
 * Clears what earlier runs left asking (posts outlive the tiles that posted them): every question the queue can
 * dismiss is dismissed. One it cannot (a terminal at a prompt, a credential question) would sit in the round a
 * spec walks, so the test is skipped with a reason rather than asserting around it.
 */
export async function clearQuestions(page: Page): Promise<void> {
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
  if (await questionQueue(page).isVisible()) await page.keyboard.press('Escape');
  await expect(questionQueue(page)).toBeHidden({ timeout: 10_000 });
  test.skip(await pill.isVisible(), 'a question this spec cannot dismiss is waiting (a terminal prompt or a credential question)');
}
