// Google's agy and the /acp panel, as the drivers need to know them (see claude.mjs).
import fs from 'node:fs';
import path from 'node:path';
import {spawn} from 'node:child_process';
import {startServer} from './mock-api.mjs';

/** One turn with the agent over ACP, as another program would hold it. Its id is not needed: the list is what is looked at. */
export async function holdOverAcp(program, args, cwd, env, prompt) {
  const child = spawn(program, args, {cwd, env, stdio: ['pipe', 'pipe', 'ignore']});
  const answers = new Map();
  let text = '', id = 0;
  child.stdout.on('data', (d) => {
    text += d;
    for (let end; (end = text.indexOf('\n')) >= 0; text = text.slice(end + 1)) {
      const said = JSON.parse(text.slice(0, end));
      if (!said.method) answers.get(said.id)?.(said);
    }
  });
  const ask = (method, params) => new Promise((resolve, reject) => {
    const n = ++id, late = setTimeout(() => reject(new Error(`the agent did not answer ${method}`)), 120_000);
    answers.set(n, (said) => { clearTimeout(late); if (said.error) reject(new Error(`${method}: ${said.error.message}`)); else resolve(said.result); });
    child.stdin.write(`${JSON.stringify({jsonrpc: '2.0', id: n, method, params})}\n`);
  });
  try {
    await ask('initialize', {protocolVersion: 1, clientCapabilities: {}});
    const {sessionId} = await ask('session/new', {cwd, mcpServers: []});
    await ask('session/prompt', {sessionId, prompt: [{type: 'text', text: prompt}]});
  } finally { child.stdin.end(); child.kill(); }
  return null;
}

/** Its state in a home folder: past the first start, with nothing agreed to and no setting changed but the colours. */
export function configure(home) {
  const dir = path.join(home, '.gemini/antigravity-cli');
  fs.mkdirSync(path.join(dir, 'cache'), {recursive: true});
  fs.writeFileSync(path.join(dir, 'cache/onboarding.json'), JSON.stringify({consumerOnboardingComplete: true, enterpriseOnboardingComplete: false, onboardingComplete: true}));
  fs.writeFileSync(path.join(dir, 'settings.json'), JSON.stringify({colorScheme: 'dark'}));
  return dir;
}

export const agy = {
  product: 'Antigravity CLI',
  command: 'agy',
  model: 'gemini-4-neon-high',
  wrapper: 'agy-wrapper.sh',
  env: () => ({SUMMIT_AGY: process.env.SUMMIT_AGY}),

  panel: {
    open: (cwd, rest) => `/acp --cwd ${cwd} agy${rest ? ' ' + rest : ''}`,
    layer: '.acp-layer',
    /** A plan has the card that `/claude` has. */
    permission: '.acp-permission:not(:has(.acp-question)), .permission-overlay:has([data-testid="acp-plan"])',
    approve: '.acp-option-btn:not(.deny), .approve-btn >> nth=0', deny: '.acp-option-btn:text-matches("reject|deny|^no", "i")',
    question: '.acp-permission:has(.acp-question)',
    prepareHome() {},
    async planMode(chat) { await chat.getByTestId('acp-setting-mode').locator('select').selectOption('plan'); return 'Mode'; },
  },

  terminal: {
    /** "esc to cancel" also stands under a prompt; then the line says that it needs the user. */
    busy: /^(esc to cancel|\? for shortcuts.*\d+ subagents?)(?!.*needs you)/m,
    prompt: /^\s*> \d\. [\s\S]*↑\/↓ Navigate|ctrl\+k approve/m,
    started: /Do you trust|\? for shortcuts/,
    answering: /^\s+1\. /m,
    planMode: /\bplan · /,
    trusts: (screen) => /Do you trust/.test(screen),
    trust: (ui) => ui.press('Enter'),
    approve: (ui, screen) => ui.press(/ctrl\+k approve/.test(screen) ? 'Control+k' : 'Enter'),
    /** The plan is a file to review: a comment on it, the changed plan, and the approval. Prompts are answered by `settle`. */
    async reviewPlan({ui, ev, settle}, reason) {
      const open = async (shot) => {
        // It opens the list of plans, or the plan itself.
        await ui.say('/artifact'); await ui.sleep(1000); await ui.waitFor(/approve reject|c comment/);
        if (!/c comment/.test(ui.screen())) await ui.press('Enter');
        await ui.waitFor(/c comment/); await ev.shot(shot);
      };
      await open('plan-opened');
      await ui.press('c'); await ui.sleep(500); await ui.type(reason); await ev.shot('comment-typed'); await ui.press('Enter');
      await ui.sleep(500); await ui.press('Escape'); await ui.waitFor(/y send/); await ev.shot('send-comment'); await ui.press('y');
      await ui.sleep(1500); await settle(); await ev.shot('plan-changed');
      await open('changed-plan-opened');
      await ui.press('Escape'); await ui.waitFor(/approve reject/); await ev.shot('approve-or-reject'); await ui.press('y');
      await ui.sleep(1500); await settle();
    },
    async answerQuestion({ui, ev}, screen) {
      if (!/Question 3\/3/.test(screen)) { await ui.press('ArrowDown'); return ui.press('Enter'); }
      await ui.press('Space'); await ui.press('ArrowDown'); await ui.press('Space');
      await ev.shot('several-chosen'); await ui.press('Enter');
    },
    async findInChat({ui, ev}) {
      await ui.press('Control+o'); await ui.sleep(1200); await ev.shot('transcript-view');
      await ui.press('Control+o'); await ui.press('Control+Home'); await ui.sleep(800); await ev.shot('top-of-the-chat');
      ev.note('agy names no search in a conversation in its help');
    },
    picture: 'agy names the file in the message; with a clipboard it would take the picture itself (Ctrl+V)',
  },

  sessions: {
    told: 'a real one, held minutes before; agy keeps its times in a database of its own, so it is not dated back',
    /** Only the first question for the panel: the second needs an approval. Not with `agy -p`: its own list leaves those out. */
    hold: ({wrapper, cwd, env}, prompts) => holdOverAcp(wrapper, ['acp'], cwd, env, prompts[0]),
    backdateAll() {},
  },

  refusals: {
    staged: 'an expired sign-in (401)',
    /** agy checks a made-up token with Google before it gets as far as a limit, and the real sign-in never goes to a stand-in. */
    noLimit: 'NOT POSSIBLE on either side: a used-up limit. agy gets that far only with a real sign-in, which is never sent to a stand-in.',
    start: () => startServer(() => ({status: 401, body: {error: {code: 401, message: 'Request had invalid authentication credentials.', status: 'UNAUTHENTICATED'}}})),
    configure(home) {
      fs.writeFileSync(path.join(configure(home), 'antigravity-oauth-token'), JSON.stringify({
        token: {access_token: 'not-a-real-token', token_type: 'Bearer', refresh_token: 'not-a-real-token', expiry: '2036-01-01T00:00:00Z', expires_in: 3599},
        auth_method: 'consumer', id_token_email: 'demo@example.com'}), {mode: 0o600});
    },
  },
};
