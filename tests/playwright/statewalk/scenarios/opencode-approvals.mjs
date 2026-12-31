// tests/Statewalk/models/browser/acp/opencode-approvals.kdl: a turn in which opencode asks for two tools, one after the other, and Stop.
export const fixture = 'an-opencode-turn-in-the-panel';

/** @param {{ chat: import('../chats.mjs').Chat, agents: Awaited<ReturnType<typeof import('../agents.mjs').startAgents>> }} world */
export async function start({ chat, agents }) {
  const agent = await chat.openWith(agents);
  await agent.do('holdCancel'); // opencode goes on after a cancel: its turn ends when the scenario says so.
  await chat.say('use two tools');
  await agent.hears('prompt', 1);

  const asked = new Set();
  const ask = (/** @type {string} */ name) => { asked.add(name); return agent.do('ask', { name }); };
  const allow = (/** @type {string} */ name) => chat.answer(name, true);
  const answersTo = (/** @type {string} */ name) => agent.heard.filter((h) => h.heard === 'answer' && h.name === name).map((h) => h.said);
  const heardCancel = () => agent.heard.some((h) => h.heard === 'cancel');

  return {
    actions: {
      'stop': async () => { await chat.stop(); await agent.hears('cancel', 1); },
      'end': () => agent.do('finish', { text: 'Done' }),
      'end-stopped': async () => {
        for (const name of asked) if (answersTo(name)[0] !== 'yes') await agent.do('callFails', { name });
        await agent.do('finish', { stopReason: 'cancelled' });
      },
      'ask': ask,
      'ask-stopped': ask,
      'ask-behind': ask,
      'allow': allow,
      'allow-stopped': allow,
      'refuse': (/** @type {string} */ name) => chat.answer(name, false),
    },
    /** @param {string} instance */
    async observe(instance) {
      const shown = await chat.shows();
      if (!shown) return { state: 'Gone' };
      if (instance === 'turn') return { state: !shown.working ? 'Over' : heardCancel() ? 'Stopping' : 'Working' };

      const cards = shown.asks.filter((card) => card.text.includes(`${instance}.txt`)).length;
      const answers = answersTo(instance);
      if (cards > 1 || answers.length > 1) return { state: `${cards} cards, answers: ${answers}` };
      if (answers[0] === 'released' || answers[0] === 'cancelled') return { state: shown.working || cards === 0 ? 'Released' : 'left on screen' };
      if (cards === 1) return { state: answers.length > 0 ? `shown after ${answers}` : 'Shown' };
      if (answers.length > 0) return { state: { yes: 'Allowed', no: 'Refused' }[answers[0]] ?? `heard ${answers}` };
      return { state: !asked.has(instance) ? 'Unasked' : shown.working ? 'Behind' : 'Unanswered' };
    },
  };
}
