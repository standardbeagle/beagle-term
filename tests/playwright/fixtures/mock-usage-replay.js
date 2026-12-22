#!/usr/bin/env node
// Replays Claude Code's recorded /usage dialog (claude-usage-28x100.bin), then waits.
//
// Recorded from claude 2.1.353 with `"tui": "fullscreen"` in a 28x100 pty: the alternate screen, the dialog drawn from
// `ESC[H` (the title on row 1, the tabs on row 4), its rows down to row 28 with a scroll arrow in the last column,
// then the cursor parked back on the tabs (`ESC[28;1H ESC[4;31H`) and a few incremental redraws as the numbers came
// in. Made-up values replaced the recorded user's: the path in the title, the time zone and reset time, every
// percentage and the two usage bars' fills (same widths, the escape sequences unchanged in form). It is as tall as the
// terminal it was recorded in, so in any terminal of at least 28 rows it fills rows 1-28 exactly as the real one does.
//
// The terminal's raw mode is on, as claude's is: the stream asks for the colours and the device attributes, and a
// cooked tty would echo xterm's answers onto the screen.
'use strict';
const fs = require('fs');
const path = require('path');
if (process.stdin.isTTY) process.stdin.setRawMode(true);
process.stdin.on('data', () => {});
process.stdout.write(fs.readFileSync(path.join(__dirname, 'claude-usage-28x100.bin')));
setInterval(() => {}, 60_000);
