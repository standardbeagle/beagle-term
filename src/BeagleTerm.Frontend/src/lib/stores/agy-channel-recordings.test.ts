/**
 * What the real Antigravity CLI said (tests/fixtures/agy-channel, made by scripts/record-agy-channel.mjs) is a walk the models of its
 * channel allow: checked/agy-session, checked/agy-turn, checked/agy-channel-end and browser/agy-requests. A message that is no step
 * of a model is on a short list here, so a new version that says something new fails until somebody has looked at it.
 *
 * browser/agy-requests is about a panel that shows one request at a time. A recording whose client answered a later one first leaves it
 * there, and stays a walk of checked/agy-channel-end, where agy takes the answers in any order.
 */
import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { modelText, startWalk, type Walk } from '../../test-setup/statewalk-walk';

const RECORDINGS = resolve(process.cwd(), '../../tests/fixtures/agy-channel');

interface Message {
  id?: string | number; method?: string; params?: Record<string, any>; result?: Record<string, any>; error?: { code: number; message: string };
}
interface Line { from: 'client' | 'agent'; message?: Message; exit?: { code: number | null; signal: string | null }; times?: number }

const names = readdirSync(RECORDINGS).map((file) => file.replace('.jsonl', ''));
function read(name: string): Line[] {
  return readFileSync(resolve(RECORDINGS, `${name}.jsonl`), 'utf8').trim().split('\n').slice(1).map((line) => JSON.parse(line));
}

/** What agy says about itself at any time. No state depends on it. */
const ABOUT_ITSELF = ['available_commands_update', 'usage_update', 'session_info_update', 'config_option_update', 'current_mode_update'];
const MODES: Record<string, string> = { default: 'setDefault', 'accept-edits': 'setAcceptEdits', plan: 'setPlan' };
const LIFECYCLE: Record<string, string> = { 'session/new': 'new', 'session/fork': 'fork', 'session/close': 'close', 'session/resume': 'resume' };

/** The walks of one recording: the session's and the channel's end from start to finish, and the turn's and its requests' anew for each turn. */
class Replay {
  session = startWalk(modelText('checked/agy-session'));
  end = startWalk(modelText('checked/agy-channel-end'));
  turn = startWalk(modelText('checked/agy-turn'));
  requests = startWalk(modelText('browser/agy-requests'));
  /** Every walk that was made. */
  walks: Walk[] = [this.session, this.end, this.turn, this.requests];
  asked = new Map<string | number, Message>();
  open = new Map<string | number, Message>();
  /** The model's instances of agy's requests, in the order they came. */
  asks = new Map<string | number, string>();
  /** The same requests in the end's model, by the two that can be open at once. */
  slots = new Map<string | number, string>();
  /** The client answered a request that a panel would not have on screen yet. */
  outOfOrder = false;
  /** The model's prompts, by the id of session/prompt. */
  prompts = new Map<string | number, 'first' | 'second'>();
  /** The status of each tool call; the turn's model follows one at a time. */
  calls = new Map<string, string>();
  followed: string | null = null;
  sessions: string[] = [];
  /** The session of the last turn, until it is closed: opened again, it has had no turn. */
  turnOf = '';

  line({ from, message, exit, times = 1 }: Line) {
    if (exit) return this.exited(exit);
    if (!message) throw new Error('a line with neither a message nor an exit');
    for (let i = 0; i < times; i++) {
      if (from === 'client') this.fromClient(message);
      else this.fromAgent(message);
    }
  }

  private session_(id: string) {
    if (!this.sessions.includes(id)) this.sessions.push(id);
    return ['original', 'copy'][this.sessions.indexOf(id)];
  }

  private fromClient(m: Message) {
    if (m.id === undefined) {
      if (m.method === 'session/cancel') {
        this.turn.do('cancel', 'agent');
        if (this.requests.stateOf('turn') === 'Running' && this.prompts.size) this.requests.do('stop', 'turn');
      } else if (m.method !== '$/cancel_request') throw new Error(`the client has no notification ${m.method}`);
      return;
    }
    if (!m.method) return this.answered(m);
    this.asked.set(m.id, m);
    if (m.method === 'session/load' && this.session_(m.params!.sessionId) === 'original') this.session.do('load', 'original');
    if (m.method === 'session/prompt' && this.session.stateOf(this.session_(m.params!.sessionId)) === 'Open') this.prompted(m.id, m.params!.sessionId);
    if (m.method === 'session/close' && m.params!.sessionId === this.turnOf) {
      this.turn.do('close', 'agent');
      this.turnOf = '';
    }
  }

