import { chmodSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { waitUntil } from './statewalk-io.mjs';

const mocks = {
  claude: fileURLToPath(new URL('../fixtures/mock-claude.js', import.meta.url)),
  acp: fileURLToPath(new URL('../../BeagleTerm.Tests/Fixtures/mock-acp.js', import.meta.url)),
};

/**
 * The stand-in agents the app starts, each on a line to this driver (fixtures/agent-lead.js): it makes their moves, and
 * hears what the app told them. What an agent heard is the truth an answer is held to, not what the page says was sent.
 *
 * @param {string} dir where the programs the app starts as its agents are written
 */
export async function startAgents(dir) {
  /** @type {Agent[]} */
  const agents = [];
  const server = createServer((socket) => agents.push(new Agent(socket, () => agents.splice(agents.findIndex((a) => a.socket === socket), 1))));
  await new Promise((listening) => server.listen(0, '127.0.0.1', () => listening(undefined)));
  const { port } = /** @type {import('node:net').AddressInfo} */ (server.address());

  // A program of its own for each: the app's override for claude takes a script and no argument (AiCliOverride).
  const program = (/** @type {'claude' | 'acp'} */ kind) => {
    const file = join(dir, `led-${kind}.js`);
    writeFileSync(file, `process.argv.push('--lead=${port}');\nrequire(${JSON.stringify(mocks[kind])});\n`);
    chmodSync(file, 0o700);
    return `node ${file}`;
  };

  return {
    program,
    /** Those running now, the oldest first. */
    running: () => [...agents],
    /** The one agent there is; a scenario that has two where one is expected ends here. */
    only: async () => (await waitUntil('one running agent', () => agents, (all) => all.length === 1))[0],
    stop: () => {
      for (const agent of [...agents]) agent.socket.destroy();
      server.close();
    },
  };
}

/** @typedef {Awaited<ReturnType<typeof startAgents>>} Agents */

export class Agent {
  /** What the app told it, in order: `{ heard: 'prompt', text }` and so on. @type {{ heard: string, [key: string]: any }[]} */
  heard = [];
  began = performance.now();
  #made = 0;

  /** @param {import('node:net').Socket} socket @param {() => void} onEnd */
  constructor(socket, onEnd) {
    this.socket = socket;
    this.ended = false;
    let buffer = '';
    socket.setEncoding('utf8');
    socket.on('data', (chunk) => {
      const lines = (buffer + chunk).split('\n');
      buffer = lines.pop() ?? '';
      for (const line of lines) {
        const message = JSON.parse(line);
        if (message.made) this.#made++;
        else this.heard.push(message);
      }
    });
    socket.on('error', () => {});
    socket.on('close', () => { this.ended = true; onEnd(); });
  }

  /** The prompts it was given. */
  get prompts() { return this.heard.filter((h) => h.heard === 'prompt').map((h) => h.text); }

  /** Until the app has told it this often. @param {string} what @param {number} times */
  hears(what, times) {
    return waitUntil(`the agent to hear ${what}`, () => this.heard.filter((h) => h.heard === what).length, (n) => n >= times);
  }

  /** Makes a move and returns once the agent has made it. @param {string} what @param {object} [more] */
  async do(what, more = {}) {
    const before = this.#made;
    this.socket.write(JSON.stringify({ do: what, ...more }) + '\n');
    await waitUntil(`the agent's move '${what}'`, () => this.#made, (made) => made > before || this.ended);
  }
}
