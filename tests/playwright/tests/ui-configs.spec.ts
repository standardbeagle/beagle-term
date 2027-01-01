// e2e: linux
/**
 * The window and the phone in the configurations people really have: tablets, laptops at 150 and 200 % display scaling, a
 * half-width window, an ultrawide, light / dark / forced colours, larger text, touch, reduced motion, the command bar
 * on top, a folded rail, the dock hidden / as previews / as icons, a first run with nothing set up, and 40 terminals
 * on 10 desktops. The content is as long and as ugly as real content: 60-character names, raw command lines, hosts
 * on an older server.
 *
 * Every screen is opened in every configuration that can break it and measured by `auditUi` (fixtures/ui-audit.ts:
 * nothing out of reach, covered, overlapping, cut with no way to read it, too small for a finger, or mouse-only) and
 * by axe for contrast. A fault fails the test, unless KNOWN below names it; KNOWN only shrinks.
 *
 * One test per configuration (two for one that opens every screen), over three files, because a run is divided over
 * machines by file: here the configurations that open every screen, in ui-configs-more.spec.ts the others and the phones, in
 * ui-configs-states.spec.ts the first run and the 40 terminals. What they share is fixtures/ui-sweep.ts.
 *
 * A display scaling is a smaller window in CSS pixels, so 1920x1080 at 150 % is measured as 1280x720.
 *
 *   BEAGLE_E2E_UI_SWEEP_OUT=<dir>   also write a screenshot per screen and configuration, and faults-<test>.json, and do not
 *                                   fail on a fault: the review run (tests/playwright/scripts/ui-configs.sh)
 *   BEAGLE_E2E_UI_SWEEP_ONLY=<id>   one configuration or phone by its id: a first look before a whole run
 *
 * A screen that did not open fails both runs: it was not measured.
 */
import { test } from '@playwright/test';
import { aDozenAgents, CONFIGS, partsOf, sweepWindow, withWork } from '../fixtures/ui-sweep';

test.describe('ui configurations: every screen, a dozen agents, long names', () => {
  const work = withWork(aDozenAgents);
  for (const config of CONFIGS.filter((c) => c.screens === 'all')) {
    for (const { id, screens } of partsOf(config)) {
      test(id, ({ browser, baseURL }) => sweepWindow(browser, baseURL, id, config, work(), screens));
    }
  }
});
