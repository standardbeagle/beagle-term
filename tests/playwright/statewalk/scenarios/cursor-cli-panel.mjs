// tests/Statewalk/models/browser/acp/cursor-cli-panel.kdl: a turn of Cursor CLI in the real /acp panel. The stand-in agent sends what is
// written here, message by message, as Cursor CLI 2026.12.29-c9d2c23 does (docs/design/cursor-cli-channel/spec.md).
import { waitUntil } from '../statewalk-io.mjs';

export const fixture = 'cursor-cli-in-a-panel';

const PROMPT = 'Tidy up the project', DONE = 'All tidy.', LIMIT = 'Upgrade your plan to continue', STEP = 'Sort the notes';
/** The page takes no press this long after another question took the place of the one on screen (question-hold.svelte.ts). */
const HOLD_MS = 750;

const permission = [
  { optionId: 'allow-once', name: 'Allow once', kind: 'allow_once' },
  { optionId: 'allow-always', name: 'Allow always', kind: 'allow_always' },
  { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' },
];
const requests = {
  edit: { title: 'Edit notes.md', kind: 'edit', options: permission },
  fetch: { title: 'Fetch example.org', kind: 'fetch', options: permission },
  // Cursor's question, asked as a permission: every choice is an "allow once".
  question: { title: 'Which colour?', kind: 'other', options: [
    { optionId: 'blue', name: 'Blue', kind: 'allow_once' },
    { optionId: 'green', name: 'Green', kind: 'allow_once' },
    { optionId: '__ask_question_skip__', name: 'Skip', kind: 'reject_once' },
  ] },
};
/** @typedef {keyof typeof requests} Asked */
/** @type {Record<string, string>} */
const outcomes = { 'allow-once': 'Once', 'allow-always': 'Always', 'reject-once': 'Rejected', 'green': 'Answered' };

/** @param {{ chat: import('../chats.mjs').Chat, agents: import('../agents.mjs').Agents }} world */
export async function start({ chat, agents }) {
  const agent = await chat.openWith(agents);
  await agent.do('holdCancel'); // Cursor may go on for ten seconds after a cancel: its turn ends when the scenario says so.
  const heard = () => agent.heard.filter((h) => h.heard === 'wire').map((h) => h.message);
  const answerTo = (/** @type {string} */ id) => heard().find((m) => m.method === undefined && m.id === id);
  const prompt = () => heard().find((m) => m.method === 'session/prompt');
  const card = chat.panel.locator('.acp-permission-card');

  const send = (/** @type {object} */ message) => agent.do('wire', { message: { jsonrpc: '2.0', ...message } });
  const update = (/** @type {object} */ what) => send({ method: 'session/update', params: { sessionId: prompt().params.sessionId, update: what } });
  const say = (/** @type {string} */ text) => update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
  const end = (/** @type {string} */ stopReason) => send({ id: prompt().id, result: { stopReason } });

  /** @type {Set<string>} */
  const asked = new Set();
  let planned = false;

  async function ask(/** @type {Asked} */ name) {
    const { title, kind, options } = requests[name];
    asked.add(name);
    await send({ id: name, method: 'session/request_permission',
      params: { sessionId: prompt().params.sessionId, options, toolCall: { toolCallId: `tool-${name}`, title, kind, status: 'pending' } } });
  }
  /** A request of Cursor's own. The daemon does not know it and says so. @param {string} id @param {string} method @param {object} params */
  async function refused(id, method, params) {
    await send({ id, method, params: { toolCallId: `tool-${id}`, ...params } });
    const { error } = await waitUntil(`the answer to ${method}`, () => answerTo(id), (m) => m !== undefined);
    if (!error) throw new Error(`${method} was answered: Cursor now goes on by that answer, and this scenario has to as well`);
  }
  /** The user presses a button of the card, which has to be the one the model names. @param {Asked} name @param {string} button */
  async function press(name, button) {
    const shown = card.filter({ hasText: requests[name].title });
    if (await shown.count() === 0) return false;
    if (await chat.page.locator('[data-testid="question-changed"].said').count() > 0) await chat.page.waitForTimeout(HOLD_MS);
    await shown.getByRole('button', { name: button, exact: true }).click();
    return true;
  }

  return {
    actions: {
      send: async () => {
        await chat.say(PROMPT);
        await waitUntil('Cursor to hear the prompt', prompt, (p) => p !== undefined);
      },
      ends: async () => { await say(DONE); await end('end_turn'); },
      meetsLimit: async () => { await say(LIMIT); await end('end_turn'); },
      stop: () => chat.stop(),
      stopped: () => end('cancelled'),
      exits: () => agent.do('exit'),
      asksToEdit: () => ask('edit'),
      asksToFetch: () => ask('fetch'),
      asksToFetchToo: () => ask('fetch'),
      asksQuestion: async () => {
        await refused('ask', 'cursor/ask_question', { title: 'Colour',
          questions: [{ id: 'q0', prompt: requests.question.title, options: [{ id: 'blue', label: 'Blue' }, { id: 'green', label: 'Green' }], allowMultiple: false }] });
        await ask('question');
      },
      proposesPlan: async () => {
        await refused('plan', 'cursor/create_plan', { name: 'Tidy', overview: 'Tidy up', plan: `- ${STEP}`, todos: [], isProject: false, phases: [] });
        planned = true;
        await update({ sessionUpdate: 'plan', entries: [{ content: STEP, priority: 'medium', status: 'pending' }] });
      },
      allowEdit: () => press('edit', 'Allow once'),
      rejectEdit: () => press('edit', 'Reject'),
      allowFetch: () => press('fetch', 'Allow once'),
      alwaysAllowFetch: () => press('fetch', 'Allow always'),
      // The second choice: an answer that took the first would show.
      answer: () => press('question', 'Green'),
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      const cancelled = heard().some((m) => m.method === 'session/cancel');
      if (instance === 'turn') {
        const says = (/** @type {string} */ by, /** @type {string} */ text) => shown.entries.some((e) => e.by === by && e.text === text);
        if (!says('user', PROMPT)) return { state: 'Unsent' };
        if (shown.working) return { state: cancelled ? 'Stopping' : 'Running' };
        if (agent.ended) return { state: 'Lost' };
        return { state: says('assistant', DONE) ? 'Answered' : says('assistant', LIMIT) ? 'Limited' : cancelled ? 'Stopped' : 'Over, and nothing says why' };
      }
      if (instance === 'plan') {
        if (!planned) return { state: 'Unmade' };
        return { state: await chat.panel.locator('.plan-text', { hasText: STEP }).count() === 1 ? 'TakenAsAccepted' : 'Unseen' };
      }

      const name = /** @type {Asked} */ (instance);
      const cards = await card.allTextContents();
      const [up] = cards;
      if (cards.length > 1) return { state: 'Two cards at once' };
      if (up?.includes(requests[name].title)) return { state: 'Shown' };
      if (!asked.has(name)) return { state: 'Unasked' };
      const answer = answerTo(name);
      if (answer?.result?.outcome.outcome === 'selected') return { state: outcomes[answer.result.outcome.optionId] ?? `Heard ${answer.result.outcome.optionId}` };
      // The daemon answers what a stopped turn left open with an error, and Cursor takes that as a no.
      if (!shown.working) return { state: answer || agent.ended ? 'Withdrawn' : 'Unanswered' };
      return { state: up ? 'Waiting' : 'Lost' };
    },
  };
}
