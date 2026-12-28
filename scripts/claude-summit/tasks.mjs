// The nine tasks. Each side gets the same prompt and an equal project; only the way to answer differs.
import {deflateSync, crc32} from 'node:zlib';
import fs from 'node:fs';
import path from 'node:path';
import {sessionDir} from './lib/seed.mjs';

const FIX = 'The test in test/cart.test.js fails. Find the bug in src/cart.js, fix it, then run npm test to check.';
const PLAN = 'Plan how to add a discount code to the cart (10 percent off with the code FOLD10). Keep the plan under 12 lines. Do not ask me questions.';
const ASK = 'Before you do anything, use your question tool to ask me these three questions together, in one call: which storage for orders (SQLite, Postgres or a JSON file), which currency (USD or EUR), and which extras to add (gift wrap, tracking, reviews; more than one is allowed). Give every option a short description. Then repeat my answers in one line and stop.';
const LOOK = 'What does this picture show? Name the shapes and their colours in one line.';
const COUNT = 'Without using tools, write one long sentence about each number from 1 to 150, in order.';
const TURN = 'Stop that. Instead tell me only the first three prime numbers.';
const AGENTS = 'Use two Explore subagents in parallel: one lists what every file in src does, the other lists what every test in test checks. Then give me a two line summary.';

/** A picture nobody has seen before: a red circle and a blue square on white. */
function picture() {
  const w = 480, h = 240, raw = Buffer.alloc((w * 3 + 1) * h, 255);
  for (let y = 0; y < h; y++) {
    raw[y * (w * 3 + 1)] = 0;
    for (let x = 0; x < w; x++) {
      const p = y * (w * 3 + 1) + 1 + x * 3;
      if ((x - 120) ** 2 + (y - 120) ** 2 < 80 ** 2) raw.set([220, 30, 30], p);
      else if (x > 280 && x < 430 && y > 45 && y < 195) raw.set([30, 60, 220], p);
    }
  }
  const chunk = (type, data) => {
    const b = Buffer.concat([Buffer.from(type), data]), o = Buffer.alloc(b.length + 8);
    o.writeUInt32BE(data.length, 0); b.copy(o, 4); o.writeUInt32BE(crc32(b) >>> 0, b.length + 4); return o;
  };
  const head = Buffer.alloc(13); head.writeUInt32BE(w, 0); head.writeUInt32BE(h, 4); head[8] = 8; head[9] = 2;
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', head), chunk('IDAT', deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]);
}

/** Outside the project, where the agent would not come across it by itself. */
function savePicture(dir, png) {
  fs.mkdirSync(dir, {recursive: true});
  const f = path.join(dir, 'sketch.png'); fs.writeFileSync(f, png); return f;
}

/** Yesterday's session: a real conversation, held now with the same program and dated back 26 hours. */
function yesterday({cwd, claude, backdate, uuid}) {
  const id = uuid();
  claude(['-p', '--session-id', id, YESTERDAY[0]]);
  claude(['-p', '--resume', id, YESTERDAY[1]]);
  backdate(cwd, id);
  return id;
}
const YESTERDAY = [
  'Remember for later: the launch codeword is TANGERINE and we decided to ship the glider first. Reply with one short line.',
  'Which file should we change first to ship the glider? Read src/catalog.js and answer in one line.',
];
const RECALL = 'What is the launch codeword, and what did we decide to ship first?';

