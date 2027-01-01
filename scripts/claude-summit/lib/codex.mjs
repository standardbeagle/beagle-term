// OpenAI's Codex through codex-acp, in the /acp panel only (see claude.mjs): the check that an agent that sends other
// things than agy still works there. It has no side in a terminal and no task 9.
import {agy, holdOverAcp} from './agy.mjs';

export const codex = {
  ...agy,
  product: 'codex-acp',
  command: 'codex-acp',
  model: 'the default of Codex',
  wrapper: 'codex-wrapper.sh',
  env: () => ({SUMMIT_CODEX: process.env.SUMMIT_CODEX}),
  panel: {
    ...agy.panel,
    open: (cwd, rest) => `/acp --cwd ${cwd} codex${rest ? ' ' + rest : ''}`,
    async planMode(chat) { await chat.getByTestId('acp-setting-collaboration_mode').locator('select').selectOption('plan'); return 'Collaboration mode'; },
  },
  sessions: {...agy.sessions, told: 'a real one, held minutes before', hold: ({wrapper, cwd, env}, prompts) => holdOverAcp(wrapper, [], cwd, env, prompts[0])},
  refusals: {configure() {}, start: async () => ({close() {}})},
};
