// Rehearsal only (not in demo.json): restart the session server under the fleet's agents and see
// whether they come back by themselves and are told to continue (docs/features/shutdown-alerts.md,
// "What comes back by itself"). Collects the stack's logs either way. Run after fleet.mjs:
//   scripts/demo-video/fleet.sh --rehearse fleet/segments/fleet.mjs fleet/segments/restart.mjs
import {installCursor} from '../../lib/beagle.mjs';
import {stackSh, collectDiag} from '../../lib/stack.mjs';

const markers = (page) => page.evaluate(() => ({
  lost: document.querySelectorAll('[data-testid="pane-interruption"]').length,
  notes: document.querySelectorAll('[data-testid^="surface-beagle-autocontinue-"]').length,
  text: (document.body.innerText.match(/automatic restart[^\n]*/i) || [''])[0],
}));

export default async (d) => {
  const {page} = d;
  const consoleLines = [];
  page.on('console', (m) => { consoleLines.push(`${new Date().toISOString()} ${m.type()} ${m.text()}`); if (consoleLines.length > 600) consoleLines.shift(); });
  await installCursor(page);
  // A tile is in front, so there is no command bar to wait for.
  await page.emulateMedia({colorScheme: 'dark'});
  await page.goto(d.env.UPSTREAM_URL, {waitUntil: 'load', timeout: 180_000});
  await d.sleep(8000);
  d.mark('before');
  await stackSh('beaglectl shutdown announce --immediately --reason "demo restart"').catch((e) => console.log('  announce:', e.message));
  const note = page.locator('[data-testid^="surface-beagle-autocontinue-"]').first();
  const came = await note.waitFor({timeout: 90_000}).then(() => true).catch(() => false);
  d.mark('after-live');
  console.log(`  restart: live page — auto-continue note ${came ? 'appeared' : 'did NOT appear'}; ${JSON.stringify(await markers(page))}`);
  await collectDiag(page, 'fleet-restart-live', {note: `auto-continue note ${came ? 'appeared' : 'missing'} 90s after announce --immediately`, consoleLines});
  await page.goto(d.env.UPSTREAM_URL, {waitUntil: 'load', timeout: 180_000});
  await d.sleep(30_000);
  d.mark('after-reload');
  console.log(`  restart: after a reload — ${JSON.stringify(await markers(page))}`);
  await collectDiag(page, 'fleet-restart-reload', {note: 'state 30s after reloading', consoleLines});
};
