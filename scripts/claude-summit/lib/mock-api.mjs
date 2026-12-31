// A loopback server that refuses in an agent's place of work. Only a made-up token ever reaches it (the wrappers), and it
// never forwards anything. `answer(mode, url)` gives {status, body, headers}.
import http from 'node:http';

export async function startServer(answer) {
  let mode = '401';
  const server = http.createServer((req, res) => {
    req.resume();
    req.on('end', () => {
      const {status, body, headers} = answer(mode, req.url);
      res.writeHead(status, {'content-type': 'application/json', ...headers});
      res.end(JSON.stringify(body));
    });
  });
  server.maxConnections = 32;
  server.requestTimeout = 30_000;
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  return {url: `http://127.0.0.1:${server.address().port}`, set: (m) => { mode = m; }, close: () => server.close()};
}
