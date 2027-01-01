#!/usr/bin/env node
// A PTY agent stuck mid-turn, for the phone's compose box (mobile-terminal-input.spec.ts).
//
// Run through a launcher named `claude` (the spec writes one), so the session server takes the terminal for an
// agent's. It draws Claude Code's working footer ("esc to interrupt") and keeps its spinner turning, so the daemon
// reads the terminal as working for as long as it runs — the state in which a held-until-ready message waited. Like
// Claude Code's TUI it takes a line typed mid-turn into its own queue:
//
//   any key   echoed into the input box, which is drawn as Claude Code's: BeagleTerm types into nothing else
//   Enter     QUEUED-BY-TUI:<the line>, and the input line empties
//
// Every line it writes is greppable, so the spec can tell from the desktop's terminal what reached the program.
'use strict';

const token = process.argv[2] || 'tok';
const out = (s) => process.stdout.write(s);
const rule = '─'.repeat(40);
const spinner = ['✻', '✶', '✳', '✢'];
const queued = [];
let line = '';
let tick = 0;

function draw() {
  out('\x1b[2J\x1b[H');
  out(`agent-${token}\r\n\r\n`);
  for (const q of queued) out(`QUEUED-BY-TUI:${q}\r\n`);
  out(`\r\n${spinner[tick % spinner.length]} Working… (${tick}s · esc to interrupt)\r\n\r\n`);
  out(`${rule}\r\n❯ ${line}\r\n${rule}\x1b[1A\x1b[${line.length + 3}G`);
}

draw();
const timer = setInterval(() => { tick++; draw(); }, 500);

if (process.stdin.isTTY) process.stdin.setRawMode(true);
process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  for (const ch of chunk) {
    if (ch === '\x03') { clearInterval(timer); process.exit(0); }
    if (ch === '\r' || ch === '\n') {
      if (line) queued.push(line);
      line = '';
    } else if (ch === '\x7f' || ch === '\b') {
      line = line.slice(0, -1);
    } else if (ch >= ' ') {
      line += ch;
    }
  }
  draw();
});
