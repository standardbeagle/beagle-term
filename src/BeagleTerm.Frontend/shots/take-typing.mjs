// SHOT_SCRIPT=take-typing.mjs bash src/BeagleTerm.Frontend/shots/run-containers.sh <label>
// The typing queue on the real screens, typed into with real keys, and what the terminal got in the end.
import { createRequire } from 'node:module';
const require = createRequire(process.env.PW_FROM);
const { chromium } = require('@playwright/test');
const label = process.argv[2];
const browser = await chromium.launch();
let bad = 0;
const check = (name, ok, more = '') => { if (!ok) bad++; console.log(`${ok ? 'OK  ' : 'BAD '} ${name} ${more}`); };

async function open(name, theme, phone) {
  const page = await browser.newPage(phone
    ? { viewport: { width: 390, height: 780 }, deviceScaleFactor: 2, hasTouch: true, isMobile: true, colorScheme: theme }
    : { viewport: { width: 860, height: 490 }, deviceScaleFactor: 1.5, colorScheme: theme });
  page.on('pageerror', (e) => { bad++; console.log(`PAGEERROR ${name} ${e.message}\n${e.stack}`); });
  await page.goto(`http://127.0.0.1:5399/shots/typing.html?theme=${theme}${phone ? '&phone' : ''}`);
  await page.waitForSelector('body[data-ready]', { timeout: 60000, state: 'attached' });
  await page.waitForTimeout(1500);
  return page;
}
const shot = async (page, name, theme) => {
  if (!name.startsWith('phone')) check(`${name}: the terminal is not scrolled in its frame`, await page.evaluate(() => {
    for (let e = document.querySelector('.xterm'); e && e.id !== 'case'; e = e.parentElement) if (e.scrollTop) return false;
    return true;
  }));
  const buf = await page.screenshot();
  console.log(`SHOT ${label}-${name}-${theme} ${buf.toString('base64')}`);
};
const daemon = (page, act, arg) => page.evaluate(([a, x]) => new Function('d', 'x', `return ${a}`)(window.daemon, x), [act, arg]);
const TEXT = 'and run the slow ones on quarry too';

