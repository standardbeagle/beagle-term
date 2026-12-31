// tests/Statewalk/models/browser/claude-asks.kdl: a turn in which Claude asks for two files at once.
export const fixture = 'a-claude-chat-that-asks';

/** @param {{ chat: import('../chats.mjs').Chat, agents: import('../agents.mjs').Agents }} world */
export async function start({ chat, agents }) {
  const agent = await chat.openWith(agents);
  let sent = false;
  /** @type {Set<string>} */
  const asked = new Set();
  const ask = (/** @type {string} */ request) => { asked.add(request); return agent.do('ask', { name: request }); };

  return {
    actions: {
      send: () => { sent = true; return chat.say('Write two files'); },
      stop: () => chat.stop(),
      finish: () => agent.do('finish', { text: 'Done' }),
      asks: ask,
      asksToo: ask,
      allow: (/** @type {string} */ request) => chat.answer(request, true),
      deny: (/** @type {string} */ request) => chat.answer(request, false),
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      if (instance === 'turn') return { state: shown.working ? 'Working' : sent ? 'Over' : 'Before' };
      if (!asked.has(instance)) return { state: 'NotAsked' };
      const settled = agent.heard.find((h) => (h.heard === 'answer' || h.heard === 'withdrawn') && h.name === instance);
      const isShown = shown.asks.some((ask) => ask.text.includes(`${instance}.txt`));
      if (!settled) return { state: isShown ? 'Shown' : 'Behind' };
      const became = settled.heard === 'withdrawn' ? 'Withdrawn' : settled.said === 'yes' ? 'Allowed' : 'Denied';
      return { state: isShown ? `${became}, and still in the chat` : became };
    },
  };
}