  private prompted(id: string | number, sessionId: string) {
    this.turnOf = sessionId;
    if (this.turn.stateOf('agent') === 'Working') {
      this.turn.do('steer', 'second');
      this.prompts.set(id, 'second');
      return;
    }
    this.turn = startWalk(modelText('checked/agy-turn'));
    this.requests = startWalk(modelText('browser/agy-requests'));
    this.walks.push(this.turn, this.requests);
    this.asks.clear();
    this.outOfOrder = false;
    this.calls.clear();
    this.followed = null;
    this.prompts = new Map([[id, 'first']]);
    this.turn.do('prompt', 'first');
    this.end.do('prompt', 'prompt');
  }

  /** The client's answer to a request of agy's. */
  private answered({ id, result, error }: Message) {
    const ask = this.asks.get(id!)!;
    this.open.delete(id!);
    if (this.end.stateOf(this.slots.get(id!)!) === 'Open') this.end.do('answer', this.slots.get(id!)!);
    if (this.requests.stateOf(ask) === 'Waits') this.outOfOrder = true;
    if (this.outOfOrder) return;
    const word = result?.outcome?.optionId ?? result?.action;
    if (word === 'allow' || word === 'accept' || word === 'deny' || word === 'decline') {
      // An answer to what a Stop has taken back changes nothing.
      if (this.requests.stateOf(ask) === 'TakenBack') return;
      this.requests.do(word === 'allow' || word === 'accept' ? 'agree' : 'refuse', ask);
    } else if (this.requests.stateOf(ask) !== 'TakenBack') {
      // BeagleTerm answers with an error, and says session/cancel after it: the Stop is one step of the model.
      expect(error).toBeDefined();
    }
  }

  private fromAgent(m: Message) {
    if (m.method && m.id !== undefined) return this.asksFor(m);
    if (m.method === 'session/update') return this.updated(m.params!.update);
    if (m.method) throw new Error(`agy has no notification ${m.method}`);
    const request = this.asked.get(m.id!)!;
    this.asked.delete(m.id!);
    this.replied(request, m);
  }

  private asksFor({ id, method, params }: Message) {
    const question = method === 'elicitation/create';
    if (!question && method !== 'session/request_permission') throw new Error(`agy has no request ${method}`);
    if (question) expect(params!.mode).toBe('form');
    else expect(params!.options.map((o: { optionId: string; kind: string }) => `${o.optionId}:${o.kind}`)).toEqual(['allow:allow_once', 'deny:reject_once']);
    expect(this.calls.get(question ? params!.toolCallId : params!.toolCall.toolCallId)).toBe('pending');
    const ask = `request${this.asks.size + 1}`;
    this.asks.set(id!, ask);
    this.requests.do(this.open.size ? 'asksBehind' : 'asks', ask);
    const slot = ['request1', 'request2'].find((name) => this.end.stateOf(name) !== 'Open')!;
    this.slots.set(id!, slot);
    this.end.do('asks', slot);
    this.open.set(id!, params!);
  }

  private updated(update: Record<string, any>) {
    const kind: string = update.sessionUpdate;
    if (ABOUT_ITSELF.includes(kind)) return;
    if (this.session.stateOf('original') === 'Loading') return this.session.do('replays', 'history');
    if (kind === 'agent_message_chunk' || kind === 'agent_thought_chunk') {
      // It says something else while a question of a client without forms stays pending.
      if (this.turn.stateOf('call') === 'Asking' && this.open.size === 0) this.turn.do('drops', 'call');
      return this.turn.do('says', 'agent');
    }
    if (kind !== 'tool_call' && kind !== 'tool_call_update') throw new Error(`agy has no update ${kind}`);
    const id: string = update.toolCallId;
    expect(this.calls.has(id), `${kind} of ${id}`).toBe(kind === 'tool_call_update');
    this.calls.set(id, update.status);
    const over = (call: string | null) => !call || ['completed', 'failed'].includes(this.calls.get(call)!);
    if (kind === 'tool_call' && (this.followed === null || over(this.followed))) {
      this.followed = id;
      return this.turn.do(update.status === 'pending' ? 'startsAsking' : 'starts', 'call');
    }
    if (id !== this.followed) return;
    this.turn.do({ pending: 'waits', in_progress: 'goesOn', completed: 'completes', failed: 'failsToRun' }[update.status as string]!, 'call');
  }

  private replied({ id, method, params }: Message, { result, error }: Message) {
    if (method === 'session/prompt') return this.promptReplied(id!, result, error);
    if (error) {
      // Refused, and no state changes. Each code is in docs/design/agy-channel/spec.md, "Errors".
      expect([-32000, -32002, -32601, -32602]).toContain(error.code);
      if (error.code === -32000 && this.session.stateOf('account') === 'In') this.session.do('signedOut', 'account');
      if (error.code === -32602 && method === 'session/set_mode') expect(MODES[params!.modeId]).toBeUndefined();
      return;
    }
    if (method === 'initialize') {
      expect(result!.protocolVersion).toBe(1);
      return this.session.do('initialize', 'channel');
    }
    if (method === 'session/load') {
      this.session.do('replaysTheLast', 'history');
      return this.session.do('loaded', 'original');
    }
    if (LIFECYCLE[method!]) return this.session.do(LIFECYCLE[method!], this.session_(method === 'session/new' || method === 'session/fork' ? result!.sessionId : params!.sessionId));
    const mode = method === 'session/set_mode' ? params!.modeId : method === 'session/set_config_option' && params!.configId === 'mode' ? params!.value : null;
    if (mode) return this.session.do(MODES[mode], 'mode');
    if (!['session/list', 'session/set_config_option', 'session/set_model'].includes(method!)) throw new Error(`agy answered ${method}, which no model has`);
  }