for (const theme of ['dark', 'light']) {
  for (const [name, run] of Object.entries({
    async late(page) {
      await page.locator('.xterm').click({ position: { x: 200, y: 20 } });
      for (const c of TEXT.slice(0, 12)) { await page.keyboard.type(c); await page.waitForTimeout(20); await daemon(page, 'd.read()'); }
      await page.waitForTimeout(900);
      check('nothing at normal speed', !(await page.getByTestId('typing-note').count()));
      await page.keyboard.type(TEXT.slice(12), { delay: 25 });
      await page.waitForTimeout(1500);
      check('the note', /23 keys waiting for claude, \d s/.test(await page.getByTestId('typing-note').innerText()), await page.getByTestId('typing-note').innerText());
      check('letters at the box', (await page.getByTestId('typing-at-cursor').innerText().catch(() => '')).replace(/\s/g, '') === TEXT.slice(12).replace(/\s/g, ''));
      await shot(page, 'late', theme);
      await page.getByTestId('typing-note').click();
      await shot(page, 'late-open', theme);
      await page.keyboard.press('Escape');
      check('Esc closes the card and stays out of the program', !(await page.getByTestId('typing-panel').count()) && !(await daemon(page, "d.got.join('')")).includes('\x1b'));
      await daemon(page, 'd.read()');
      await page.waitForTimeout(700);
      check('gone once shown', !(await page.getByTestId('typing-at-cursor').count()) && !(await page.getByTestId('typing-note').count()));
      check('typed once', (await daemon(page, "d.got.join('')")) === TEXT, JSON.stringify(await daemon(page, "d.got.join('')")));
      await shot(page, 'after', theme);
    },
    async enter(page) {
      const [before, after] = ['yes, do that', 'then push it'];
      await page.locator('.xterm').click({ position: { x: 200, y: 20 } });
      await page.keyboard.type(before, { delay: 25 });
      await page.keyboard.press('Enter');
      await page.keyboard.type(after, { delay: 25 });
      await page.waitForTimeout(1500);
      const drawn = await page.getByTestId('typing-at-cursor').innerText().catch(() => '');
      check('letters up to the Enter', drawn.replace(/\s/g, '') === `${before}\u23ce`.replace(/\s/g, ''), JSON.stringify(drawn));
      check('all are counted', /25 keys waiting for claude/.test(await page.getByTestId('typing-note').innerText()));
      await shot(page, 'enter', theme);
      await page.getByTestId('typing-note').click();
      const text = await page.getByTestId('typing-text').innerText();
      check('a number after the Enter', text === `${before}\u23ce(12 keys)`, JSON.stringify(text));
      check('no letter after it anywhere', !(await page.locator('body').innerText()).includes('push'));
      await shot(page, 'enter-open', theme);
      await page.keyboard.press('Escape');
      await daemon(page, 'd.read()');
      await page.waitForTimeout(700);
      check('gone once answered', !(await page.getByTestId('typing-note').count()) && (await daemon(page, 'd.box')) === after);
      check('typed once, in order', (await daemon(page, "d.got.join('')")) === `${before}\r${after}`);
    },
    async waiting(page) {
      await page.locator('.xterm').click({ position: { x: 200, y: 20 } });
      await page.keyboard.type('fix it');
      await page.waitForTimeout(100);
      await daemon(page, 'd.read()');
      await page.waitForTimeout(100);
      await daemon(page, 'd.link(false)');
      await page.keyboard.type(' and push', { delay: 20 });
      await page.waitForTimeout(1400);
      check('waiting', /9 keys waiting to send/.test(await page.getByTestId('typing-note').innerText()), await page.getByTestId('typing-note').innerText());
      await page.getByTestId('typing-note').click();
      await shot(page, 'waiting', theme);
      await daemon(page, 'd.skew = 240000');
      await daemon(page, 'd.up = true');
      await page.waitForTimeout(3500);
      check('asks after four minutes', (await page.getByTestId('typing-panel').innerText()).includes('4 min ago'));
      check('nothing went out', (await daemon(page, "d.got.join('')")) === 'fix it');
      await shot(page, 'ask', theme);
      await page.getByTestId('typing-edit-start').click();
      await page.waitForTimeout(200);
      await shot(page, 'edit', theme);
      await page.getByTestId('typing-edit').fill(' and push it');
      await page.getByTestId('typing-edit-done').click();
      await page.getByTestId('typing-send').click();
      await page.waitForTimeout(300);
      check('sent as changed', (await daemon(page, "d.got.join('')")) === 'fix it and push it', await daemon(page, "d.got.join('')"));
    },
    async undo(page) {
      await page.locator('.xterm').click({ position: { x: 200, y: 20 } });
      await daemon(page, 'd.link(false)');
      await page.keyboard.type('a long prompt');
      await page.waitForTimeout(400);
      await page.keyboard.press('Control+c');
      await page.waitForTimeout(400);
      await shot(page, 'undo', theme);
      await page.getByTestId('typing-undo').click();
      await page.waitForTimeout(300);
      check('undo', (await page.getByTestId('typing-panel').innerText()).includes('a long prompt'));
    },
    async 'phone-late'(page) {
      await daemon(page, 'd.silent = true');
      await page.evaluate(() => void window.daemon.phoneType('2'));
      await page.waitForTimeout(1500);
      await shot(page, 'phone-late', theme);
    },
    async 'phone-enter'(page) {
      await page.evaluate(() => void window.daemon.phoneType('fix it'));
      await page.waitForTimeout(700);
      await daemon(page, 'd.phoneLink(false)');
      for (const t of [' now', '\r', 'and push']) await page.evaluate((x) => void window.daemon.phoneType(x), t);
      await page.waitForTimeout(1500);
      await page.getByTestId('typing-note').click();
      const text = await page.getByTestId('typing-text').innerText();
      check('phone: a number after the Enter', text.trim() === 'now\u23ce(8 keys)', JSON.stringify(text));
      await shot(page, 'phone-enter', theme);
    },
    async 'phone-waiting'(page) {
      await page.evaluate(() => void window.daemon.phoneType('fix it'));
      await page.waitForTimeout(700);
      await daemon(page, 'd.phoneLink(false)');
      await page.evaluate(() => void window.daemon.phoneType(' and push'));
      await page.waitForTimeout(1500);
      await shot(page, 'phone-waiting', theme);
      await daemon(page, 'd.skew = 240000');
      await daemon(page, 'd.phoneLink(true)');
      await page.waitForTimeout(600);
      await shot(page, 'phone-ask', theme);
      await page.getByTestId('typing-send').click();
      await page.waitForTimeout(300);
      check('phone: sent once', (await daemon(page, "d.got.join('')")) === 'fix it and push');
    }
  })) {
    const page = await open(name, theme, name.startsWith('phone'));
    try { await run(page); } catch (e) {
      bad++;
      console.log(`FAILED ${name} ${e.message.slice(0, 600)}`);
      await shot(page, `${name}-failed`, theme);
    }
    await page.close();
  }
}
await browser.close();
console.log(`${bad} bad`);
process.exit(bad ? 1 : 0);
