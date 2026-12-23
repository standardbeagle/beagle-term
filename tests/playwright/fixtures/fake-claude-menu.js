/**
 * A stand-in for Claude Code at its own menus, drawn the way it draws them: "Trust this folder?" with the safe answer
 * highlighted, then a "Do you want to proceed?" permission. The arrows move the pointer and Enter takes the choice it
 * stands on, as in the program. It starts nothing and trusts nothing.
 *
 *   node fake-claude-menu.js <dir>
 *
 * It writes what it was given to `<dir>/heard.txt`, a line per answer or unknown key, and draws another command into the
 * permission whenever `<dir>/step` changes, saying so in `<dir>/drawn`.
 */
const { appendFileSync, readFileSync, writeFileSync } = require('node:fs');
const { join } = require('node:path');

const dir = process.argv[2];
const status = (fields) => process.stdout.write(`\x1b]7501;${fields}:app=claude-code\x1b\\`);
const blocked = (msg) => status(`state=blocked:kind=permission:msg=${Buffer.from(msg).toString('base64')}`);
const rule = '─'.repeat(60);

let step = 0;
let pointer = 0;
let asking = 'trust';

const menus = {
  trust: () => ({
    above: ['', ' Trust this folder?', '', ` ${process.cwd()}`, '', ' Claude Code can read, edit and run files here.', ''],
    choices: ['No, exit', 'Yes, I trust this folder'], numbered: false, below: ['', ' Enter to confirm · Esc to cancel']
  }),
  permission: () => ({
    above: ['', rule, ' Bash command', '', `   npm run build -- --step ${step}`, '   Build the project', '', ' Do you want to proceed?'],
    choices: ['Yes', "Yes, and don't ask again for npm run build", 'No'], numbered: true, below: ['', ' Esc to cancel · Tab to amend']
  })
};

function draw() {
  if (asking === null) return;
  const m = menus[asking]();
  const choices = m.choices.map((c, i) => ` ${i === pointer ? '❯' : ' '} ${m.numbered ? `${i + 1}. ` : ''}${c}`);
  process.stdout.write('\x1b[2J\x1b[H' + [...m.above, ...choices, ...m.below].join('\r\n'));
}

function hear(line) {
  appendFileSync(join(dir, 'heard.txt'), `${line}\n`);
}

function answer() {
  const label = menus[asking]().choices[pointer];
  hear(`${asking}: ${label}`);
  if (asking === 'trust' && label.startsWith('Yes')) {
    asking = 'permission';
    pointer = 0;
    blocked('Do you want to proceed?');
    draw();
    return;
  }
  asking = null;
  process.stdout.write(`\x1b[2J\x1b[H answered: ${label}\r\n`);
  status('state=working');
}

process.stdin.setRawMode(true);
process.stdin.resume();
process.stdin.on('data', (chunk) => {
  for (const key of chunk.toString('utf8').match(/\x1b[[O][A-D]|[\s\S]/g) ?? []) {
    if (asking === null) hear(`late: ${JSON.stringify(key)}`);
    else if (/[[O]A$/.test(key)) { pointer = Math.max(0, pointer - 1); draw(); }
    else if (/[[O]B$/.test(key)) { pointer = Math.min(menus[asking]().choices.length - 1, pointer + 1); draw(); }
    else if (key === '\r') answer();
    else hear(`key: ${JSON.stringify(key)}`);
  }
});
setInterval(() => {
  let asked = step;
  try { asked = Number(readFileSync(join(dir, 'step'), 'utf8')); } catch { return; }
  if (asked === step || asking !== 'permission') return;
  step = asked;
  draw();
  writeFileSync(join(dir, 'drawn'), String(step));
}, 25);
process.stdout.on('resize', draw);

blocked('trust this folder');
draw();
