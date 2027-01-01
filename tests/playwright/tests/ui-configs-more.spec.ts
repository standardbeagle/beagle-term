// e2e: linux
/** The sweep of ui-configs.spec.ts in the configurations that open only some of the screens, and on the phone. */
import { test } from '@playwright/test';
import { aDozenAgents, CONFIGS, partsOf, PHONES, sweepPhone, sweepWindow, withWork } from '../fixtures/ui-sweep';

test.describe('ui configurations: the main screens and the phone, a dozen agents, long names', () => {
  const work = withWork(aDozenAgents);
  for (const config of CONFIGS.filter((c) => c.screens !== 'all')) {
    for (const { id, screens } of partsOf(config)) {
      test(id, ({ browser, baseURL }) => sweepWindow(browser, baseURL, id, config, work(), screens));
    }
  }
  for (const phone of PHONES) test(phone.id, ({ browser, baseURL }) => sweepPhone(browser, baseURL, phone));
});
