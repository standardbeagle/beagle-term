/**
 * What the real Antigravity CLI said (tests/fixtures/agy-channel, made by scripts/record-agy-channel.mjs) is a walk the models of its
 * channel allow: checked/agy-session, checked/agy-turn, checked/agy-channel-end and browser/acp/agy-requests. A message that is no step
 * of a model is on a short list here, so a new version that says something new fails until somebody has looked at it.
 *
 * browser/acp/agy-requests is about a panel that shows one request at a time. A recording whose client answered a later one first leaves it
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
interface Line { from: 'client' | 'agent'; message?: Message; inputClosed?: true; exit?: { code: number | null; signal: string | null }; times?: number }

const names = readdirSync(RECORDINGS).map((file) => file.replace('.jsonl', ''));
function read(name: string): Line[] {
  return readFileSync(resolve(RECORDINGS, `${name}.jsonl`), 'utf8').trim().split('\n').slice(1).map((line) => JSON.parse(line));
}

/** What agy says about itself at any time. No state depends on it. */
const ABOUT_ITSELF = ['available_commands_update', 'usage_update', 'session_info_update', 'config_option_update', 'current_mode_update'];
/** agy's own names and sentences, the same for everybody, and the recorder's. */
const PUBLIC = [
  '<text>', 'Antigravity ACP Server', 'Authentication required', 'Permission request abandoned: the turn was aborted.',
  'Continue with Google', 'Log in with your Google account', 'Gemini API key', 'Use an API key with Gemini Developer API', 'Gemini Enterprise Agent Platform',
  'Use Gemini Enterprise Agent Platform (formerly Vertex AI) with Application Default Credentials',
  'Accept edits', 'Approve file edits in the workspace without asking.', 'Ask before edits and commands, per your permission settings.',
  'Plan carefully before executing a task.', 'Thinking Level', 'Compact the conversation now (summarize history to free up the context window).',
  'Run until the specified goal is completely finished.', 'Show session token usage and account quota',
  'Method not found: _beagleterm/nothing', 'Method not found: auth/status', 'Method not found: session/delete', 'Session not found: session-1', 'Session not found: session-3',
  'Unknown config option: no-such-option', 'Unknown mode: no-such-mode', 'Unknown model ID: no-such-model'
];
/** What session/load sends again. */
const REPLAYED = ['user_message_chunk', 'agent_message_chunk', 'agent_thought_chunk', 'tool_call', 'tool_call_update'];
const MODES: Record<string, string> = { default: 'setDefault', 'accept-edits': 'setAcceptEdits', plan: 'setPlan' };
const LIFECYCLE: Record<string, string> = { 'session/new': 'new', 'session/fork': 'fork', 'session/close': 'close', 'session/resume': 'resume' };

/** One turn. The model follows one tool call, so calls that run side by side each have a walk of their own, with all the rest of the turn in it. */
class Turn {
  private shared = startWalk(modelText('checked/agy-turn'));
  private steps: [action: string, instance: string][] = [];
  calls = new Map<string, Walk>();

  do(action: string, instance: string) {
    this.steps.push([action, instance]);
    for (const walk of [this.shared, ...this.calls.values()]) walk.do(action, instance);
  }
  stateOf(instance: string) { return this.shared.stateOf(instance); }
  call(id: string) {
    let walk = this.calls.get(id);
    if (!walk) {
      walk = startWalk(modelText('checked/agy-turn'));
      for (const [action, instance] of this.steps) walk.do(action, instance);
      this.calls.set(id, walk);
    }
    return walk;
  }
  walks() { return [this.shared, ...this.calls.values()]; }
}

/** The walks of one recording: the session's and the channel's end from start to finish, and the turn's and its requests' anew for each turn. */
class Replay {
  session = startWalk(modelText('checked/agy-session'));
  end = startWalk(modelText('checked/agy-channel-end'));
  turns = [new Turn()];
  asking = [startWalk(modelText('browser/acp/agy-requests'))];
  /** What was asked of agy and has no answer. */
  asked = new Map<string | number, Message>();
  /** The model's instance of each request of agy's in this turn: `request1` or `request2`, in the order they came. */
  asks = new Map<string | number, string>();
  /** The tool calls agy has asked about. */
  askedAbout = new Set<string>();
  /** The client answered a request that a panel would not have on screen yet. */
  outOfOrder = false;
  /** The model's prompts, by the id of session/prompt. */
  prompts = new Map<string | number, 'first' | 'second'>();
  sessions: string[] = [];
  /** The session of the last turn, and whether its close was sent since: opened again, it has had no turn. */
  turnOf = '';
  turnClosed = false;
  takesForms = false;

