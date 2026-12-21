// Writes every byte it is sent to the file named by its argument, as it comes. Says `recorder-up` when it listens.
const fs = require('fs');
const [log] = process.argv.slice(2);
if (process.stdin.isTTY) process.stdin.setRawMode(true);
fs.writeFileSync(log, '');
process.stdin.on('data', (d) => {
  fs.appendFileSync(log, d);
  if (d.includes(3)) process.exit(0);
});
process.stdout.write('recorder-up\r\n');
setTimeout(() => process.exit(0), 120000);
