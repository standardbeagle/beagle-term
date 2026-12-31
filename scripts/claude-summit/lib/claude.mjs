// Claude Code and the /claude panel, as the drivers need to know them. An agent is one description like this one;
// the drivers in this folder and the tasks take it and name no agent themselves.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {startServer} from './mock-api.mjs';

/** The Claude API's refusals: an expired sign-in (401) or a used-up limit (429). */
function refuse(mode, url) {
  if (!url.startsWith('/v1/messages')) return {status: 404, body: {}};
  const reset = Math.floor(Date.now() / 1000) + 2 * 3600;
  const [status, type, message, headers] = mode === '401'
    ? [401, 'authentication_error', 'OAuth token has expired. Please obtain a new token or refresh your existing token.', {}]
    : [429, 'rate_limit_error', "This request would exceed your account's rate limit. Please try again later.", {
        'anthropic-ratelimit-unified-status': 'rejected', 'anthropic-ratelimit-unified-reset': String(reset),
        'anthropic-ratelimit-unified-representative-claim': 'five_hour', 'anthropic-ratelimit-unified-5h-status': 'rejected',
        'anthropic-ratelimit-unified-5h-reset': String(reset), 'anthropic-ratelimit-unified-5h-utilization': '1',
        'retry-after': '7200', 'x-should-retry': 'false'}];
  return {status, body: {type: 'error', error: {type, message}}, headers: {'request-id': 'req_mock', ...headers}};
}

/** Where Claude Code keeps a directory's sessions. */
const sessionDir = (cwd) => path.join('/home/demo/.claude/projects', fs.realpathSync(cwd).replace(/[^a-zA-Z0-9]/g, '-'));

/** Moves every timestamp of a session back, so it reads as yesterday's. The conversation itself is real. */
function backdate(cwd, sessionId, hours = 26) {
  const f = path.join(sessionDir(cwd), `${sessionId}.jsonl`);
  const lines = fs.readFileSync(f, 'utf8').split('\n').filter(Boolean).map((l) => {
    const o = JSON.parse(l);
    if (o.timestamp) o.timestamp = new Date(Date.parse(o.timestamp) - hours * 3600e3).toISOString();
    return JSON.stringify(o);
  });
  fs.writeFileSync(f, lines.join('\n') + '\n');
  const t = Date.now() / 1000 - hours * 3600;
  fs.utimesSync(f, t, t);
}

export const claude = {
  product: 'Claude Code',
  /** The program's name, which is also what the user types in a terminal. */
  command: 'claude',
  model: 'haiku',
  wrapper: 'claude-wrapper.sh',
  /** What the wrapper needs besides the model and the refusals. */
  env: () => ({SUMMIT_CLAUDE: process.env.SUMMIT_CLAUDE}),

  panel: {
    open: (cwd, rest) => `/claude --cwd ${cwd}${rest ? ' ' + rest : ''}`,
    layer: '.claude-layer',
    permission: '.permission-overlay', approve: '.approve-btn', deny: '.deny-btn',
    question: '.question-overlay',
    /** Brings the keyboard to the card from the message box; then a number answers. */
    reachKey: 'Alt+a',
    /** The app has a home of its own in the demo stack; it finds the agent's conversations where the agent keeps them. */
    prepareHome(home) {
      fs.mkdirSync(path.join(home, '.claude'), {recursive: true});
      fs.symlinkSync('/home/demo/.claude/projects', path.join(home, '.claude/projects'));
    },
    /** Chooses plan mode; the name of the list it is in. */
    /** The plan comes as a card that asks for it. */
    plan: {asked: true},
    async planMode(chat) { await chat.locator('label.claude-config', {hasText: 'Permissions'}).locator('select').selectOption('plan'); return 'Permissions'; },
  },

  terminal: {
    busy: /esc to interrupt|\besc to stop\b/i,
    /** Needs a choice on the screen: an answer may ask "Do you want me to...?" too. */
    prompt: /((Do you want|Would you like to proceed)[\s\S]*❯ \d\. |Enter to select|Ready to submit|\[ Start \]|❯ 1\. )/,
    started: /trust|❯|\? for shortcuts/i,
    /** The answer has begun. */
    answering: /^● /m,
    planMode: /plan mode on/i,
    trusts: (screen) => /trust/i.test(screen) && /❯ 1\. |Yes/.test(screen),
    async trust(ui) {
      if (/❯ No, exit/.test(ui.screen())) await ui.press('ArrowDown');
      await ui.press('Enter');
    },
    /** Says yes to what the screen asks. */
    approve: (ui) => ui.press('Enter'),
    /** Answers a plan with a change to it; false when this prompt offers no way to say one. */
    async changePlan({ui, ev}, screen, reason) {
      if (/to comment/i.test(screen)) {
        await ui.press('ArrowRight'); await ui.sleep(500); await ev.shot('comment-opened');
        await ui.type(reason); await ev.shot('reason-typed'); await ui.press('Enter');
        await ui.sleep(1500); await ev.shot('reason-sent');
        return true;
      }
      const change = screen.match(/(\d)\. .*(tell claude|type here|change|keep planning)/i);
      if (!change) return false;
      await ui.press(change[1]); await ui.sleep(500);
      await ui.type(reason); await ev.shot('reason-typed'); await ui.press('Enter');
      return true;
    },
    /** The second answer of the first two questions, the first two of the third. */
    async answerQuestion({ui, ev}, screen, n) {
      if (/submit answers|ready to submit/i.test(screen)) return ui.press('Enter');
      if (n <= 2) { await ui.press('ArrowDown'); return ui.press('Enter'); }
      if (n === 3) {
        await ui.press('Enter'); await ui.press('ArrowDown'); await ui.press('Enter');
        await ev.shot('several-chosen'); return ui.press('ArrowRight');
      }
      await ui.press('Enter');
    },
    /** Looks for turn 3 of a long chat. */
    async findInChat({ui, ev}) {
      await ui.press('Control+o'); await ui.sleep(1200); await ev.shot('transcript-view');
      await ui.type('/turn 3'); await ui.press('Enter'); await ui.sleep(800); await ev.shot('search-in-transcript');
      await ui.press('Escape'); await ui.press('Escape'); await ui.sleep(800);
    },
    picture: 'Claude Code attaches it the same way as a picture from the clipboard',
  },

  sessions: {
    /** What the evidence says of yesterday's session. */
    told: 'a real one, held just before and dated back 26 hours',
    /** A real conversation held now without a window and dated back 26 hours; its id. */
    hold({cwd, run}, prompts) {
      const id = crypto.randomUUID();
      prompts.forEach((p, i) => run(['-p', i ? '--resume' : '--session-id', id, p]));
      backdate(cwd, id);
      return id;
    },
    /** Dates back every conversation held in this directory. */
    backdateAll(cwd) {
      for (const f of fs.readdirSync(sessionDir(cwd))) if (f.endsWith('.jsonl')) backdate(cwd, f.slice(0, -6));
    },
  },

  refusals: {
    staged: 'an expired sign-in (401), then a used-up limit (429)',
    start: () => startServer(refuse),
    /** A throwaway configuration that is past the first start. */
    configure: (dir) => fs.writeFileSync(path.join(dir, '.claude.json'), JSON.stringify({hasCompletedOnboarding: true, theme: 'dark', numStartups: 5})),
  },
};
