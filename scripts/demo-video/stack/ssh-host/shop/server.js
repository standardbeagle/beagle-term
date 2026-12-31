const fs = require('fs');
const http = require('http');
const path = require('path');

const port = Number(process.env.PORT || 5173);
const page = path.join(__dirname, 'public', 'index.html');

http.createServer((req, res) => {
  res.setHeader('Content-Type', 'text/html; charset=utf-8');
  res.end(fs.readFileSync(page));
  console.log(`  ${req.method} ${req.url}`);
}).listen(port, '127.0.0.1', () => {
  console.log('\n  shop dev server\n');
  console.log(`  ➜  Local:   http://localhost:${port}/\n`);
});
