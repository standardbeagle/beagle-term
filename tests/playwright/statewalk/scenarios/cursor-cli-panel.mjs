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
};
/** Cursor's own requests, by the text of the card each comes up as. */
const own = {
  question: { title: 'About the rooms', method: 'cursor/ask_question', params: { title: 'About the rooms', questions: [
    { id: 'rooms', prompt: 'Which rooms?', options: [{ id: 'hall', label: 'Hall' }, { id: 'attic', label: 'Attic' }], allowMultiple: true },
    { id: 'colour', prompt: 'Which colour?', options: [{ id: 'blue', label: 'Blue' }, { id: 'green', label: 'Green' }], allowMultiple: false },
  ] } },
  plan: { title: 'Tidy the rooms', method: 'cursor/create_plan', params: { name: 'Tidy the rooms', overview: 'Tidy up', plan: STEP, todos: [], isProject: false, phases: [] } },
};
const ANSWERS = JSON.stringify([{ questionId: 'rooms', selectedOptionIds: ['hall', 'attic'] }, { questionId: 'colour', selectedOptionIds: ['green'] }]);
/** @typedef {keyof typeof requests | keyof typeof own} Asked */
/** @type {Record<string, string>} */
const outcomes = { 'allow-once': 'Once', 'allow-always': 'Always', 'reject-once': 'Rejected' };
const titleOf = (/** @type {Asked} */ name) => ({ ...requests, ...own })[name].title;

/** @param {{ chat: import('../chats.mjs').Chat, agents: import('../agents.mjs').Agents }} world */
export async function start({ chat, agents }) {
  const agent = await chat.openWith(agents);
  await agent.do('holdCancel'); // Cursor may go on for ten seconds after a cancel: its turn ends when the scenario says so.
  const heard = (/** @type {string} */ what) => agent.heard.some((h) => h.heard === what);
  const answerTo = (/** @type {string} */ key) => agent.heard.find((h) => h.heard === 'answer' && h.key === key);
  const card = chat.panel.locator('.acp-permission');

  const update = (/** @type {object} */ what) => agent.do('update', { update: what });
  const say = (/** @type {string} */ text) => update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
  const end = (/** @type {string} */ stopReason) => agent.do('end', { result: { stopReason } });

  /** @type {Set<string>} */
  const asked = new Set();

  async function ask(/** @type {keyof typeof requests} */ name) {
    const { title, kind, options } = requests[name];
    asked.add(name);
    await agent.do('request', { key: name, method: 'session/request_permission',
      params: { options, toolCall: { toolCallId: `tool-${name}`, title, kind, status: 'pending' } } });
  }
  async function askOwn(/** @type {keyof typeof own} */ name) {
    const { method, params } = own[name];
    asked.add(name);
    await agent.do('request', { key: name, method, params: { toolCallId: `tool-${name}`, ...params } });
  }
  /** The user presses a button of the card, which has to be the one the model names. @param {Asked} name @param {string} button */
  async function press(name, button) {
    const shown = card.filter({ hasText: titleOf(name) });
    if (await shown.count() === 0) return false;
    if (await chat.page.locator('[data-testid="question-changed"].said').count() > 0) await chat.page.waitForTimeout(HOLD_MS);
    await shown.getByRole('button', { name: button, exact: true }).click();
    return true;
  }

  return {
    actions: {
      send: async () => {
        await chat.say(PROMPT);
        await agent.hears('prompt', 1);
      },
      ends: async () => { await say(DONE); await end('end_turn'); },
      meetsLimit: async () => { await say(LIMIT); await end('end_turn'); },
      stop: () => chat.stop(),
      stopped: () => end('cancelled'),
      exits: () => agent.do('exit'),
      asksToEdit: () => ask('edit'),
      asksToFetch: () => ask('fetch'),
      asksToFetchToo: () => ask('fetch'),
      asksQuestion: () => askOwn('question'),
      proposesPlan: () => askOwn('plan'),
      acceptPlan: () => press('plan', 'Accept plan'),
      rejectPlan: () => press('plan', 'Reject plan'),
      allowEdit: () => press('edit', 'Allow once'),
      rejectEdit: () => press('edit', 'Reject'),
      allowFetch: () => press('fetch', 'Allow once'),
      alwaysAllowFetch: () => press('fetch', 'Allow always'),
      answer: async () => {
        const form = card.filter({ hasText: titleOf('question') });
        if (await form.count() === 0) return false;
        for (const choice of ['Hall', 'Attic', 'Green']) await form.getByLabel(choice, { exact: true }).check();
        await form.getByTestId('acp-question-submit').click();
        return true;
      },
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      const cancelled = heard('cancel');
      if (instance === 'turn') {
        const says = (/** @type {string} */ by, /** @type {string} */ text) => shown.entries.some((e) => e.by === by && (e.text === text || (by === 'assistant' && e.text.endsWith(text))));
        if (!says('user', PROMPT)) return { state: 'Unsent' };
        if (shown.working) return { state: cancelled ? 'Stopping' : 'Running' };
        if (agent.ended) return { state: 'Lost' };
        return { state: says('assistant', DONE) ? 'Answered' : says('assistant', LIMIT) ? 'Limited' : cancelled ? 'Stopped' : 'Over, and nothing says why' };
      }
      const name = /** @type {Asked} */ (instance);
      if (!asked.has(name)) return { state: name === 'plan' ? 'Unmade' : 'Unasked' };
      // The user is asked about what they can read.
      if (name === 'plan' && !shown.entries.some((e) => e.by === 'assistant' && e.text.includes(STEP))) return { state: 'Unseen' };
      const cards = await card.allTextContents();
      const [up] = cards;
      if (cards.length > 1) return { state: 'Two cards at once' };
      if (up?.includes(titleOf(name))) return { state: 'Shown' };
      const answer = answerTo(name);
      if (answer?.result?.outcome.outcome === 'selected') return { state: outcomes[answer.result.outcome.optionId] ?? `Heard ${answer.result.outcome.optionId}` };
      if (answer?.result?.outcome.outcome === 'answered') return { state: JSON.stringify(answer.result.outcome.answers) === ANSWERS ? 'Answered' : `Heard ${JSON.stringify(answer.result)}` };
      if (answer?.result?.outcome.outcome === 'accepted') return { state: 'Accepted' };
      if (answer?.result?.outcome.outcome === 'rejected') return { state: 'Rejected' };
      // What a stopped turn left open is answered with an error or `cancelled`: a no in Cursor's own requests, where an error would be a yes.
      if (name in own && answer?.error) return { state: 'Assumed' };
      if (!shown.working) return { state: answer || agent.ended ? 'Withdrawn' : 'Unanswered' };
      return { state: up ? 'Waiting' : 'Lost' };
    },
  };
}