  private promptReplied(id: string | number, result?: Record<string, any>, error?: Message['error']) {
    const prompt = this.prompts.get(id);
    if (!prompt) {
      // The session is closed.
      expect(error?.code).toBe(-32002);
      return;
    }
    if (prompt === 'first' && this.turn.stateOf('first') === 'Steered') {
      expect(result).toEqual({ stopReason: 'end_turn' });
      return;
    }
    expect(result!.usage).toBeDefined();
    expect(['end_turn', 'cancelled']).toContain(result!.stopReason);
    const cancelled = result!.stopReason === 'cancelled';
    this.turn.do(cancelled ? 'cancelled' : 'ends', prompt);
    if (cancelled && this.requests.stateOf('turn') === 'Running') this.requests.do('stop', 'turn');
    if (!this.outOfOrder) this.requests.do(cancelled ? 'endsStopped' : 'ends', 'turn');
    // What is still open was taken back with the turn.
    for (const slot of ['request1', 'request2']) if (this.end.stateOf(slot) === 'Open') this.end.do('answer', slot);
    this.end.do('answered', 'prompt');
  }

  private exited({ code, signal }: { code: number | null; signal: string | null }) {
    if (signal) return this.end.do('dies', 'agy');
    expect(code).toBe(0);
    this.end.do('closeInput', 'input');
    this.end.do('exits', 'agy');
  }
}

function replay(name: string): Replay {
  const replayed = new Replay();
  for (const line of read(name)) replayed.line(line);
  return replayed;
}

describe('what the real agy said', () => {
  it.each(names)('is a walk of its models: %s', (name) => {
    const { end } = replay(name);
    expect(end.stateOf('agy')).toBe('Ended');
  });

  it('has two requests open at once, of one turn and of two subagents, and agy takes the answers in either order', () => {
    const { requests } = replay('two-approvals-in-order');
    expect(requests.steps).toEqual(['asks request1', 'asksBehind request2', 'agree request1', 'agree request2', 'ends turn']);
    expect(names.filter((name) => replay(name).outOfOrder)).toEqual(['two-approvals', 'two-subagents']);
    for (const name of ['two-approvals', 'two-subagents'])
      expect(replay(name).end.steps, name).toEqual(expect.arrayContaining(['asks request1', 'asks request2', 'answer request2', 'answer request1', 'answered prompt']));
  });

  it('covers each step of the turn and of the requests that a recording can show', () => {
    const steps = new Set(names.flatMap((name) => replay(name).walks.flatMap((walk) => walk.steps.map((step) => step.split(' ')[0]))));
    // Not recorded: a turn that fails (it would take an empty account), a sign-in (it opens a browser),
    // and a conversation loaded by a new agy.
    for (const step of ['prompt', 'steer', 'says', 'cancel', 'close', 'ends', 'cancelled', 'starts', 'startsAsking', 'waits', 'goesOn', 'drops', 'completes',
      'failsToRun', 'asks', 'asksBehind', 'agree', 'refuse', 'stop', 'endsStopped', 'signedOut', 'load', 'replays', 'loaded', 'resume', 'fork', 'exits', 'dies'])
      expect([...steps], step).toContain(step);
  });

  it('keeps no text that is not a word of the protocol, a public name or a prompt of the recorder', () => {
    const recorder = readFileSync(resolve(process.cwd(), '../../scripts/record-agy-channel.mjs'), 'utf8');
    const texts = names.flatMap((name) => read(name)).flatMap(({ message: m }) => [
      ...(m?.method === 'session/prompt' ? [] : [m?.params?.cwd, m?.params?.message, m?.params?.update?.title, m?.params?.update?.content?.text, m?.params?.toolCall?.title]),
      ...Object.values({ ...m?.params?.update?.args, ...m?.params?.update?.rawInput, ...m?.params?.toolCall?.rawInput })
    ]).filter((text) => typeof text === 'string');
    expect(new Set(texts)).toEqual(new Set(['<text>']));
    for (const { message: m } of names.flatMap((name) => read(name)))
      if (m?.method === 'session/prompt') expect(recorder).toContain(m.params!.prompt[0].text.slice(0, 20).split('"')[0]);
  });
});
