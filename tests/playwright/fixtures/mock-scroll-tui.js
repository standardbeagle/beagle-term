#!/usr/bin/env node
// A full-screen program that reports how it is being scrolled, for the drag-to-scroll specs
// (mobile-drag-scroll.spec.ts, touch-scroll-desktop.spec.ts).
//
// Run through a launcher named `claude` (the spec writes one) so the session server takes the terminal for an
// agent's, which is what lets a phone type into it. `node mock-scroll-tui.js <token> <mode>`:
//
//   mouse     the alternate screen with mouse reporting on, SGR encoded — what Claude Code's fullscreen mode sets
//             (?1049 ?1000 ?1002 ?1003 ?1006)
//   nomouse   the alternate screen, no mouse reporting (a pager)
//   scroll    the normal buffer: 200 numbered lines of scrollback, then a prompt, no mouse reporting
//
// On every input it redraws one greppable status line (row 2 on the alternate screen):
//
//   SCROLL wheelUp=<n> wheelDown=<n> arrowUp=<n> arrowDown=<n> other=<n> last=<col>,<row> byte=<hex>
//
// `last` is the cell of the last wheel report (1-based), so a spec can tell the report came from under the finger;
// `byte` the last byte that was none of those, in hex (Ctrl+R from the phone's Ctrl menu is `12`).
'use strict';

const token = process.argv[2] || 'tok';
const mode = process.argv[3] || 'mouse';
const out = (s) => process.stdout.write(s);

const counts = { wheelUp: 0, wheelDown: 0, arrowUp: 0, arrowDown: 0, other: 0 };
let last = '-';
let lastOther = '-';

function status() {
  return `SCROLL wheelUp=${counts.wheelUp} wheelDown=${counts.wheelDown} arrowUp=${counts.arrowUp} ` +
    `arrowDown=${counts.arrowDown} other=${counts.other} last=${last} byte=${lastOther}`;
}

function draw() {
  if (mode === 'scroll') {
    out(`\r\x1b[K${status()}`);
    return;
  }
  out('\x1b[H\x1b[2J');
  out(`agent-${token} mode=${mode}\r\n`);
  out(`${status()}\r\n`);
  for (let i = 3; i <= 20; i++) out(`transcript line ${i}\r\n`);
}

if (mode === 'scroll') {
  out(`agent-${token} mode=scroll\r\n`);
  for (let i = 1; i <= 200; i++) out(`history-${String(i).padStart(3, '0')}\r\n`);
  draw();
} else {
  out('\x1b[?1049h');
  if (mode === 'mouse') out('\x1b[?1000h\x1b[?1002h\x1b[?1003h\x1b[?1006h');
  draw();
}

const SGR = /^\x1b\[<(\d+);(\d+);(\d+)([Mm])/;

if (process.stdin.isTTY) process.stdin.setRawMode(true);
process.stdin.setEncoding('latin1');
let buf = '';
process.stdin.on('data', (chunk) => {
  buf += chunk;
  while (buf.length) {
    let m;
    if ((m = SGR.exec(buf))) {
      const b = Number(m[1]);
      if (b === 64) counts.wheelUp++;
      else if (b === 65) counts.wheelDown++;
      else counts.other++;
      if (b === 64 || b === 65) last = `${m[2]},${m[3]}`;
      buf = buf.slice(m[0].length);
    } else if (buf.startsWith('\x1b[A') || buf.startsWith('\x1bOA')) {
      counts.arrowUp++;
      buf = buf.slice(3);
    } else if (buf.startsWith('\x1b[B') || buf.startsWith('\x1bOB')) {
      counts.arrowDown++;
      buf = buf.slice(3);
    } else if (buf === '\x1b' || buf === '\x1b[' || buf === '\x1bO' || /^\x1b\[<[\d;]*$/.test(buf)) {
      break; // the rest of a sequence is on its way
    } else if (buf[0] === '\x03') {
      if (mode !== 'scroll') out('\x1b[?1006l\x1b[?1003l\x1b[?1002l\x1b[?1000l\x1b[?1049l');
      out('\r\nINTERRUPT\r\n');
      process.exit(130);
    } else {
      counts.other++;
      lastOther = buf.charCodeAt(0).toString(16).padStart(2, '0');
      buf = buf.slice(1);
    }
  }
  draw();
});
