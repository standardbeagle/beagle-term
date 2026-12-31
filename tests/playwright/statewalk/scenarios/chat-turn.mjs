// tests/Statewalk/models/browser/chat-turn.kdl: one open chat, two prompts, and an agent that answers or fails.
export const fixture = 'an-open-chat';

/** @param {{ chat: import('../chats.mjs').Chat, agent: import('../agents.mjs').Agent }} world */
export function start({ chat, agent }) {
  return {
    actions: {
      send: (/** @type {string} */ prompt) => chat.say(prompt),
      answer: (/** @type {string} */ prompt) => agent.do('finish', { text: `The answer to ${prompt}` }),
      fail: (/** @type {string} */ prompt) => agent.do('fail', { text: `No answer to ${prompt}` }),
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      if (instance === 'chat') return { state: shown.working ? 'Working' : 'Idle', fields: { shown: shown.entries.map((e) => ` ${word(e)}`).join('') } };
      const at = shown.entries.findIndex((e) => e.by === 'user' && e.text === instance);
      if (at < 0) return { state: 'Unsent' };
      const after = shown.entries[at + 1];
      return { state: !after ? 'Working' : after.by === 'assistant' ? 'Answered' : 'Failed' };
    },
  };
}

/** @param {{ by: string, text: string }} entry */
function word({ by, text }) {
  if (by === 'user') return text;
  const answer = /^The answer to (\S+)$/.exec(text);
  const failure = /No answer to (\S+)/.exec(text);
  return answer && by === 'assistant' ? `${answer[1]}:answer` : failure ? `${failure[1]}:failure` : `${by}(${text})`;
}
