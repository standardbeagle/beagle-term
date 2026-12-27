// The /claude panel, driven the way a user drives it. `settle` answers prompts through a callback.
import {ACTIVE, newDesktop, openApp} from '../../demo-video/lib/beagle.mjs';

const chatSel = `${ACTIVE}.claude-layer .ai-chat`;

export const readPanel = (page) => page.evaluate((s) => {
  const el = [...document.querySelectorAll(s)].find((e) => e.checkVisibility()) ?? document.querySelector('.desktop-content:not(.hidden)') ?? document.body;
  const a = document.activeElement;
  const focus = a ? `${a.tagName.toLowerCase()} "${a.getAttribute('aria-label') || a.getAttribute('data-testid') || a.textContent?.trim().slice(0, 40) || ''}"` : 'nothing';
  const m = el.querySelector?.('.messages');
  const place = m ? `\n[messages: scrolled to ${Math.round(m.scrollTop)} of ${Math.max(0, m.scrollHeight - m.clientHeight)}]` : '';
  const box = el.querySelector?.('.input-area textarea');
  // A closed list shows its chosen entry only; innerText would print every entry.
  let text = el.innerText;
  for (const list of el.querySelectorAll('select')) text = text.replace(list.innerText, `[${list.selectedOptions[0]?.textContent.trim() ?? ''}]`);
  text = text.replace(/\n{2,}/g, '\n');
  if (text.length > 7000) text = `${text.slice(0, 1200)}\n[... ${text.length - 6200} characters left out here ...]\n${text.slice(-5000)}`;
  return `${text}\n[message box: "${box?.value ?? ''}"${box?.disabled ? ', disabled' : ''}; placeholder "${box?.placeholder ?? ''}"]\n[keyboard focus: ${focus}]${place}`;
}, chatSel);

export function panelDriver(ev, {url}) {
  const {page} = ev;
  const chat = page.locator(chatSel).filter({visible: true});
  const box = chat.locator('.input-area textarea');
  const bar = page.locator(`${ACTIVE}.command-input textarea`);
  const permission = chat.locator('.permission-overlay');
  const question = chat.locator('.question-overlay');
  const stop = chat.getByTestId('chat-stop');
  const d = {
    page, chat, box, bar, permission, question, stop,
    sleep: (ms) => page.waitForTimeout(ms),
    async open(cwd, rest = '') {
      await openApp(page, url, {ready: 'app'});
      await newDesktop(page);
      ev.note('a new desktop with a session is ready (not counted as work of the task)');
      await d.command(`/claude --cwd ${cwd}${rest ? ' ' + rest : ''}`);
      await d.ready();
    },
    async command(line) {
      await bar.click();
      await bar.fill(line);
      ev.did('typed', `typed in the command bar and pressed Enter: ${line}`, line.length);
      await page.keyboard.press('Enter'); ev.counts.keys++;
    },
    async ready() {
      await chat.waitFor({state: 'visible'});
      await page.waitForFunction((s) => { const t = [...document.querySelectorAll(`${s} .input-area textarea`)].find((e) => e.checkVisibility()); return t && !t.disabled; }, chatSel, {timeout: 60_000});
      ev.note('the panel is open and takes a message');
    },
    async say(text, key = 'Enter') {
      await box.click();
      await box.fill(text);
      ev.did('typed', `typed in the message box and pressed ${key}: ${text}`, text.length);
      await page.keyboard.press(key); ev.counts.keys++;
    },
    async press(key) { await page.keyboard.press(key); ev.did('keys', `pressed ${key}`); },
    async click(loc, label) { await loc.click(); ev.did('clicks', `clicked ${label}`); },
    async busy() { return stop.isVisible(); },
    /** Until the turn is over; every permission or question goes to `onPrompt(kind, n)`. */
    async settle({onPrompt, timeout = 240_000, quiet = 2500} = {}) {
      const end = Date.now() + timeout;
      let calm = Date.now(), n = 0;
      while (Date.now() < end) {
        const kind = await permission.isVisible() ? 'permission' : await question.isVisible() ? 'question' : null;
        if (kind) {
          if (!onPrompt) throw new Error(`unexpected ${kind}: ${await (kind === 'permission' ? permission : question).innerText()}`);
          await d.sleep(500);
          await onPrompt(kind, ++n);
          await d.sleep(700);
          calm = Date.now();
        } else if (await d.busy()) calm = Date.now();
        else if (Date.now() - calm > quiet) { ev.note('the turn is over'); return n; }
        await d.sleep(200);
      }
      ev.note(`the turn was not over after ${timeout / 1000}s`);
      return n;
    },
    async approve() { await d.click(permission.locator('.approve-btn'), 'Approve'); },
    /** Reach the approval from the message box with the keyboard alone; how many keys that takes. */
    async approveByKeyboard() {
      for (let i = 1; i <= 25; i++) {
        await page.keyboard.press('Tab'); ev.counts.keys++;
        if (await permission.locator('.approve-btn').evaluate((b) => b === document.activeElement)) {
          ev.note(`USER pressed Tab ${i} times to reach Approve`);
          return d.press('Enter');
        }
      }
      ev.note('USER pressed Tab 25 times and did not reach Approve');
      return d.approve();
    },
    async openFolds() {
      const folds = chat.getByTestId('turn-fold-toggle');
      for (let i = 0; i < await folds.count(); i++) {
        if (await folds.nth(i).getAttribute('aria-expanded') === 'false') await d.click(folds.nth(i), 'the fold of a turn\'s work');
      }
      if (!await folds.count()) return ev.note('the finished turn shows no fold and no list of the tools it used');
      const rows = chat.locator('.row-toggle[aria-expanded="false"]');
      if (await rows.count()) await d.click(rows.first(), 'the first row in the fold');
      else ev.note('no row in the fold can be opened');
    },
    async aria(label) { ev.note(`accessibility tree of ${label}:\n\n\`\`\`yaml\n${(await chat.ariaSnapshot()).slice(-3500)}\n\`\`\``); },
  };
  return d;
}
