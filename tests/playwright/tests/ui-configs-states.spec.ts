// e2e: linux
/** The sweep of ui-configs.spec.ts at both ends of what a window holds: nothing set up yet, and 40 terminals on 10 desktops. */
import { test } from '@playwright/test';
import { CONFIGS, fortyTerminals, SCREENS, sweepFirstRun, sweepWindow, withWork } from '../fixtures/ui-sweep';

test.describe('ui configurations: a first run, nothing set up, nothing connected', () => {
  withWork();
  for (const config of CONFIGS.filter((c) => c.screens !== 'main')) {
    test(config.id, ({ browser, baseURL }) => sweepFirstRun(browser, baseURL, config));
  }
});

test.describe('ui configurations: forty terminals on ten desktops', () => {
  const work = withWork(fortyTerminals);
  const screens = SCREENS.filter((s) => ['rail-sessions', 'rail-inbox', 'overview', 'goto'].includes(s.id));
  for (const config of CONFIGS.filter((c) => ['tablet-1280x800-touch-dark', 'scaled200-960x540-dark', 'half-683x728-light', 'ultrawide-3440x1440-dark'].includes(c.id))) {
    test(config.id, ({ browser, baseURL }) => sweepWindow(browser, baseURL, `forty-${config.id}`, { ...config, prefs: {} }, work(), screens, 'forty-'));
  }
});
