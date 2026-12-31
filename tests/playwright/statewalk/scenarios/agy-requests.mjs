// tests/Statewalk/models/browser/acp/agy-requests.kdl: a turn of Antigravity in an open /acp chat, and the requests it makes side by side. The
// stand-in says what the real agy says, in its order (tests/fixtures/agy-channel): the tool call back to `pending`, the request with
// the options `allow` and `deny` or the question's form, the call's last update, and the prompt's answer.
import { waitUntil } from '../statewalk-io.mjs';

export const fixture = 'an-agy-turn';
/** The model's second request is a question, its first an approval. */
const QUESTION = 'request2';

/** @param {{ chat: import('../chats.mjs').Chat, agents: import('../agents.mjs').Agents }} world */
export async function start({ chat, agents }) {
  const agent = await chat.openWith(agents);
  await agent.do('holdCancel'); // agy may ask once more after a cancel: its turn ends when the scenario says so.
  await chat.say('go');
  await agent.hears('prompt', 1);
  const card = chat.panel.locator('.acp-permission');

  /** @type {string[]} */
  const asked = [];
  let ended = false;
  const update = (/** @type {object} */ more) => agent.do('update', { update: { sessionUpdate: 'tool_call_update', ...more } });
  const call = (/** @type {string} */ ask) => ask === QUESTION
    ? { toolCallId: ask, name: 'ask_question', kind: 'other', title: ask }
    : { toolCallId: ask, name: 'run_command', kind: 'execute', title: ask, rawInput: { CommandLine: `touch ${ask}` } };

  async function asks(/** @type {string} */ ask) {
    await update({ ...call(ask), sessionUpdate: 'tool_call', status: 'in_progress' });
    await update({ ...call(ask), status: 'pending' });
    await agent.do('request', ask === QUESTION ? {
      key: ask, method: 'elicitation/create',
      params: { toolCallId: ask, mode: 'form', message: ask, requestedSchema: { type: 'object', required: ['q1'], properties: {
        q1: { type: 'string', title: 'Which colour?', oneOf: [{ const: 'red', title: 'red' }, { const: 'blue', title: 'blue' }] },
        q1_other: { type: 'string', title: 'Other' },
      } } },
    } : {
      key: ask, method: 'session/request_permission',
      params: { toolCall: { ...call(ask), sessionUpdate: 'tool_call', status: 'pending' },
        options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }] },
    });
    asked.push(ask);
  }

  /** What agy got for its request: the first answer is the one that counts. @param {string} ask */
  const got = (ask) => agent.heard.find((h) => h.heard === 'answer' && h.key === ask);

  /** Presses a button of the request on screen, once agy's next step can only be a consequence of it. @param {string} ask @param {string} button */
  async function press(ask, button) {
    await chat.pressesCount();
    await card.getByRole('button', { name: button, exact: true }).click();
    await waitUntil(`agy to get the answer to ${ask}`, () => got(ask), (answer) => answer !== undefined, 5_000).catch(() => {});
  }

  async function goOn(/** @type {string} */ ask, /** @type {string} */ status) {
    await update({ ...call(ask), status: 'in_progress' });
    await update({ ...call(ask), status });
  }

  return {
    actions: {
      asks, asksBehind: asks,
      async agree(/** @type {string} */ ask) {
        if (ask === QUESTION) await card.getByText('blue', { exact: true }).click();
        await press(ask, ask === QUESTION ? 'Answer' : 'Allow');
        await goOn(ask, 'completed');
      },
      async refuse(/** @type {string} */ ask) {
        await press(ask, ask === QUESTION ? 'Decline' : 'Deny');
        if (ask === QUESTION) await goOn(ask, 'completed');
        else await update({ ...call(ask), status: 'failed' });
      },
      async stop() {
        await chat.stop();
        await agent.hears('cancel', 1);
      },
      async ends() {
        await agent.do('end', { result: { stopReason: 'end_turn', usage: { inputTokens: 1, outputTokens: 1, totalTokens: 2 } } });
        ended = true;
      },
      async endsStopped() {
        for (const ask of asked) if (!said(got(ask))) await update({ ...call(ask), status: 'failed' });
        await agent.do('end', { result: { stopReason: 'cancelled' } });
        ended = true;
      },
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      if (instance === 'turn') return { state: !shown.working ? 'Ended' : agent.heard.some((h) => h.heard === 'cancel') ? 'Stopping' : 'Running' };
      const onScreen = shown.asks.some((each) => each.text.includes(instance));
      const answer = got(instance);
      if (answer) return { state: !onScreen ? said(answer) ?? 'TakenBack' : said(answer) ? 'AnsweredAndOnScreen' : 'Left' };
      if (onScreen) return { state: 'Shown' };
      if (!asked.includes(instance)) return { state: 'Unasked' };
      // Its turn is over, and agy has given it up.
      if (ended) return { state: 'TakenBack' };
      // Behind the other one. With nothing on screen the user is never told.
      return { state: shown.asks.length ? 'Waits' : 'Lost' };
    },
  };
}

/** The user's word in an answer agy got; null for any other end of the request. @param {any} answer */
function said(answer) {
  const word = answer?.result?.outcome?.optionId ?? answer?.result?.action;
  if (word === 'allow') return 'Agreed';
  if (word === 'accept') return answer.result.content?.q1 === 'blue' ? 'Agreed' : `Agreed to ${JSON.stringify(answer.result.content)}`;
  return word === 'deny' || word === 'decline' ? 'Refused' : null;
}