  constructor(readonly name: string) {}
  get turn() { return this.turns[this.turns.length - 1]; }
  get requests() { return this.asking[this.asking.length - 1]; }
  walks() { return [this.session, this.end, ...this.asking, ...this.turns.flatMap((turn) => turn.walks())]; }

  line({ from, message, inputClosed, exit, times = 1 }: Line) {
    if (inputClosed) return this.end.do('closeInput', 'input');
    if (exit) return this.exited(exit);
    if (!message) throw new Error('a line with neither a message nor an end');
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
    if (m.method === 'initialize') this.takesForms = !!m.params!.clientCapabilities.elicitation?.form;
    if (m.method === 'session/load' && this.session_(m.params!.sessionId) === 'original') this.session.do('load', 'original');
    if (m.method === 'session/prompt' && this.session.stateOf(this.session_(m.params!.sessionId)) === 'Open') this.prompted(m.id, m.params!.sessionId);
    if (m.method === 'session/close' && m.params!.sessionId === this.turnOf && !this.turnClosed) {
      this.turn.do('close', 'agent');
      this.turnClosed = true;
    }
  }

  private prompted(id: string | number, sessionId: string) {
    this.turnOf = sessionId;
    this.turnClosed = false;
    if (this.turn.stateOf('agent') === 'Working') {
      this.turn.do('steer', 'second');
      this.prompts.set(id, 'second');
      return;
    }
    this.turns.push(new Turn());
    this.asking.push(startWalk(modelText('browser/acp/agy-requests')));
    this.asks.clear();
    this.outOfOrder = false;
    this.prompts = new Map([[id, 'first']]);
    this.turn.do('prompt', 'first');
    this.end.do('prompt', 'prompt');
  }

  /** The client's answer to a request of agy's. */
  private answered({ id, result, error }: Message) {
    const ask = this.asks.get(id!)!;
    this.end.do('answer', ask);
    if (this.requests.stateOf(ask) === 'Waits') this.outOfOrder = true;
    // The Stop has already answered it in the model; what the client says to it then changes nothing.
    if (this.outOfOrder || ['Left', 'TakenBack'].includes(this.requests.stateOf(ask))) return;
    const word = result?.outcome?.optionId ?? result?.action;
    if (word === 'allow' || word === 'accept') this.requests.do('agree', ask);
    else if (word === 'deny' || word === 'decline') this.requests.do('refuse', ask);
    // BeagleTerm answers with an error, and says session/cancel right after it: the Stop is one step of the model.
    else expect(error, 'an answer that is no word of the user').toBeDefined();
  }

  private fromAgent(m: Message) {
    if (m.method && m.id !== undefined) return this.asksFor(m);
    if (m.method === 'session/update') return this.updated(m.params!.sessionId, m.params!.update);
    if (m.method) throw new Error(`agy has no notification ${m.method}`);
    const request = this.asked.get(m.id!)!;
    this.asked.delete(m.id!);
    this.replied(request, m);
  }

  private asksFor({ id, method, params }: Message) {
    const question = method === 'elicitation/create';
    if (!question && method !== 'session/request_permission') throw new Error(`agy has no request ${method}`);
    if (question) expect([this.takesForms, params!.mode]).toEqual([true, 'form']);
    else expect(params!.options.map((o: { optionId: string; kind: string }) => `${o.optionId}:${o.kind}`)).toEqual(['allow:allow_once', 'deny:reject_once']);
    const about: string = question ? params!.toolCallId : params!.toolCall.toolCallId;
    expect(this.turn.calls.get(about)?.stateOf('call'), `the call of request ${id}`).toBe('Asking');
    this.askedAbout.add(about);
    const ask = `request${this.asks.size + 1}`;
    const others = [...this.asks.values()].some((other) => this.end.stateOf(other) === 'Open');
    this.asks.set(id!, ask);
    this.requests.do(others ? 'asksBehind' : 'asks', ask);
    this.end.do('asks', ask);
  }

