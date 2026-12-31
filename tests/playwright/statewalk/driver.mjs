/**
 * The browser driver: statewalk's driver protocol over the app as a person has it, for the models in
 * tests/Statewalk/models/browser. The adapter says which chat, `claude` or `acp`. One backend, session server, browser and page
 * serve every scenario; before each one the last chat is ended, and the driver proves that nothing of it is left. The
 * agent is a stand-in whose every move the scenario makes (agents.mjs). A step waits for what the model says it changes and
 * then answers with what the page shows, right or wrong; it never sleeps.
 *
 *   testwalk --tier models-browser        (testwalk.kdl runs it: node driver.mjs <the folder build.mjs built into>)
 */
import { readdirSync } from 'node:fs';
import { serve, waitUntil } from './statewalk-io.mjs';
import { startStack } from './stack.mjs';
import { Chat, chatKinds } from './chats.mjs';

// stdout is the protocol's.
for (const level of /** @type {const} */ (['log', 'info', 'debug', 'warn'])) console[level] = (...args) => console.error(...args);

// One file per model, found by the fixture it names: two branches that each add a model edit no list.
const files = readdirSync(new URL('./scenarios/', import.meta.url)).filter((file) => file.endsWith('.mjs'));
const [work] = process.argv.slice(2);
if (!work) throw new Error('usage: node driver.mjs <the folder build.mjs built into>');

const scenarios = Object.fromEntries((await Promise.all(files.map((file) => import(`./scenarios/${file}`)))).map((s) => [s.fixture, s]));
/** How long the page may take to show what a step changes. The model is right at once; a product that is wrong costs this once. */
const SHOWN_WITHIN_MS = 5_000;

/** @typedef {Awaited<ReturnType<typeof startStack>>} Stack */
/** @typedef {{ actions: Record<string, (instance: string) => Promise<void>>, observe: (instance: string) => Promise<import('./statewalk-io.mjs').Seen> }} Scenario */

/** @type {Stack | undefined} */
let stack;
/** Once: an app that did not come up fails every scenario at once, with the reason. @type {Promise<Stack> | undefined} */
let opening;
/** @type {Scenario | undefined} */
let scenario;
let kind = chatKinds[0];
let count = 0;
let began = 0;

async function open() {
  const started = performance.now();
  const opened = await startStack(work);
  stack = opened;
  await opened.page.goto('/?auto-session', { timeout: 120_000 });
  await opened.page.locator('.desktop-content:not(.hidden) .command-input textarea[placeholder*="Enter command"]').waitFor({ timeout: 60_000 });
  began = performance.now();
  console.error(`[browser] the app was up after ${((began - started) / 1000).toFixed(1)}s`);
  return opened;
}

/** Ends what the last scenario left, and proves it: no chat on the page and no agent running. @param {Stack} stack */
async function clean({ page, agents }) {
  for (const each of chatKinds) await new Chat(page, each).end();
  await waitUntil('every agent of the last scenario to end', () => agents.running().length, (n) => n === 0);
}

process.on('SIGTERM', () => process.stdin.destroy());
try {
  await serve({
    name: 'beagleterm-browser',
    adapters: chatKinds,
    hello({ adapter }) {
      const named = chatKinds.find((each) => each === adapter);
      if (!named) throw new Error(`run it with --adapter ${chatKinds.join(' or ')}: which chat the model is held to`);
      kind = named;
    },
    async reset({ fixture }) {
      const wanted = scenarios[fixture ?? ''];
      if (!wanted) throw new Error(`no scenario names the fixture '${fixture}'`);
      scenario = undefined;
      // An agent of one chat only: the model is not checked with the other, and nothing is started for it.
      if (wanted.chats && !wanted.chats.includes(kind)) return false;
      const { page, agents } = await (opening ??= open());
      await clean({ page, agents });
      const chat = new Chat(page, kind);
      await chat.open();
      scenario = await wanted.start({ chat, agent: await agents.only() });
      count++;
      return true;
    },
    async perform({ action, instance, expect = [] }) {
      const act = scenario?.actions[action];
      if (!scenario || !act) return false;
      await act(instance);
      for (const change of expect) {
        const { observe } = scenario;
        // Not shown in time is the product's answer, not the driver's fault: the observe that follows says what is there.
        await waitUntil(`${change.instance} to be ${change.to}`, () => observe(change.instance), (seen) => seen.state === change.to, SHOWN_WITHIN_MS)
          .catch((e) => console.error(`[browser] ${kind}: after ${action} on ${instance}, ${e.message}`));
      }
      // What the step set off besides is drawn by now, or an extra message would only show in a later step.
      await stack?.page.evaluate(() => new Promise((drawn) => requestAnimationFrame(() => requestAnimationFrame(drawn))));
      return true;
    },
    async observe(instance) {
      if (!scenario) throw new Error('no reset yet');
      return scenario.observe(instance);
    },
  });
} finally {
  const seconds = (performance.now() - began) / 1000;
  if (count > 0) console.error(`[browser] ${kind}: ${count} scenarios in ${seconds.toFixed(1)}s, ${(count / seconds).toFixed(1)} per second`);
  const stopping = performance.now();
  await stack?.stop();
  console.error(`[browser] the app was down after ${((performance.now() - stopping) / 1000).toFixed(1)}s`);
}
process.exit(0);
