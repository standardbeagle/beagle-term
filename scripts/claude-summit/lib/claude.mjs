// Claude Code and the /claude panel, as the drivers need to know them. An agent is one description like this one;
// the drivers in this folder and the tasks take it and name no agent themselves.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {startMock} from './mock-api.mjs';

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
  wrapper: 'claude-wrapper.sh',
  /** What the wrapper needs besides the model and the refusals. */
  env: () => ({SUMMIT_CLAUDE: process.env.SUMMIT_CLAUDE}),

  panel: {
    open: (cwd, rest) => `/claude --cwd ${cwd}${rest ? ' ' + rest : ''}`,
    layer: '.claude-layer',
    permission: '.permission-overlay', approve: '.approve-btn', deny: '.deny-btn',
    question: '.question-overlay',
    planMode: (chat) => chat.locator('label.claude-config', {hasText: 'Permissions'}).locator('select').selectOption('plan'),
  },

  terminal: {
    busy: /esc to interrupt|\besc to stop\b/i,
    prompt: /(Do you want|Would you like to proceed|Enter to select|Ready to submit|\[ Start \]|❯ 1\. )/,
    started: /trust|❯|\? for shortcuts/i,
    /** The answer has begun. */
    answering: /^● /m,
    planMode: /plan mode on/i,
    trusts: (screen) => /trust/i.test(screen) && /❯ 1\. |Yes/.test(screen),
    async trust(ui) {
      if (/❯ No, exit/.test(ui.screen())) await ui.press('ArrowDown');
      await ui.press('Enter');
    },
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
  },

  sessions: {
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
    start: startMock,
    /** A throwaway configuration that is past the first start. */
    configure: (dir) => fs.writeFileSync(path.join(dir, '.claude.json'), JSON.stringify({hasCompletedOnboarding: true, theme: 'dark', numStartups: 5})),
  },
};
