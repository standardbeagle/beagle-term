/**
 * What the real Cursor CLI said (tests/fixtures/cursor-cli-channel, made by scripts/record-cursor-channel.mjs) is a walk that its
 * models allow. Turned into steps here: a message is an action of the model, by the request it answers.
 *
 * The recordings are of a program that is signed out. What only a signed-in one says (a turn, its questions, a cancel) is not proven
 * here; docs/design/cursor-cli-channel/spec.md says from where it is known.
 */
import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { modelText, startWalk } from '../../test-setup/statewalk-walk';

const FOLDER = resolve(process.cwd(), '../../tests/fixtures/cursor-cli-channel');

interface Message { id?: number; method?: string; params?: unknown; result?: Record<string, unknown>; error?: { code: number; data?: unknown } }
interface Line { recording?: string; version?: string; from?: 'client' | 'agent'; message?: Message; event?: string; code?: number }

const read = (name: string): Line[] =>
  readFileSync(resolve(FOLDER, `${name}.jsonl`), 'utf8').trim().split('\n').map((line) => JSON.parse(line) as Line);

/** Each answer of Cursor with the request it answers, in the order the answers came. */
function answers(lines: Line[]) {
  const asked = new Map<number, string>();
  const open: { method: string; answer: Message; openThen: number }[] = [];
  for (const { from, message } of lines) {
    if (!message || message.id === undefined) continue;
    if (from === 'client') { asked.set(message.id, message.method!); continue; }
    const method = asked.get(message.id);
    if (!method) throw new Error(`Cursor answered ${message.id}, which nobody asked`);
    open.push({ method, answer: message, openThen: asked.size });
    asked.delete(message.id);
  }
  return open;
}

/** The action of cursor-cli-session that an answer of Cursor is. */
function sessionStep(method: string, { error }: Message): string {
  switch (method) {
    case 'initialize': if (!error) return 'initialized'; break;
    case 'session/load': return error ? 'loadRefused' : 'loaded';
    case 'session/new':
      if (!error) return 'created';
      if (error.code === -32000) return 'refusedSignIn';
      if (error.code === -32600) return 'refusedTrust';
  }
  throw new Error(`no action of the model is ${method} answered with ${JSON.stringify(error)}`);
}

describe('recordings of Cursor CLI 2026.12.29-c9d2c23', () => {
  it('are all of the version the models are of', () => {
    const files = readdirSync(FOLDER);
    expect(files.sort()).toEqual(['signed-out-requests.jsonl', 'signed-out-start.jsonl']);
    for (const file of files) expect(read(file.replace('.jsonl', ''))[0].version).toBe('2026.12.29-c9d2c23');
    for (const model of ['session', 'turn', 'requests', 'channel-end'])
      expect(modelText(`window/cursor-cli-${model}`)).toContain('2026.12.29-c9d2c23');
  });

  it('a start without a sign-in is a walk of cursor-cli-session', () => {
    const walk = startWalk(modelText('window/cursor-cli-session'));
    for (const { method, answer } of answers(read('signed-out-start'))) walk.do(sessionStep(method, answer), 'session');
    expect(walk.stateOf('session')).toBe('SignedOut');
    expect(walk.stateOf('chat')).toBe('NeedsUser');
    expect(walk.unfinished()).toEqual([]);
  });

  it('a program that lost its input runs on until it is ended, as cursor-cli-channel-end has it', () => {
    const events = read('signed-out-start').filter((l) => l.event).map((l) => l.event);
    expect(events).toEqual(['input-closed', 'still-running', 'told-to-end', 'ended']);
    const walk = startWalk(modelText('window/cursor-cli-channel-end'));
    // Closing its input ended nothing, so the end is the daemon's: `close` is the only step to it.
    expect(walk.stateOf('program')).toBe('Running');
    walk.do('close', 'chat');
    expect(walk.stateOf('program')).toBe('Ended');
  });

  it('has two requests open at once, each with its own answer', () => {
    const all = answers(read('signed-out-requests'));
    expect(Math.max(...all.map((a) => a.openThen))).toBe(2);
    expect(all.slice(-2).map((a) => [a.method, a.answer.error?.code])).toEqual([['session/list', -32000], ['session/new', -32000]]);
  });

  it('answers what BeagleTerm does not send as the list says', () => {
    const codes = Object.fromEntries(answers(read('signed-out-requests')).slice(0, -2).map((a) => [a.method, a.answer.error?.code ?? 'ok']));
    expect(codes).toEqual({
      initialize: 'ok',
      'session/list': -32000,
      'session/resume': -32601,
      'session/prompt': -32603,
      'session/set_mode': -32603,
      'session/set_config_option': -32602,
      'session/close': -32601,
      'cursor/list_available_models': -32000,
      authenticate: -32602,
      'session/new': -32602
    });
  });
});
