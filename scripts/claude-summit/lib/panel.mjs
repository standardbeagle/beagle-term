// The agent's panel, driven the way a user drives it. `settle` answers prompts through a callback.
import {ACTIVE, newDesktop, openApp} from '../../demo-video/lib/beagle.mjs';

const chatOf = (agent) => `${ACTIVE}${agent.panel.layer} .ai-chat`;

export const readPanel = (agent) => (page) => page.evaluate((s) => {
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
}, chatOf(agent));

export function panelDriver(ev, {url, agent}) {
  const {page} = ev, chatSel = chatOf(agent), its = agent.panel;
  const chat = page.locator(chatSel).filter({visible: true});
  const box = chat.locator('.input-area textarea');
  const bar = page.locator(`${ACTIVE}.command-input textarea`);
  const permission = chat.locator(its.permission);
  const question = chat.locator(its.question);
  const stop = chat.getByTestId('chat-stop');
  const d = {
    page, chat, box, bar, permission, question, stop,
    sleep: (ms) => page.waitForTimeout(ms),
    async open(cwd, rest = '') {
      await openApp(page, url, {ready: 'app'});
      await newDesktop(page);
      ev.note('a new desktop with a session is ready (not counted as work of the task)');
      await d.command(its.open(cwd, rest));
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
    async approve() { const yes = permission.locator(its.approve); await d.click(yes, (await yes.innerText()).replace(/^\d\s*/, '').trim()); },
    async deny(label) { await d.click(permission.locator(its.deny).first(), label); },
    /** Whether the card is one that takes a reason: a plan's always does. */
    async takesReason() { return await permission.getByTestId('permission-explain').count() > 0; },
    /** Says no with a text, in the card itself. */
    async denyWithReason(text) {
      await d.click(permission.getByTestId('permission-explain'), 'the button that opens the field for a reason');
      await permission.getByTestId('permission-reason').fill(text); ev.did('typed', `typed the reason: ${text}`, text.length);
      await ev.shot('reason-typed');
      await d.press('Enter');
    },
    async planMode() { ev.did('clicks', `chose Plan in the ${await its.planMode(chat)} list`, 2); },
    /** Reach the approval from the message box with the keyboard alone; how many keys that takes. */
    async approveByKeyboard() {
      if (its.reachKey) { await d.press(its.reachKey); await d.sleep(300); await ev.shot('card-reached'); return d.press('1'); }
      for (let i = 1; i <= 25; i++) {
        await page.keyboard.press('Tab'); ev.counts.keys++;
        if (await permission.locator(its.approve).evaluate((b) => b === document.activeElement)) {
          ev.note(`USER pressed Tab ${i} times to reach Approve`);
          return d.press('Enter');
        }
      }
      ev.note('USER pressed Tab 25 times and did not reach Approve');
      return d.approve();
    },
    async openFolds() {
      const fold = chat.getByTestId('turn-fold').last();
      if (await fold.count()) {
        await d.click(fold.getByTestId('turn-fold-toggle'), "the line of the turn's work");
        const closed = fold.locator('.row-toggle[aria-expanded="false"]');
        // One that is opened is no longer in the list.
        while (await closed.count()) await d.click(closed.first(), (await closed.first().innerText()).trim());
        return;
      }
      if (!await chat.getByTestId('chat-work').count()) return ev.note('the finished turn shows nothing of the tools it used');
      await d.click(box, 'the message box');
      await d.press('Control+o');
      if (!await chat.getByTestId('chat-work-detail').count()) ev.note('Ctrl+O opened none of the work');
    },
    async aria(label) { ev.note(`accessibility tree of ${label}:\n\n\`\`\`yaml\n${(await chat.ariaSnapshot()).slice(-3500)}\n\`\`\``); },
  };
  return d;
}
