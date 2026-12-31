// tests/Statewalk/models/browser/chat-life.kdl: a desktop with a shell, on which two chats of one kind are opened.
import { spoken, STILL } from '../chats.mjs';
import { waitUntil } from '../statewalk-io.mjs';

export const fixture = 'a-desktop-with-a-shell';

/** @param {{ chat: import('../chats.mjs').Chat, agents: import('../agents.mjs').Agents }} world */
export async function start({ chat, agents }) {
  const { page } = chat;
  /** The chats opened, by name: their row in the rail and their agent. @type {Record<string, { row: string, agent: import('../agents.mjs').Agent, said: number, works: boolean, still: number, ended?: boolean }>} */
  const open = {};
  const desk = page.locator('.children[data-active]');
  const rows = desk.locator('[data-testid="process-row"][data-process-type="agent"]');
  const rowOf = (/** @type {string} */ name) => rows.and(page.locator(`[data-process-id="${open[name].row}"]`));
  const rowIds = () => rows.evaluateAll((all) => all.map((row) => row.getAttribute('data-process-id') ?? ''));

  const reload = async () => {
    await chat.layoutKept();
    await page.goto('/');
    await chat.restored();
  };
  /** What happens to the page, and then its agent says something if it is in a turn. @param {() => Promise<unknown>} happens */
  const heardAfter = (happens) => async (/** @type {string} */ name) => {
    await happens();
    if (!open[name].works) return;
    await open[name].agent.do('say', { text: STILL });
    open[name].still++;
  };
  return {
    actions: {
      'open': async (/** @type {string} */ name) => {
        const before = await rowIds();
        const running = agents.running();
        await chat.toShell();
        await chat.open();
        const [row] = await waitUntil('its row in the rail', async () => (await rowIds()).filter((id) => !before.includes(id)), (now) => now.length === 1);
        const [agent] = await waitUntil('its agent', () => agents.running().filter((a) => !running.includes(a)), (now) => now.length === 1);
        open[name] = { row, agent, said: 0, works: false, still: 0 };
      },
      'say': async (/** @type {string} */ name) => {
        await chat.say(`${name}${++open[name].said}`);
        await open[name].agent.hears('prompt', open[name].said);
        open[name].works = true;
        open[name].still = 0;
      },
      'answer': async (/** @type {string} */ name) => {
        await open[name].agent.do('finish', { text: `The answer to ${name}${open[name].said}` });
        open[name].works = false;
      },
      'put-away': () => chat.putAway(),
      'look': (/** @type {string} */ name) => rowOf(name).click(),
      'reload': heardAfter(reload),
      'other-desktop': heardAfter(() => chat.otherDesktopAndBack()),
      'link-drops': heardAfter(() => chat.linkLost(() => chat.dropLink(), agents.running().length > 0)),
      'agent-ends': async (/** @type {string} */ name) => {
        await open[name].agent.do('exit');
        open[name].works = false;
      },
      'end': async (/** @type {string} */ name) => {
        await chat.end();
        open[name].ended = true;
      },
    },
    /** @param {string} name */
    async observe(name) {
      const it = open[name];
      if (!it) return { state: 'None', fields: { said: 0, answered: 0, heard: 0 } };
      const heard = it.agent.prompts.length;
      const known = Object.values(open).map((o) => o.agent);
      if (agents.running().some((agent) => !known.includes(agent))) return { state: 'ASecondAgent' };

      const row = await rowOf(name).evaluateAll(([e]) => e && { front: e.getAttribute('data-foreground') === 'true', status: e.getAttribute('data-status') ?? '' });
      if (!row) return { state: it.ended && it.agent.ended ? 'Closed' : it.agent.ended ? 'NotInTheRail' : 'NotInTheRailButRunning', fields: { heard } };
      if (!row.front) {
        const away = { quiet: 'Rests', working: 'Works', disconnected: 'Gone', ended: 'Gone' }[row.status] ?? `ShownAs(${row.status})`;
        return { state: `Away${away}${(away === 'Gone') === it.agent.ended ? '' : it.agent.ended ? 'ButItsAgentIsGone' : 'ButItsAgentRuns'}`, fields: { heard } };
      }

      const shown = await chat.shows();
      if (!shown) return { state: 'InFrontWithNoPanel' };
      const { words, still } = spoken(shown.entries);
      const said = words.filter((w) => new RegExp(`^${name}\\d+$`).test(w));
      const answers = words.filter((w) => w.startsWith(`The answer to ${name}`));
      // Every message once, in order, each answer after its own, and nothing of the other chat's.
      const right = said.flatMap((w) => [w, `The answer to ${w}`]).filter((w) => said.includes(w) || answers.includes(w));
      if (words.join() !== right.join() || said.some((w, i) => w !== `${name}${i + 1}`)) return { state: `Mixed(${words})` };
      if (it.works && still !== it.still) return { state: `Heard(${still} of ${it.still})` };
      const state = it.agent.ended ? (shown.takesMessages ? 'GoneAndTakesMessages' : 'Gone') : shown.working ? 'Works' : shown.takesMessages ? 'Rests' : `Neither(${shown.status})`;
      return { state: `Front${state}`, fields: { said: said.length, answered: answers.length, heard } };
    },
  };
}
