import { defineConfig } from '@playwright/test';
import base from './playwright.config';

/**
 * The cli-apps suite (cli-apps/README.md): popular terminal programs in a real BeagleTerm terminal. On demand only,
 * with `pnpm test:cli-apps`; the default config does not look in cli-apps/, so nothing else ever runs it.
 *
 * It takes the app stack of playwright.config.ts as it is, and differs in where its specs and its results are.
 */
// No spec here uses the SSH or Docker fixtures, or a server payload for another machine. (global-setup.ts reads both.)
process.env.BEAGLE_SKIP_FIXTURE_SETUP ||= 'true';
process.env.BEAGLE_SKIP_SESSION_SERVER_BUILD ||= 'true';

export default defineConfig({
  ...base,
  testDir: './cli-apps',
  testIgnore: '**/.programs/**',
  outputDir: './test-results/cli-apps',
  // A program draws in its own time, twice with a reattach.
  timeout: 120_000,
  // A result here says what a pinned program does in BeagleTerm: a second try would hide the answer.
  retries: 0,
  reporter: [['./fixtures/agent-refusals-reporter.ts'], ['html', { outputFolder: 'playwright-report/cli-apps', open: 'never' }], ['list']],
});
