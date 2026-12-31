// tests/Statewalk/models/browser/acp/copilot-cli-panel.kdl: a turn of GitHub Copilot CLI in an open /acp chat. The stand-in sends what the real program sends, in
// its order and with its options (tests/fixtures/copilot-cli-channel): a refusal ends both calls, "Always allow" runs both, and no request is
// ever taken back.
import { waitUntil } from '../statewalk-io.mjs';

export const fixture = 'a-copilot-turn-in-the-panel';

const REQUESTS = ['first', 'second'];
const OWN = 'the answer itself';
const SUBAGENTS = 'words of the subagent';
const REMARK = 'Warning: some skills exceeded the skill prompt budget.';
const options = [
  { optionId: 'allow_once', kind: 'allow_once', name: 'Allow once' },
  { optionId: 'allow_always', kind: 'allow_always', name: 'Always allow' },
  { optionId: 'reject_once', kind: 'reject_once', name: 'Deny' },
];

/** @param {{ chat: import('../chats.mjs').Chat, agents: Awaited<ReturnType<typeof import('../agents.mjs').startAgents>> }} world */
export async function start({ chat, agents }) {
  const agent = await chat.openWith(agents);
  await agent.do('holdCancel'); // The scenario ends the turn after a cancel, with the answer Copilot gives.
  await chat.say('go');
  await agent.hears('prompt', 1);

  /** The calls Copilot has not ended. @type {Set<string>} */
  const open = new Set();
  /** @type {Set<string>} */
  const asked = new Set();
  let spoke = false;
  const update = (/** @type {object} */ more) => agent.do('update', { update: more });
  const says = (/** @type {string} */ text, /** @type {object} */ more = {}) => update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text }, ...more });
  /** What Copilot got for its request. @param {string} ask */
  const got = (ask) => agent.heard.find((h) => h.heard === 'answer' && h.key === ask);

  async function asks(/** @type {string} */ ask) {
    const call = { toolCallId: ask, title: `touch ${ask}`, kind: 'execute', status: 'pending', rawInput: { command: `touch ${ask}`, commands: ['touch'] } };
    await update({ sessionUpdate: 'tool_call', ...call });
    await agent.do('request', { key: ask, method: 'session/request_permission', params: { toolCall: call, options } });
    asked.add(ask);
    open.add(ask);
  }

  /** Presses a button of the request on screen, and has Copilot end the calls that its answer ends. */
  async function press(/** @type {string} */ ask, /** @type {string} */ button, /** @type {string} */ status, /** @type {string[]} */ ends) {
    await chat.pressesCount();
    await chat.panel.locator('.acp-permission').filter({ hasText: ask }).getByRole('button', { name: button, exact: true }).click();
    await waitUntil(`Copilot to get the answer to ${ask}`, () => got(ask), (answer) => answer !== undefined, 5_000);
    for (const toolCallId of ends.filter((e) => open.has(e))) {
      await update({ sessionUpdate: 'tool_call_update', toolCallId, status });
      open.delete(toolCallId);
    }
  }

  return {
    actions: {
      asks, asksBeside: asks,
      allow: (/** @type {string} */ ask) => press(ask, 'Allow once', 'completed', [ask]),
      alwaysAllow: (/** @type {string} */ ask) => press(ask, 'Always allow', 'completed', REQUESTS),
      refuse: (/** @type {string} */ ask) => press(ask, 'Deny', 'failed', REQUESTS),
      async subagentSpeaks() {
        const marked = { _meta: { 'github.com/copilot': { agentId: 'subagent' } } };
        await update({ sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: SUBAGENTS }, ...marked });
        await says(SUBAGENTS, marked);
        await says(OWN);
        spoke = true;
      },
      ends: () => agent.do('end', { result: { stopReason: 'end_turn' } }),
      async stop() {
        await chat.stop();
        await agent.hears('cancel', 1);
        await agent.do('end', { result: { stopReason: 'cancelled' } });
        open.clear();
      },
      remarks: () => says(REMARK),
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      const has = (/** @type {string} */ text) => shown.entries.some((e) => e.text.includes(text));
      switch (instance) {
        // With a remark after its end, a chat at work is one that nothing will end.
        case 'turn': return { state: !shown.working ? 'Ended' : has(REMARK) ? 'Revived' : 'Running' };
        case 'answer': return { state: has(SUBAGENTS) ? 'Mixed' : has(OWN) ? 'Own' : spoke ? 'Folded' : 'None' };
        case 'remark': return { state: has(REMARK) ? 'Said' : 'Unsaid' };
        default: return { state: request(instance, shown.asks.map((card) => card.text)) };
      }
    },
  };

  /** @param {string} ask @param {string[]} onScreen */
  function request(ask, onScreen) {
    if (!asked.has(ask)) return 'Unasked';
    const answer = got(ask)?.result?.outcome?.optionId;
    const shown = onScreen.some((text) => text.includes(ask));
    if (shown) return open.has(ask) && !answer ? 'Shown' : 'Stale';
    if (answer) return answer === 'reject_once' ? 'Refused' : 'Allowed';
    if (!open.has(ask)) return 'TakenBack';
    // Behind the other one. With nothing on screen the user is never told.
    return onScreen.length ? 'Waits' : 'Dropped';
  }
}
