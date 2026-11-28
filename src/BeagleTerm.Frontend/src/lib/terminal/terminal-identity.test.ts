import { describe, it, expect } from 'vitest';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { registerTerminalIdentity, xtversionReply, TERMINAL_NAME, TERMINAL_VERSION, type IdentityTerminal } from './terminal-identity';

function fakeTerminal() {
  let handler: ((params: (number | number[])[]) => boolean) | undefined;
  let registered: { prefix?: string; final: string } | undefined;
  const inputs: Array<{ data: string; user?: boolean }> = [];
  const term: IdentityTerminal = {
    parser: {
      registerCsiHandler(id, h) { registered = id; handler = h; return { dispose() { handler = undefined; } }; }
    },
    input(data, user) { inputs.push({ data, user }); }
  };
  return { term, inputs, registered: () => registered, send: (p: (number | number[])[]) => handler!(p) };
}

describe('terminal identity', () => {
  it('is the version the app ships as', () => {
    const pkg = JSON.parse(readFileSync(resolve(__dirname, '../../../package.json'), 'utf8'));
    expect(TERMINAL_VERSION).toBe(pkg.version);
    expect(TERMINAL_NAME).toBe('BeagleTerm');
  });

  it('answers XTVERSION with DCS > | name version ST, as terminal output not typing', () => {
    const t = fakeTerminal();
    registerTerminalIdentity(t.term);
    expect(t.registered()).toEqual({ prefix: '>', final: 'q' });
    expect(t.send([])).toBe(true);
    expect(t.send([0])).toBe(true);
    expect(t.inputs).toEqual([
      { data: `\x1bP>|BeagleTerm ${TERMINAL_VERSION}\x1b\\`, user: false },
      { data: xtversionReply(), user: false }
    ]);
  });

  it('leaves other CSI > q parameters to xterm', () => {
    const t = fakeTerminal();
    registerTerminalIdentity(t.term);
    expect(t.send([1])).toBe(false);
    expect(t.inputs).toEqual([]);
  });
});
