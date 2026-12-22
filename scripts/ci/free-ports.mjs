// Two free loopback ports for one job's E2E stack, printed as BACKEND_PORT=<p> and
// BASE_URL=http://127.0.0.1:<p> (GITHUB_ENV lines).
//
// One machine can carry two self-hosted runners, so two jobs can start their stacks at the same time.
// With one fixed pair for every job the second one ended as "http://localhost:<port> is already used".
//
// The ports come from 20000-29999: away from the dev defaults and lanes (5273-5283), the demo stack
// (5373-5499) and the ports the system hands out for outgoing connections (32768 and up on Linux,
// 49152 and up on Windows and macOS). They are drawn at random and not reserved, so two jobs that draw
// at the same moment can still draw the same port (about 1 in 2500); that job fails with the text above.
import { createServer } from 'node:net';

const isFree = port => new Promise(done => {
  const server = createServer();
  server.once('error', () => done(false));
  server.listen({ port, host: '127.0.0.1', exclusive: true }, () => server.close(() => done(true)));
});

const found = new Set();
for (let tries = 0; found.size < 2 && tries < 200; tries++) {
  const port = 20000 + Math.floor(Math.random() * 10000);
  if (!found.has(port) && await isFree(port)) found.add(port);
}
if (found.size < 2) {
  console.error('[free-ports] no two free ports in 20000-29999');
  process.exit(1);
}
const [backend, frontend] = found;
console.log(`BACKEND_PORT=${backend}\nBASE_URL=http://127.0.0.1:${frontend}`);
