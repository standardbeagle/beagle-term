// A stand-in agent (mock-claude.js, mock-acp.js) led from outside: the test makes each of its moves, and hears what the
// app told it. For the browser models (tests/playwright/statewalk/agents.mjs), where the agent must do the next thing when
// the scenario says so and never by a timer.
//
// `--lead=<port>`: JSON lines over a connection to 127.0.0.1:<port>. The agent says { heard, ... } for what the app sent it, and
// makes the moves { do, ... } it gets, in order. It ends when the test hangs up, so none is left behind.
'use strict';

/** @param {Record<string, (move: any) => void>} moves @returns {null | ((heard: string, more?: object) => void)} */
exports.led = function led(moves) {
  const port = process.argv.map((a) => /^--lead=(\d+)$/.exec(a)).find(Boolean)?.[1];
  if (!port) return null;
  const socket = require('net').connect(Number(port), '127.0.0.1');
  socket.setEncoding('utf8');
  socket.on('error', () => process.exit(4));
  socket.on('close', () => process.exit(4));
  let buffer = '';
  socket.on('data', (chunk) => {
    const lines = (buffer + chunk).split('\n');
    buffer = lines.pop();
    for (const line of lines) {
      const move = JSON.parse(line);
      if (!moves[move.do]) throw new Error(`this agent has no move '${move.do}'`);
      moves[move.do](move);
      socket.write(JSON.stringify({ made: move.do }) + '\n');
    }
  });
  const hear = (heard, more = {}) => socket.write(JSON.stringify({ heard, ...more }) + '\n');
  hear('start', { pid: process.pid });
  return hear;
};