  private updated(sessionId: string, update: Record<string, any>) {
    const kind: string = update.sessionUpdate;
    if (ABOUT_ITSELF.includes(kind)) return;
    if (this.session.stateOf('original') === 'Loading') {
      expect(this.session_(sessionId)).toBe('original');
      expect(REPLAYED).toContain(kind);
      return this.session.do('replays', 'history');
    }
    expect(sessionId, `the session of ${kind}`).toBe(this.turnOf);
    if (kind === 'agent_message_chunk' || kind === 'agent_thought_chunk') {
      // A client without forms: agy says something else, and its question stays pending.
      if (!this.takesForms) for (const call of this.questions) if (call.stateOf('call') === 'Asking') call.do('drops', 'call');
      return this.turn.do('says', 'agent');
    }
    if (kind !== 'tool_call' && kind !== 'tool_call_update') throw new Error(`agy has no update ${kind}`);
    const id: string = update.toolCallId;
    expect(this.turn.calls.has(id), `${kind} of ${id}`).toBe(kind === 'tool_call_update');
    const call = this.turn.call(id);
    if (update.name === 'ask_question') this.questions.add(call);
    if (kind === 'tool_call') return call.do(update.status === 'pending' ? 'startsAsking' : 'starts', 'call');
    // It never goes on by itself from where it had to ask.
    if (update.status === 'in_progress') expect([...this.askedAbout], 'the calls agy asked about').toContain(id);
    call.do({ pending: 'waits', in_progress: 'goesOn', completed: 'completes', failed: 'failsToRun' }[update.status as string]!, 'call');
  }
  private questions = new Set<Walk>();

  private replied({ id, method, params }: Message, { result, error }: Message) {
    if (method === 'session/prompt') return this.promptReplied(id!, result, error);
    if (error) {
      // Refused, and no state changes. Each code is in docs/design/agy-channel/spec.md, "Endings and errors".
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
    // Each call's walk refuses the end of a turn that leaves it running or asking.
    this.turn.do(cancelled ? 'cancelled' : 'ends', prompt);
    // A close stops the turn as a cancel does.
    if (cancelled && this.requests.stateOf('turn') === 'Running') this.requests.do('stop', 'turn');
    if (!this.outOfOrder) this.requests.do(cancelled ? 'endsStopped' : 'ends', 'turn');
    this.end.do('answered', 'prompt');
  }

  private exited(exit: { code: number | null; signal: string | null }) {
    if (this.name === 'killed-while-asking') {
      expect(exit).toEqual({ code: null, signal: 'SIGKILL' });
      return this.end.do('dies', 'agy');
    }
    expect(exit).toEqual({ code: 0, signal: null });
    this.end.do('exits', 'agy');
  }
}

function replay(name: string): Replay {
  const replayed = new Replay(name);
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
    const steps = new Set(names.flatMap((name) => replay(name).walks().flatMap((walk) => walk.steps.map((step) => step.split(' ')[0]))));
    // Not recorded: a turn that fails (it would take an empty account), a sign-in (it opens a browser),
    // and a conversation loaded by a new agy.
    for (const step of ['prompt', 'steer', 'says', 'cancel', 'close', 'ends', 'cancelled', 'starts', 'startsAsking', 'waits', 'goesOn', 'drops', 'completes',
      'failsToRun', 'asks', 'asksBehind', 'agree', 'refuse', 'stop', 'endsStopped', 'signedOut', 'load', 'replays', 'loaded', 'resume', 'fork', 'exits', 'dies'])
      expect([...steps], step).toContain(step);
  });

  it('keeps no sentence, path or address but public ones and the prompts of the recorder', () => {
    const recorder = readFileSync(resolve(process.cwd(), '../../scripts/record-agy-channel.mjs'), 'utf8');
    const said = new Set<string>();
    const collect = (value: unknown): void => {
      if (typeof value === 'string') said.add(value);
      else if (value && typeof value === 'object') Object.values(value).forEach(collect);
    };
    for (const name of names) for (const { message, ...rest } of read(name)) {
      collect(rest);
      if (message?.method === 'session/prompt') for (const { text } of message.params!.prompt) expect(recorder).toContain(text);
      collect(message?.method === 'session/prompt' ? { ...message, params: { ...message.params, prompt: null } } : message);
    }
    // A word of the protocol, a method, an id, a version. A path or an address is none.
    const isWord = (text: string) => /^(subagent-\d+:)?[A-Za-z0-9_.-]{1,40}$/.test(text) || /^[_a-z$]+(\/[a-z_]+)+$/.test(text);
    expect([...said].filter((text) => !isWord(text) && !PUBLIC.includes(text) && !/^Gemini [A-Z][a-z]+( \([A-Za-z]+\))?$/.test(text))).toEqual([]);
  });
});
