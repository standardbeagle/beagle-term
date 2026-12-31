// tests/Statewalk/models/browser/claude-asks.kdl: a turn in which Claude asks for two files at once.
export const fixture = 'a-claude-chat-that-asks';

const pathOf = (/** @type {string} */ request) => `/work/${request}.txt`;

/** @param {{ chat: import('../chats.mjs').Chat, agent: import('../agents.mjs').Agent }} world */
export function start({ chat, agent }) {
  let sent = false;
  /** @type {Set<string>} */
  const asked = new Set();
  const ask = (/** @type {string} */ request) => { asked.add(request); return agent.do('ask', { id: request, path: pathOf(request) }); };

  return {
    actions: {
      send: () => { sent = true; return chat.say('Write two files'); },
      stop: () => chat.stop(),
      finish: () => agent.do('finish', { text: 'Done' }),
      asks: ask,
      asksToo: ask,
      allow: () => chat.answer('Approve'),
      deny: () => chat.answer('Deny'),
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      if (instance === 'turn') return { state: shown.working ? 'Working' : sent ? 'Over' : 'Before' };
      if (!asked.has(instance)) return { state: 'NotAsked' };
      const settled = agent.heard.find((h) => (h.heard === 'answer' || h.heard === 'withdrawn') && h.id === instance);
      const isShown = shown.asks.includes(pathOf(instance));
      if (!settled) return { state: isShown ? 'Shown' : 'Behind' };
      const became = settled.heard === 'withdrawn' ? 'Withdrawn' : settled.behavior === 'allow' ? 'Allowed' : 'Denied';
      return { state: isShown ? `${became}, and still in the chat` : became };
    },
  };
}
