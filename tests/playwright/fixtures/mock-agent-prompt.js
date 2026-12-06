#!/usr/bin/env node
// A PTY agent that asks one permission question, for the phone's terminal view (mobile-terminal.spec.ts, W5).
//
// Run through a launcher named `claude` (the spec writes one), so the session server takes the terminal for an
// agent's — what decides whether a phone may type into it. It draws Claude Code's permission menu and reads raw
// keys:
//
//   a digit 1-3   ANSWER:<digit>, then a prompt line `> ` (the question is over)
//   Enter         ENTER:<what was typed since the last Enter>
//   any other     echoed into the input line, as an agent's input box does
//
// Every line it writes is greppable, so the spec can tell from the desktop's terminal exactly which keys the
// phone's input put into the program, and that nothing else did.
'use strict';

const token = process.argv[2] || 'tok';
const out = (s) => process.stdout.write(s);

function drawMenu() {
  out('\x1b[2J\x1b[H');
  out(`agent-${token}\r\n\r\n`);
  out('╭──────────────────────────────────────────╮\r\n');
  out('│ Bash command                             │\r\n');
  out(`│   rm -rf build-${token}                     │\r\n`);
  out('│                                          │\r\n');
  out('│ Do you want to proceed?                  │\r\n');
  out('│ ❯ 1. Yes                                 │\r\n');
  out('│   2. Yes, and don’t ask again            │\r\n');
  out('│   3. No, and tell Claude what to do (esc) │\r\n');
  out('╰──────────────────────────────────────────╯\r\n');
}

let asking = true;
let line = '';
drawMenu();

if (process.stdin.isTTY) process.stdin.setRawMode(true);
process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  for (const ch of chunk) {
    if (asking && ch >= '1' && ch <= '3') {
      asking = false;
      out(`\r\nANSWER:${ch}\r\n> `);
    } else if (ch === '\r' || ch === '\n') {
      out(`\r\nENTER:${line}\r\n> `);
      line = '';
    } else if (ch === '\x03') {
      out('\r\nINTERRUPT\r\n');
      process.exit(130);
    } else if (ch === '\x7f') {
      line = line.slice(0, -1);
      out('\b \b');
    } else if (ch >= ' ') {
      line += ch;
      out(ch);
    }
  }
});
