/**
 * What the real `opencode acp` said and heard (tests/fixtures/opencode-channel, made by scripts/record-opencode-channel.mjs)
 * is a walk the models of its channel allow (tests/Statewalk/models/window/opencode-*.kdl), and every message in it is in the
 * coverage table (docs/design/opencode-channel/coverage.md).
 *
 * A step is taken for the message that causes it. What a model says nothing about is skipped here by name, not by failing.
 */
import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { modelText, startWalk, type Walk } from '../../test-setup/statewalk-walk';

const FOLDER = resolve(process.cwd(), '../../tests/fixtures/opencode-channel');
const COVERAGE = resolve(process.cwd(), '../../docs/design/opencode-channel/coverage.md');

interface Message {
  id?: number;
  method?: string;
  params?: { sessionId?: string; configId?: string; toolCall?: { toolCallId: string }; update?: { sessionUpdate: string; toolCallId?: string; status?: string } };
  result?: { stopReason?: string; outcome?: { outcome: string; optionId?: string } } | null;
  error?: { code: number; message: string };
}
interface Line { from: 'agent' | 'client'; message?: Message; ended?: object; started?: string }

const recordings = readdirSync(FOLDER).filter((f) => f.endsWith('.jsonl')).map((file) => {
  const [head, ...lines] = readFileSync(resolve(FOLDER, file), 'utf8').trim().split('\n').map((l) => JSON.parse(l));
  return { name: file.replace('.jsonl', ''), version: head.version as string, lines: lines as Line[] };
});
const recording = (name: string) => recordings.find((r) => r.name === name)!;

const over = (walk: Walk) => expect(walk.unfinished(), walk.steps.join(' → ')).toEqual([]);
const readyChat = () => {
  const walk = startWalk(modelText('window/opencode-session'));
  walk.do('opens', 'chat');
  walk.do('starts', 'chat');
  return walk;
};

/** Starts and settings: a walk for each request that sets up a conversation or changes a setting. */
function walkSessions(lines: Line[]): Walk[] {
  const open = new Map<number, { walk: Walk; method: string }>();
  const walks: Walk[] = [];
  for (const { from, message, started } of lines) {
    if (started) open.clear();
    if (!message) continue;
    const { id, method } = message;
    if (from === 'client' && id !== undefined && method) {
      if (method !== 'session/new' && method !== 'session/load' && method !== 'session/set_config_option') continue;
      const changes = method === 'session/set_config_option';
      const walk = changes ? readyChat() : startWalk(modelText('window/opencode-session'));
      if (changes) walk.do('pick', 'change');
      else walk.do(method === 'session/new' ? 'opens' : 'resumes', 'chat');
      open.set(id, { walk, method });
      walks.push(walk);
    } else if (from === 'agent' && id !== undefined && !method && open.has(id)) {
      const { walk, method: asked } = open.get(id)!;
      open.delete(id);
      if (asked === 'session/new') walk.do(message.error ? 'startRefused' : 'starts', 'chat');
      else if (asked === 'session/set_config_option') walk.do(message.error ? 'refuses' : 'applies', 'change');
      else if (message.error) walk.do('loadRefused', 'chat');
      else walk.do('loads', 'chat');
    }
  }
  return walks;
}

