// Reading the seeded ~/beagle-demo/build.sh ("[ n/1500] compiling ...") off the active terminal.
import {sel} from './beagle.mjs';
import {bctl, findTerminal} from './stack.mjs';

const highest = (text) => Math.max(0, ...[...text.matchAll(/\[\s*(\d+)\/\d+\]/g)].map((m) => Number(m[1])));

/** The step as the session server has it, with no window needed: resolves to a function that reads it. */
export async function stepOnServer(command = 'npm run build') {
  const {processId} = await findTerminal([command]);
  return async () => highest(await bctl('term', 'read', processId));
}

/** The highest step the active desktop's terminals show (0 if none is visible yet). */
export const lastStep = (page) => page.evaluate((s) => {
  const text = [...document.querySelectorAll(s)].map((e) => e.textContent).join('\n');
  const all = [...text.matchAll(/\[\s*(\d+)\/\d+\]/g)].map((m) => Number(m[1]));
  return all.length ? Math.max(...all) : 0;
}, sel.anyPty);

/** Wait until the active desktop shows a step above `n`. */
export const waitStepAbove = (page, n, timeout = 60_000) => page.waitForFunction(([s, k]) => {
  const text = [...document.querySelectorAll(s)].map((e) => e.textContent).join('\n');
  return [...text.matchAll(/\[\s*(\d+)\/\d+\]/g)].some((m) => Number(m[1]) > k);
}, [sel.anyPty, n], {timeout});
