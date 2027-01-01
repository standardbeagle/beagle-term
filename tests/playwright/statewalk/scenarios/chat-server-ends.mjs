// tests/Statewalk/models/browser/chat-server-ends.kdl: one chat in which a message was answered.
import { spoken, STILL } from '../chats.mjs';
import { waitUntil } from '../statewalk-io.mjs';

export const fixture = 'a-chat-with-a-conversation';

/** @param {{ chat: import('../chats.mjs').Chat, agents: import('../agents.mjs').Agents }} world */
export async function start({ chat, agents }) {
  let agent = await chat.openWith(agents);
  /** What was said, in order, and whether it was answered. @type {{ text: string, answered: boolean }[]} */
  const said = [];
  let count = 0;
  /** How often the agent said that it is still at the last message. */
  let still = 0;
  /** What is typed and not sent: it stays through a reload, a new server and a start over, until it is sent. */
  let draft = '';
  const works = () => !agent.ended && said.length > 0 && !said[said.length - 1].answered;
  const speaksIfAtWork = async () => {
    if (!works()) return;
    await agent.do('say', { text: STILL });
    still++;
  };
  const say = async () => {
    const heard = agent.prompts.length;
    said.push({ text: `m${++count}`, answered: false });
    await chat.say(said[said.length - 1].text);
    await agent.hears('prompt', heard + 1);
    draft = '';
    still = 0;
  };
  const answer = async () => {
    const last = said[said.length - 1];
    await agent.do('finish', { text: `The answer to ${last.text}` });
    last.answered = true;
  };
  await say();
  await answer();
  await waitUntil('the first answer to show', () => chat.shows(), (s) => !!s && !s.working && s.entries.some((e) => e.text.startsWith('The answer to m1')));

  let closed = false;
  let endedAt = -Infinity;
  /** An agent that ended by itself can be resumed for two seconds more (ExitGrace), and nothing outside shows when that is over. */
  const nothingToResume = () => waitUntil('its resume record to be gone', () => performance.now() - endedAt, (ms) => ms > 4_500);

  const reload = async () => {
    await nothingToResume();
    await chat.layoutKept();
    await chat.page.goto('/');
    await chat.restored();
    await speaksIfAtWork();
  };
  const serverEnds = async () => {
    await nothingToResume();
    await chat.layoutKept();
    await chat.reconnect();
    const { restartSessionDaemon } = await import('../../fixtures/session-daemons.mjs');
    if ((await restartSessionDaemon()).length !== 1) throw new Error('not one session server to end');
    await chat.restored();
  };
  /** The server leaves the note the next one takes a CLI over by once a second (CrashNotes.Interval), and nothing outside shows it. */
  const serverCrashes = async () => {
    if (!agent.ended) await waitUntil('the CLI to have run through two notes', () => performance.now() - agent.began, (ms) => ms > 2_500);
    await chat.linkLost(serverEnds, !agent.ended);
    await speaksIfAtWork();
  };
  return {
    actions: {
      'say': say,
      'answer': answer,
      'agent-ends': async () => {
        draft = 'typed, not sent';
        await chat.composer.fill(draft);
        await agent.do('exit');
        endedAt = performance.now();
      },
      // Which of the two the product promises is the chat's: the other is unsupported, and its scenarios are not checked.
      ...(chat.kind === 'claude' ? { 'server-crashes': serverCrashes } : { 'server-ends': serverEnds }),
      'reload': reload,
      'close': async () => {
        await chat.end();
        closed = true;
      },
      'resume': async () => {
        await chat.resume();
        agent = await agents.only();
        // A resumed /claude knows the conversation, and its panel starts empty.
        if (chat.kind === 'claude') said.length = 0;
      },
      'start-over': async () => {
        await chat.resume();
        agent = await agents.only();
        said.length = 0;
      },
    },
    async observe() {
      const shown = await chat.shows();
      if (closed && !shown && await chat.rows.count() === 0) {
        const left = agents.running().length;
        return { state: left === 0 ? 'Closed' : 'ClosedButItsAgentRuns', fields: { agents: left } };
      }
      if (!shown) return { state: `NoPanel(${await chat.rows.evaluateAll((all) => all.map((row) => row.getAttribute('data-status')))})` };
      const fields = { agents: agents.running().length };
      // The stand-in of /claude says which conversation it goes on with.
      const { words, still: heard } = spoken(shown.entries.filter((e) => !e.text.startsWith('Resumed session: ')));
      const right = said.flatMap((m) => m.answered ? [m.text, `The answer to ${m.text}`] : [m.text]);
      if (words.join() !== right.join()) return { state: `Mixed(${words})`, fields };
      if (works() && heard !== still) return { state: `Heard(${heard} of ${still})`, fields };
      const typed = await chat.composer.inputValue();
      if (typed !== draft) return { state: `Typed(${typed})`, fields };
      if (shown.offers) {
        const state = { 'Resume': 'CutOff', 'Start over': 'Over' }[shown.offers] ?? `Offers(${shown.offers})`;
        return { state: shown.takesMessages ? `${state}AndTakesMessages` : state, fields };
      }
      return { state: shown.working ? 'Works' : shown.takesMessages ? 'Rests' : `Neither(${shown.status})`, fields };
    },
  };
}
