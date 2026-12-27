// A loopback stand-in for the Claude API's refusals: an expired sign-in (401) or a used-up limit (429).
// Only a made-up token ever reaches it (claude-wrapper.sh), and it never forwards anything.
import http from 'node:http';

export async function startMock() {
  let mode = '401';
  const server = http.createServer((req, res) => {
    req.resume();
    req.on('end', () => {
      if (!req.url.startsWith('/v1/messages')) { res.writeHead(404, {'content-type': 'application/json'}); return res.end('{}'); }
      const reset = Math.floor(Date.now() / 1000) + 2 * 3600;
      const [status, type, message, headers] = mode === '401'
        ? [401, 'authentication_error', 'OAuth token has expired. Please obtain a new token or refresh your existing token.', {}]
        : [429, 'rate_limit_error', "This request would exceed your account's rate limit. Please try again later.", {
            'anthropic-ratelimit-unified-status': 'rejected', 'anthropic-ratelimit-unified-reset': String(reset),
            'anthropic-ratelimit-unified-representative-claim': 'five_hour', 'anthropic-ratelimit-unified-5h-status': 'rejected',
            'anthropic-ratelimit-unified-5h-reset': String(reset), 'anthropic-ratelimit-unified-5h-utilization': '1',
            'retry-after': '7200', 'x-should-retry': 'false'}];
      res.writeHead(status, {'content-type': 'application/json', 'request-id': 'req_mock', ...headers});
      res.end(JSON.stringify({type: 'error', error: {type, message}}));
    });
  });
  server.maxConnections = 32;
  server.requestTimeout = 30_000;
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  return {url: `http://127.0.0.1:${server.address().port}`, set: (m) => { mode = m; }, close: () => server.close()};
}