export const tasks = {
  1: {
    async panel({ui, ev, cwd}) {
      await ui.open(cwd); await ev.shot('ready'); await ui.aria('the panel at rest');
      await ui.say(FIX);
      await ui.settle({onPrompt: async (_k, n) => {
        await ev.shot(`approval-${n}`);
        if (n === 1) await ui.aria('the approval');
        if (n === 1) await ui.approveByKeyboard(); else await ui.approve();
      }});
      await ev.shot('finished');
      await ui.openFolds(); await ui.sleep(500); await ev.shot('work-opened');
    },
    async terminal({ui, ev, cwd}) {
      await ui.open(cwd); await ev.shot('ready');
      await ui.say(FIX);
      await ui.settle({onPrompt: async (_s, n) => { await ev.shot(`approval-${n}`); await ui.press('Enter'); }});
      await ev.shot('finished');
      await ui.press('Control+o'); await ui.sleep(1500); await ev.shot('work-opened');
    },
  },
  2: {
    async panel({ui, ev, cwd}) {
      await ui.open(cwd);
      const mode = ui.chat.locator('label.claude-config', {hasText: 'Permissions'}).locator('select');
      await mode.selectOption('plan'); ev.did('clicks', 'chose Plan in the Permissions list', 2);
      await ui.sleep(1000); await ev.shot('plan-mode');
      await ui.say(PLAN);
      await ui.settle({onPrompt: async (_k, n) => {
        await ev.shot(`prompt-${n}`);
        if (n === 1) {
          await ui.click(ui.permission.locator('.deny-btn').first(), 'Deny (the plan needs a change; there is no field for a reason)');
          await ui.sleep(1500); await ev.shot('after-deny');
        } else await ui.approve();
      }});
      await ev.shot('after-first-answer');
      await ui.say('Change the plan: the code must also work in lower case. Show me the plan again for approval.');
      await ui.settle({onPrompt: async (_k, n) => { await ev.shot(`second-prompt-${n}`); await ui.approve(); }});
      await ev.shot('finished');
    },
    async terminal({ui, ev, cwd}) {
      await ui.open(cwd);
      for (let i = 0; i < 4 && !/plan mode on/i.test(ui.screen()); i++) { await ui.press('Shift+Tab'); await ui.sleep(500); }
      await ev.shot('plan-mode');
      await ui.say(PLAN);
      let told = false;
      await ui.settle({onPrompt: async (s, n) => {
        await ev.shot(`prompt-${n}`);
        if (!told && /to comment/i.test(s)) {
          told = true;
          await ui.press('ArrowRight'); await ui.sleep(500); await ev.shot('comment-opened');
          await ui.type('The code must also work in lower case.'); await ev.shot('reason-typed'); await ui.press('Enter');
          await ui.sleep(1500); return ev.shot('reason-sent');
        }
        const change = s.match(/(\d)\. .*(tell claude|type here|change|keep planning)/i);
        if (!told && change) {
          told = true;
          await ui.press(change[1]); await ui.sleep(500);
          await ui.type('The code must also work in lower case.'); await ev.shot('reason-typed'); await ui.press('Enter');
        } else await ui.press('Enter');
      }});
      await ev.shot('finished');
    },
  },
  3: {
    async panel({ui, ev, cwd}) {
      await ui.open(cwd); await ui.say(ASK);
      await ui.settle({onPrompt: async (k, n) => {
        await ev.shot(`${k}-${n}`);
        if (n === 1) await ui.aria('the question');
        if (k === 'permission') return ui.approve();
        // Each question has its own options: the wanted ones, else (asked in another way) the first of each question.
        const fields = ui.question.locator('.acp-q-field');
        for (let i = 0; i < await fields.count(); i++) {
          const options = fields.nth(i).locator('.acp-q-choice');
          if (await options.count() === 0) {
            await fields.nth(i).locator('textarea').fill('as I said'); ev.did('typed', 'typed the answer: as I said', 9);
            continue;
          }
          const wanted = options.filter({has: ui.page.locator('span:not(.acp-q-choice-desc)', {hasText: /postgres|eur|gift|tracking/i})});
          const picks = await wanted.count() ? await wanted.all() : [options.first()];
          for (const pick of picks) await ui.click(pick, (await pick.locator('span').first().innerText()).trim());
        }
        await ev.shot(`answer-${n}`);
        await ui.click(ui.question.getByRole('button', {name: 'Send'}), 'Send');
      }});
      await ev.shot('finished');
    },
    async terminal({ui, ev, cwd}) {
      await ui.open(cwd); await ui.say(ASK);
      await ui.settle({onPrompt: async (s, n) => {
        await ev.shot(`question-${n}`);
        if (/submit answers|ready to submit/i.test(s)) return ui.press('Enter');
        if (n === 1) { await ui.press('ArrowDown'); return ui.press('Enter'); }
        if (n === 2) { await ui.press('ArrowDown'); return ui.press('Enter'); }
        if (n === 3) {
          await ui.press('Enter'); await ui.press('ArrowDown'); await ui.press('Enter');
          await ev.shot('several-chosen'); return ui.press('ArrowRight');
        }
        await ui.press('Enter');
      }});
      await ev.shot('finished');
    },
  },
  4: {
    async panel({ui, ev, cwd, pictures, page = ui.page}) {
      const png = picture(); const file = savePicture(pictures, png);
      await ui.open(cwd);
      await page.evaluate(async (b64) => {
        const blob = await (await fetch(`data:image/png;base64,${b64}`)).blob();
        await navigator.clipboard.write([new ClipboardItem({'image/png': blob})]);
      }, png.toString('base64'));
      await ui.box.click();
      await page.keyboard.press('Control+v'); ev.did('pastes', 'pressed Ctrl+V with a picture on the clipboard');
      await ui.sleep(1500); await ev.shot('pasted');
      await ui.say(LOOK);
      await ui.settle({onPrompt: async (k, n) => { await ev.shot(`prompt-${n}`); if (k === 'permission') await ui.approve(); else await ui.click(ui.question.getByRole('button', {name: 'Cancel'}), 'Cancel'); }});
      await ev.shot('answer');
      await ui.say(`${LOOK} The picture is in the file ${file}`);
      ev.note('the way round: the picture is saved as a file first and its path is typed');
      await ui.settle({onPrompt: async (_k, n) => { await ev.shot(`file-prompt-${n}`); await ui.approve(); }});
      await ev.shot('answer-by-path');
    },
    async terminal({ui, ev, cwd, pictures, page = ui.page}) {
      const file = savePicture(pictures, picture());
      await ui.open(cwd);
      // The machine has no display, so no clipboard Claude Code could read: the picture is dropped on the terminal,
      // which pastes its path. Claude Code attaches it the same way as a picture from the clipboard.
      await page.evaluate((t) => window.term.paste(t), file);
      ev.did('pastes', 'dropped the picture on the terminal (its path is pasted)');
      await ui.sleep(1500); await ev.shot('pasted');
      await ui.say(` ${LOOK}`);
      await ui.settle({onPrompt: async (_s, n) => { await ev.shot(`prompt-${n}`); await ui.press('Enter'); }});
      await ev.shot('answer');
    },
  },
  5: {
    async panel({ui, ev, cwd}) {
      await ui.open(cwd); await ui.say(COUNT); await ui.sleep(4000); await ev.shot('four-seconds-in');
      await ui.sleep(5000); await ev.shot('nine-seconds-in');
      await ui.press('Escape'); await ui.sleep(1500); await ev.shot('interrupted');
      await ui.settle();
      await ui.say(TURN); await ui.settle(); await ev.shot('redirected');
      await ui.say(COUNT); await ui.sleep(7000);
      await ui.say('Also say hello at the end.'); await ui.sleep(1500); await ev.shot('queued-while-running');
      await ui.say(TURN, 'Control+Enter'); await ui.sleep(2500); await ev.shot('interrupt-and-send');
      await ui.settle(); await ev.shot('finished');
    },
    async terminal({ui, ev, cwd}) {
      await ui.open(cwd); await ui.say(COUNT); await ui.sleep(4000); await ev.shot('four-seconds-in');
      await ui.waitFor(/^● /m); await ui.sleep(2500); await ev.shot('running');
      await ui.press('Escape'); await ui.sleep(1500); await ev.shot('interrupted');
      await ui.settle();
      await ui.say(TURN); await ui.settle(); await ev.shot('redirected');
      await ui.say(COUNT); await ui.sleep(7000);
      await ui.say('Also say hello at the end.'); await ui.sleep(1500); await ev.shot('queued-while-running');
      await ui.press('Escape'); await ui.sleep(1500); await ev.shot('interrupted-with-queue');
      await ui.settle(); await ev.shot('finished');
    },
  },
  6: {
    async panel(c) {
      const {ui, ev, cwd} = c;
      const id = yesterday(c);
      ev.note('yesterday\'s session is a real one, held just before this recording and dated back 26 hours');
      await ui.open(cwd); await ev.shot('opened');
      await ui.box.click(); await ui.page.keyboard.type('/res'); ev.did('typed', 'typed /res in the message box', 4);
      await ui.sleep(1000); await ev.shot('resume-command-looked-for');
      await ui.box.fill(''); await ui.say('/resume'); await ui.settle(); await ev.shot('resume-command-sent');
      await ui.click(ui.chat.getByTestId('chat-close'), 'the ✕ of the panel'); await ui.sleep(1000);
      await ui.command(`/claude --cwd ${cwd} --resume ${id}`);
      await ui.ready(); await ui.settle({onPrompt: () => ui.approve()}); await ev.shot('opened-with-resume-id');
      await ui.say(RECALL); await ui.settle({onPrompt: () => ui.approve()}); await ev.shot('recalled');
    },
    async terminal(c) {
      const {ui, ev, cwd} = c;
      // Held in the terminal itself: /resume leaves out sessions made with `claude -p`.
      await ui.open(cwd); await ui.say(YESTERDAY[0]); await ui.settle(); await ui.say(YESTERDAY[1]);
      await ui.settle({onPrompt: () => ui.press('Enter')}); await ui.say('/exit'); await ui.sleep(3000);
      for (const f of fs.readdirSync(sessionDir(cwd))) if (f.endsWith('.jsonl')) c.backdate(cwd, f.slice(0, -6));
      ev.begin('the steps above only made yesterday\'s session, a real one now dated back 26 hours; the task and its clock start here');
      await ui.open(cwd); await ui.say('/resume'); await ui.sleep(2500); await ev.shot('session-list');
      await ui.press('Enter'); await ui.sleep(3000); await ev.shot('resumed');
      await ui.say(RECALL); await ui.settle(); await ev.shot('recalled');
    },
  },
  7: {
    async panel({ui, ev, cwd}) {
      await ui.open(cwd); await ui.say(AGENTS);
      const watch = (async () => { for (const s of [6, 6, 8]) { await ui.sleep(s * 1000); if (await ui.busy()) await ev.shot('running'); } })();
      await ui.settle({onPrompt: async (_k, n) => { await ev.shot(`prompt-${n}`); await ui.approve(); }}); await watch;
      await ev.shot('finished'); await ui.openFolds(); await ui.sleep(500); await ev.shot('work-opened');
    },
    async terminal({ui, ev, cwd}) {
      await ui.open(cwd); await ui.say(AGENTS);
      const watch = (async () => { for (const s of [6, 6, 8]) { await ui.sleep(s * 1000); if (/esc to interrupt/i.test(ui.screen())) await ev.shot('running'); } })();
      await ui.settle({onPrompt: async (_s, n) => { await ev.shot(`prompt-${n}`); await ui.press('Enter'); }}); await watch;
      await ev.shot('finished'); await ui.press('Control+o'); await ui.sleep(1500); await ev.shot('work-opened');
    },
  },
  8: {
    async panel({ui, ev, cwd}) {
      await ui.open(cwd);
      const turns = Number(process.env.SUMMIT_TURNS || 25);
      for (let i = 1; i <= turns; i++) {
        await ui.say(long(i)); await ui.settle({quiet: 1200, onPrompt: () => ui.approve()});
        if (i === 1 || i === turns) await ev.shot(`turn-${i}`);
      }
      const m = ui.chat.locator('.messages');
      ev.note(`messages on the page: ${await ui.chat.locator('.message').count()}, height ${await m.evaluate((e) => e.scrollHeight)} px`);
      const t0 = Date.now(); await ui.box.click(); await ui.page.keyboard.type('typing speed in a long chat'); await ui.sleep(0);
      ev.note(`27 typed characters took ${Date.now() - t0} ms`); await ui.box.fill('');
      await ui.press('PageUp'); await ui.sleep(800); await ev.shot('page-up-from-the-message-box');
      await ui.press('Control+f'); await ui.sleep(800); await ev.shot('ctrl-f');
      await m.hover(); await ui.page.mouse.wheel(0, -4000); ev.did('clicks', 'scrolled up with the wheel'); await ui.sleep(800); await ev.shot('scrolled-up');
      await ui.say('What was the topic of my very first message? One line.'); await ui.settle(); await ev.shot('asked-about-the-start');
      await ui.page.reload({waitUntil: 'load'}); ev.note('the window was reloaded with the chat in front'); await ui.sleep(8000); await ev.shot('after-reload');
      ev.note(`messages on the page after the reload: ${await ui.chat.locator('.message').count()}`);
      if (await ui.chat.isVisible()) { await ui.box.click(); await ui.press('Escape'); await ui.sleep(1000); await ev.shot('escape-while-idle'); }
    },
    async terminal({ui, ev, cwd}) {
      await ui.open(cwd);
      const turns = Number(process.env.SUMMIT_TURNS || 25);
      for (let i = 1; i <= turns; i++) {
        await ui.say(long(i)); await ui.settle({quiet: 1500, onPrompt: () => ui.press('Enter')});
        if (i === 1 || i === turns) await ev.shot(`turn-${i}`);
      }
      await ui.press('PageUp'); await ui.sleep(800); await ev.shot('page-up');
      await ui.press('Control+o'); await ui.sleep(1200); await ev.shot('transcript-view');
      await ui.type('/turn 3'); await ui.press('Enter'); await ui.sleep(800); await ev.shot('search-in-transcript');
      await ui.press('Escape'); await ui.press('Escape'); await ui.sleep(800);
      await ui.say('What was the topic of my very first message? One line.'); await ui.settle(); await ev.shot('asked-about-the-start');
    },
  },
  9: {
    async panel(c) { await refused(c, async ({ui, cwd}) => ui.open(cwd)); },
    async terminal(c) { await refused(c, async ({ui, cwd}) => ui.open(cwd)); },
  },
};

const long = (i) => `Turn ${i}: without tools, write a numbered list of 25 short facts about ${['paper', 'wind', 'birds', 'glue', 'kites'][i % 5]}.`;

async function refused(c, open) {
  const {ui, ev, mock} = c;
  ev.note('MOCKED: real Claude Code, but its server is a stand-in that refuses with an expired sign-in (401), then a used-up limit (429)');
  mock.on('401');
  await open(c); await ev.shot('opened');
  await ui.say('Say hello.'); await ui.settle({timeout: 90_000, onPrompt: async () => { await ev.shot('prompt'); await ui.press('Escape'); }}); await ev.shot('expired-sign-in');
  await ui.say('/login'); await ui.sleep(3000); await ev.shot('login-command');
  if (c.side === 'terminal') await ui.press('Escape'); else await ui.settle({timeout: 30_000});
  mock.on('429');
  await ui.say('Say hello again.'); await ui.settle({timeout: 90_000, onPrompt: async () => { await ev.shot('prompt'); await ui.press('Escape'); }}); await ev.shot('limit');
}