/** Turns: a walk for each prompt. What is streamed belongs to the oldest prompt that is open. */
function walkTurns(lines: Line[]): Walk[] {
  const open: { id: number; walk: Walk; call?: string }[] = [];
  const walks: Walk[] = [];
  for (const { from, message } of lines) {
    if (!message) continue;
    const turn = open[0];
    if (from === 'client') {
      if (message.method === 'session/prompt') {
        const walk = startWalk(modelText('window/opencode-turn'));
        open.push({ id: message.id!, walk });
        walks.push(walk);
      }
      if (message.method === 'session/cancel') turn.walk.do('stop', 'turn');
      continue;
    }
    const ended = message.method ? undefined : open.find((t) => t.id === message.id);
    if (ended) {
      open.splice(open.indexOf(ended), 1);
      if (message.error) ended.walk.do(message.error.code === -32000 ? 'needsSignIn' : 'fails', 'turn');
      else ended.walk.do(message.result?.stopReason === 'cancelled' ? 'endsStopped' : 'ends', 'turn');
    }
    const update = message.params?.update;
    if (!update || !turn) continue;
    const { walk } = turn;
    if (update.sessionUpdate === 'agent_message_chunk' && walk.stateOf('answer') !== 'Part') walk.do('writes', 'answer');
    if (update.sessionUpdate === 'usage_update') walk.do('counts', 'context');
    // The model has one call: the first of the turn.
    if (update.sessionUpdate === 'tool_call' && !turn.call) { turn.call = update.toolCallId; walk.do('uses', 'call'); }
    if (update.sessionUpdate === 'tool_call_update' && update.toolCallId === turn.call && /completed|failed/.test(update.status ?? '')) walk.do('returns', 'call');
  }
  // A stop that was never answered: the recording gave up on it, as the chat does.
  for (const { walk } of open) if (walk.stateOf('turn') === 'Stopping') walk.do('staysSilent', 'turn');
  return walks;
}

/** What is asked in a turn: a walk for each prompt. */
function walkRequests(lines: Line[]): Walk[] {
  let turn: { id: number; walk: Walk; approvals: Map<number, string>; write?: number; setting?: number } | null = null;
  const walks: Walk[] = [];
  for (const { from, message } of lines) {
    if (!message) continue;
    const { id, method } = message;
    if (from === 'client') {
      if (method === 'session/prompt') {
        turn = { id: id!, walk: startWalk(modelText('window/opencode-requests')), approvals: new Map() };
        walks.push(turn.walk);
        continue;
      }
      if (!turn) continue;
      const { walk } = turn;
      if (method === 'session/cancel' && walk.stateOf('turn') === 'Running') walk.do('stop', 'turn');
      if (method === 'session/set_config_option') { turn.setting = id; walk.do('pick', 'setting'); }
      if (method || id === undefined) continue;
      if (id === turn.write) { walk.do('written', 'write'); continue; }
      const approval = turn.approvals.get(id);
      if (!approval) continue;
      // The host releases what is open with an error, right before the cancel.
      if (message.error) walk.do('stop', 'turn');
      else walk.do(message.result?.outcome?.optionId === 'reject' ? 'refuse' : 'allow', approval);
      continue;
    }
    if (!turn) continue;
    const { walk } = turn;
    if (method === 'session/request_permission') {
      const approval = turn.approvals.size ? 'second' : 'first';
      turn.approvals.set(id!, approval);
      walk.do(['asks', 'asksStopped', 'asksBehind', 'asksLate'].find((a) => walk.can(a, approval)) ?? 'asks', approval);
    }
    // The model has one file: that of the first approval.
    if (method === 'fs/write_text_file' && turn.write === undefined) { turn.write = id; walk.do('handsOver', 'write'); }
    if (method) continue;
    if (id === turn.setting) walk.do('applies', 'setting');
    if (id !== turn.id) continue;
    walk.do(message.result?.stopReason === 'cancelled' ? 'endsStopped' : 'ends', 'turn');
    turn = null;
  }
  return walks;
}

/** The end of the program, for a recording with one approval in it. */
function walkEnd(lines: Line[]): Walk {
  const walk = startWalk(modelText('window/opencode-channel-end'));
  const asked = lines.findIndex((l) => l.message?.method === 'session/request_permission');
  const { id } = lines[asked].message!;
  for (const { from, message, ended } of lines.slice(asked + 1)) {
    if (from === 'client' && message?.id === id && !message?.method) walk.do('allow', 'ask');
    if (from === 'agent' && message?.result?.stopReason) walk.do('endsTurn', 'program');
    if (ended) { walk.do('exits', 'program'); break; }
  }
  return walk;
}

