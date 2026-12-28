// e2e: linux
/** `/resume` in a /claude chat on this computer (docs/design/chat-threads.md, "Resuming"). The journeys: fixtures/claude-resume.ts. */
import type { Page } from '@playwright/test';
import { test } from '../fixtures/shared';
import { resetAppState, unfoldActiveDesktop } from '../fixtures';
import { resumeListJourneys } from '../fixtures/claude-resume';
import { localScript } from '../fixtures/host-script';

test.skip(!process.env.CLAUDE_CONFIG_DIR, 'the app was not started with a Claude folder of its own (scripts/run-e2e-linux.ps1 does)');

let here: { page: Page; dir: string };

test.beforeEach(async ({ localPage, tempDir }) => {
  test.setTimeout(120_000);
  await resetAppState(localPage);
  here = { page: localPage, dir: tempDir.path };
});

// The chats end before the `tempDir` fixture removes the folders they run in (as in claude-threads.spec.ts).
test.afterEach(async ({ localPage }) => {
  if (await localPage.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]').count()) await unfoldActiveDesktop(localPage);
  await resetAppState(localPage);
});

resumeListJourneys({ sh: localScript, projects: '"$CLAUDE_CONFIG_DIR/projects"', open: async () => here });
