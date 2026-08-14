#!/usr/bin/env node
// Mock TUI CLI for PTY E2E tests — the terminal-command counterpart to mock-claude.js
// (which mocks the stream-json CHAT protocol used by /claude, not a PTY program).
//
// Stands in for real CLIs like `claude` or `cdsp` so the terminal's PTY contract can be
// asserted without depending on either being installed. It reports, in a greppable form,
// exactly the things that break in practice:
//
//   TTY:<true|false>      is stdout a terminal? A child spawned on a pipe instead of the
//                         ConPTY reports false — and that is what makes colour-capable
//                         CLIs (node's supports-color, etc.) drop to monochrome.
//   COLOR:<...>           an SGR-coloured word, to prove colour survives to the xterm buffer
//   TERM:<value>          the TERM the child actually inherited
//   STDIN:<line>          echoed back per line read from stdin
//   PRINT:<args>          --print mode: consume stdin to EOF, print once, exit
//   ARGV:<args>           the argv it received, to catch mangling by a transpiler
//
// Usage:
//   node mock-tui.js               interactive: report, then echo stdin lines until "exit"
//   node mock-tui.js --print       read stdin to EOF, emit PRINT:<content>, exit
'use strict';

const args = process.argv.slice(2);
const printMode = args.includes('--print');

const RED = '\x1b[31m';
const RESET = '\x1b[0m';

// Decide on colour the way real CLIs do (chalk / supports-color / the NO_COLOR standard),
// rather than emitting escapes unconditionally. Emitting them regardless would make this
// mock unable to reproduce the actual monochrome report, whose cause was the terminal
// advertising TERM=xterm-256color + COLORTERM=truecolor while ALSO passing NO_COLOR=1
// through from the parent environment — the child then correctly disables colour.
const noColor = process.env.NO_COLOR !== undefined && process.env.NO_COLOR !== '';
const forceColor = process.env.FORCE_COLOR !== undefined && process.env.FORCE_COLOR !== '0';
const wantsColor = forceColor || (!noColor && process.stdout.isTTY === true);

process.stdout.write(`ARGV:${args.join(' ')}\r\n`);
process.stdout.write(`TTY:${process.stdout.isTTY === true}\r\n`);
process.stdout.write(`TERM:${process.env.TERM || 'unset'}\r\n`);
process.stdout.write(`NO_COLOR:${noColor}\r\n`);
process.stdout.write(`FORCE_COLOR:${process.env.FORCE_COLOR ?? 'unset'}\r\n`);
process.stdout.write(`COLOR:${wantsColor ? RED + 'crimson' + RESET : 'crimson'}\r\n`);

if (printMode) {
  // The `cdsp --print` shape: read stdin to EOF, emit once, exit. A PTY whose stdin is
  // never closed (or is not connected at all) hangs here forever — which is the failure
  // this mode exists to catch.
  let buf = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (d) => { buf += d; });
  process.stdin.on('end', () => {
    process.stdout.write(`PRINT:${buf.trim()}\r\n`);
    process.exit(0);
  });
  // Guard: without stdin wired up at all, `end` never fires and the test would time out
  // with no diagnosis. Say so instead.
  setTimeout(() => {
    process.stdout.write('PRINT-TIMEOUT:no-stdin-eof\r\n');
    process.exit(3);
  }, 10000);
} else {
  process.stdout.write('READY\r\n');

  // Self-terminate when abandoned. A PTY child that waits on stdin forever outlives the test
  // if the PTY is torn down without signalling it — which leaked one node process per run
  // until this existed. Any input resets the clock, so an interactive test is unaffected.
  const IDLE_EXIT_MS = 120000;
  let idleTimer = null;
  const resetIdle = () => {
    if (idleTimer) clearTimeout(idleTimer);
    idleTimer = setTimeout(() => process.exit(0), IDLE_EXIT_MS);
  };
  resetIdle();
  process.stdin.on('close', () => process.exit(0));
  process.stdin.on('end', () => process.exit(0));

  let pending = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (chunk) => {
    resetIdle();
    pending += chunk;
    let idx;
    while ((idx = pending.search(/\r|\n/)) >= 0) {
      const line = pending.slice(0, idx);
      pending = pending.slice(idx + 1);
      if (line.trim() === 'exit') {
        process.stdout.write('BYE\r\n');
        process.exit(0);
      }
      if (line.length > 0) process.stdout.write(`STDIN:${line}\r\n`);
    }
  });
}
