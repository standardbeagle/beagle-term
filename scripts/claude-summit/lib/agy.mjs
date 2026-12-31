// Google's agy and the /acp panel, as the drivers need to know them (see claude.mjs).
import fs from 'node:fs';
import path from 'node:path';
import {startServer} from './mock-api.mjs';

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
    permission: '.acp-permission:not(:has(.acp-question))',
    approve: '.acp-option-btn >> nth=0', deny: '.acp-option-btn:text-matches("reject|deny|^no", "i")',
    question: '.acp-permission:has(.acp-question)',
    prepareHome() {},
    /** A plan is a file and a message; no card asks for it. */
    plan: {
      asked: false, approveBySaying: 'I approve the plan. Build it.',
      /** The way a user finds it: the file's name in the last message is a link. */
      async look({ui, ev}, shot) {
        const link = ui.chat.locator('.message.assistant').getByText('implementation_plan.md').last();
        if (!await link.isVisible()) return ev.note('the message names no plan to open');
        await ui.click(link, 'the name of the plan in the message'); await ui.sleep(2500);
        const close = ui.page.locator('[data-panel-close]:text-is("Close")').filter({visible: true}).first();
        const opened = await close.isVisible();
        await ev.shot(shot);
        if (!opened) return ev.note('nothing opened');
        const viewer = ui.page.locator('.viewer-overlay').filter({visible: true}).first();
        if (await viewer.count()) ev.note(`what opened:\n\n\`\`\`text\n${(await viewer.innerText()).slice(0, 3000)}\n\`\`\``);
        await ui.click(close, 'Close'); await ui.sleep(700);
      },
    },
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
    /** Only the first question for the panel: the second needs an approval, which agy can't ask for without a screen. */
    hold({run}, prompts) { run(['-p', prompts[0]]); return null; },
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
