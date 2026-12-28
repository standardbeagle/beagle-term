// The project view: the rail's Projects lens, a line per project at its top, then one project's page —
// its terminals, and behind its fold the time, resources, test/build history with trends and a flaky suspect, folders, and
// each prompt linked to the files it wrote and the test runs it started.
import {installCursor, openApp, runCommand, clickOn, frontConsole, moreMenuItem} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

// Earlier runs, so the history has a trend: a failing test run, then passing ones; two builds.
const SEED = `
cd ~/beagle-demo
junit() { # junit <passed> [failing]
  f=$(mktemp); { echo '<testsuites><testsuite name="checkout">'
  for i in $(seq 1 $1); do echo "<testcase classname=\\"checkout\\" name=\\"case_$i\\" time=\\"0.01\\"/>"; done
  [ -n "\${2:-}" ] && echo "<testcase classname=\\"checkout\\" name=\\"$2\\" time=\\"0.4\\"><failure message=\\"timeout\\"/></testcase>"
  echo '</testsuite></testsuites>'; } > "$f"; echo "$f"; }
run() { # run <kind> <tool> <secs> <state> [file]
  id=$(bctl check report --json --kind $1 --tool $2 --state running --command "$2" | python3 -c 'import json,sys;print(json.load(sys.stdin).get("id",""))')
  sleep $3
  if [ -n "\${5:-}" ]; then bctl check report --id "$id" --state $4 --file "$5" >/dev/null
  else bctl check report --id "$id" --state $4 >/dev/null; fi
}
run build tsc 3 passed
run test vitest 4 failed "$(junit 38 retries_on_502)"
run test vitest 3 passed "$(junit 39)"
run build tsc 2 passed
run test vitest 3 passed "$(junit 40)"
`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  const seeding = stackSh(SEED, {timeout: 120_000}).catch((e) => console.log('  seed:', e.message));
  for (const [role, task] of [
    ['api', 'Add retry with backoff to the payments client'],
    ['docs', 'Update the README for the retry options'],
  ]) {
    await runCommand(page, `/tile claude --role ${role} "${task}"`, {delay: 0, jitter: 0, wait: false});
    await page.waitForTimeout(1500);
    await frontConsole(page);
  }
  await seeding;
  // The project lines live at the top of the rail's Projects lens (they were the dock's), opened from the ⋯ menu.
  await moreMenuItem(page, 'status-projects');
  const line = page.locator('[data-testid="dock-project-line"]').first();
  await line.waitFor({timeout: 60_000});
  // Let the api agent get into its turn (prompt, writes, a test run) before opening the page.
  await page.waitForTimeout(12_000);
  d.mark('go');
  await line.scrollIntoViewIfNeeded();
  await d.sleep(3500);
  d.mark('mini');
  await clickOn(page, line);
  const panel = page.getByTestId('plan-frame');
  await panel.waitFor({timeout: 15_000});
  d.mark('panel');
  await d.sleep(4000);
  await clickOn(page, panel.getByTestId('project-more'));
  for (const [id, part, hold] of [['project-timing', 'more-time', 3000], ['project-agents', 'project-terminals', 3000],
    ['project-resources', 'more-resources', 2500], ['project-checks', 'more-checks', 4500], ['project-features', 'more-folders', 2500],
    ['project-prompts', 'more-prompts', 2500]]) {
    const s = panel.locator(`[data-plan-section="${part}"]`);
    if (!(await s.count())) { console.log(`  project: no ${id}`); continue; }
    await s.scrollIntoViewIfNeeded();
    d.mark(id);
    await d.sleep(hold);
  }
  const turn = panel.getByTestId('project-turn').first();
  if (await turn.count()) {
    await clickOn(page, turn);
    await panel.getByTestId('project-turn-detail').first().waitFor({timeout: 10_000}).catch(() => {});
    await panel.getByTestId('project-turn-detail').first().scrollIntoViewIfNeeded().catch(() => {});
    d.mark('turn');
    await d.sleep(5000);
  }
};