describe('recordings of the real opencode are walks of its channel models', () => {
  it('are all of one version', () => {
    expect(recordings.length).toBeGreaterThan(15);
    expect(new Set(recordings.map((r) => r.version))).toEqual(new Set(['1.19.6']));
  });

  it.each(recordings.map((r) => [r.name, r] as const))('%s', (_name, { lines }) => {
    const walks = [...walkSessions(lines), ...walkTurns(lines), ...walkRequests(lines)];
    expect(walks.length).toBeGreaterThan(0);
    walks.forEach(over);
  });

  it.each(['one-refused', 'an-edit', 'setting-while-asked', 'loaded-again', 'killed-while-asked'])('%s, to the end of the program', (name) => {
    const walk = walkEnd(recording(name).lines);
    expect(walk.stateOf('program')).toBe('Gone');
    over(walk);
  });

  it('shows an approval that was open when the program was killed as taken down', () => {
    expect(walkEnd(recording('killed-while-asked').lines).stateOf('ask')).toBe('TakenDown');
  });

  it('has two requests of the program open at once', () => {
    let open = 0;
    const most = recording('two-edits').lines.reduce((max, { from, message }) => {
      if (from === 'agent' && message?.method && message.id !== undefined) open++;
      if (from === 'client' && message && !message.method) open--;
      return Math.max(max, open);
    }, 0);
    expect(most).toBe(2);
  });

  it.each(['stopped-while-two-wait', 'asked-after-a-stop'])('%s: ends the tool call of an approval that came after the stop, before the turn', (name) => {
    const { lines } = recording(name);
    const stop = lines.findIndex((l) => l.message?.method === 'session/cancel');
    const after = lines.slice(stop);
    const asks = after.findIndex((l) => l.message?.method === 'session/request_permission');
    const { toolCallId } = after[asks].message!.params!.toolCall!;
    const callEnds = after.findIndex((l) => l.message?.params?.update?.toolCallId === toolCallId && l.message.params.update.status === 'failed');
    const turnEnds = after.findIndex((l) => l.message?.result?.stopReason === 'cancelled');
    expect(asks).toBeGreaterThan(0);
    expect(callEnds).toBeGreaterThan(asks);
    expect(turnEnds).toBeGreaterThan(callEnds);
  });

  it('holds back the next approval until the one a stop left open is answered', () => {
    const { lines } = recording('asked-after-a-stop');
    const at = (which: (l: Line) => boolean) => lines.findIndex(which);
    const secondPrompt = lines.findLastIndex((l) => l.message?.method === 'session/prompt');
    const toolRuns = lines.findIndex((l, i) => i > secondPrompt && l.message?.params?.update?.status === 'in_progress');
    const lateAnswer = at((l) => l.message?.result?.outcome?.outcome === 'cancelled');
    const nextAsk = lines.findIndex((l, i) => i > secondPrompt && l.message?.method === 'session/request_permission');
    expect([secondPrompt, toolRuns, lateAnswer, nextAsk]).toEqual([secondPrompt, toolRuns, lateAnswer, nextAsk].toSorted((a, b) => a - b));
  });

  it('sends nothing about an approval its subagent waits for', () => {
    const { lines } = recording('a-helper-that-asks');
    expect(lines.some((l) => l.message?.method === 'session/request_permission')).toBe(false);
  });
});

describe('the coverage table', () => {
  const table = readFileSync(COVERAGE, 'utf8');

  it('names every message that was recorded', () => {
    const seen = new Set(recordings.flatMap((r) => r.lines).flatMap(({ message }) =>
      [message?.method, message?.params?.update?.sessionUpdate].filter((name): name is string => !!name && name !== 'no/such_method')));
    expect([...seen].filter((name) => !table.includes(`\`${name}\``))).toEqual([]);
  });
});
