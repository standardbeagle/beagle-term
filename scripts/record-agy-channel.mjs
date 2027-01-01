#!/usr/bin/env node
// Records what the real Antigravity CLI (`agy acp`) and a client say to each other, as the evidence for the models
// tests/Statewalk/models/checked/agy-*.kdl and browser/acp/agy-requests.kdl. src/BeagleTerm.Frontend/src/lib/stores/agy-channel-recordings.test.ts then checks
// that every recording is a walk the models allow.
//
//   node scripts/record-agy-channel.mjs --out tests/fixtures/agy-channel [--agy <program>] [--raw <folder>] [scenario ...]
//   node scripts/record-agy-channel.mjs --out tests/fixtures/agy-channel --clean <folder> [scenario ...]
//
// It runs a real, signed-in agy: it uses the account's quota, and agy works in throwaway folders under --work (default: the
// user's cache). So it is run by hand, never by a test. It never signs in, and never signs out.
//
// What is written is cleaned by a list of what may stay (`clean`): every text that is not a word of the protocol, a public name of
// agy's or a prompt from this file becomes "<text>", and every id is numbered. A line that comes many times in a row is
// written once with its number (`times`), and a long list of choices is cut to its first ones. --raw keeps the uncleaned lines for the
// person who runs it, and --clean cleans such a folder again without running agy; they hold account and settings details and must
// not be committed.
import { execFileSync, spawn } from 'node:child_process'
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { createInterface } from 'node:readline'
import { homedir } from 'node:os'
import { join } from 'node:path'

const args = process.argv.slice(2)
const option = (name, otherwise) => {
  const at = args.indexOf(name)
  return at < 0 ? otherwise : args.splice(at, 2)[1]
}
const out = option('--out')
const raw = option('--raw')
const program = option('--agy', 'agy')
const rawBefore = option('--clean')
const work = option('--work', join(homedir(), '.cache/agent-work/agy-channel'))
if (!out) throw new Error('--out names the folder for the recordings')

/** What BeagleTerm announces (AcpService.CreateSessionAsync). */
const beagleTerm = {
  fs: { readTextFile: true, writeTextFile: true },
  session: { configOptions: { boolean: {} }, compaction: {} },
  elicitation: { form: {}, url: {} },
  terminal: true,
}
const pause = (ms) => new Promise((done) => setTimeout(done, ms))

/** One agy program and the lines that pass. */
class Channel {
  lines = []
  #open = new Map()
  #next = 0
  #heard = []
  /** The agent's requests that nobody has answered, oldest first. */
  asked = []
  constructor(extraArgs = [], cwd) {
    this.child = spawn(program, ['acp', ...extraArgs], { cwd, stdio: ['pipe', 'pipe', 'ignore'] })
    this.ended = new Promise((done) => this.child.on('exit', (code, signal) => {
      this.lines.push({ from: 'agent', exit: { code, signal } })
      this.#wake()
      done()
    }))
    createInterface({ input: this.child.stdout }).on('line', (line) => {
      const message = JSON.parse(line)
      this.lines.push({ from: 'agent', message })
      if (message.method && message.id != null) this.asked.push(message)
      else if (message.id != null) this.#open.get(message.id)?.(message)
      this.#wake()
    })
  }
  #wake() { for (const look of [...this.#heard]) look() }
  send(message) {
    this.lines.push({ from: 'client', message: { jsonrpc: '2.0', ...message } })
    this.child.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n')
  }
  /** The client's only way to end agy. It is no message, and is written down because agy's end follows from it. */
  closeInput() {
    if (this.child.exitCode === null && this.child.signalCode === null) this.lines.push({ from: 'client', inputClosed: true })
    this.child.stdin.end()
  }
  /** Sends a request; `answered` is its answer. Not awaited where a scenario goes on meanwhile. */
  request(method, params) {
    const id = ++this.#next
    const answered = new Promise((done) => this.#open.set(id, done))
    this.send({ id, method, params })
    return answered
  }
  answer(request, result) {
    this.asked = this.asked.filter((r) => r !== request)
    this.send({ id: request.id, result })
  }
  fail(request, code, message) {
    this.asked = this.asked.filter((r) => r !== request)
    this.send({ id: request.id, error: { code, message } })
  }
  /** Waits until `seen` holds, at most `seconds`; a scenario that waits in vain fails. */
  async until(what, seen, seconds = 120) {
    if (seen()) return
    await new Promise((done, fail) => {
      const look = () => { if (seen()) { clearTimeout(timer); this.#heard = this.#heard.filter((l) => l !== look); done() } }
      const timer = setTimeout(() => { this.#heard = this.#heard.filter((l) => l !== look); fail(new Error(`waited ${seconds} s for ${what}`)) }, seconds * 1000)
      this.#heard.push(look)
    })
  }
  updates(kind) { return this.lines.filter((l) => l.from === 'agent' && l.message?.params?.update?.sessionUpdate === kind) }
  async start(cwd, capabilities = beagleTerm) {
    await this.request('initialize', { protocolVersion: 1, clientCapabilities: capabilities })
    const created = await this.request('session/new', { cwd, mcpServers: [] })
    this.session = created.result?.sessionId
    if (this.session) await this.request('session/set_mode', { sessionId: this.session, modeId: 'default' })
    return created
  }
  prompt(text, session = this.session) { return this.request('session/prompt', { sessionId: session, prompt: [{ type: 'text', text }] }) }
  /** Answers whatever is asked, with the option or action that `choose` names, until the prompt ends. */
  async finish(turn, choose = allow) {
    let over = false
    turn.then(() => { over = true })
    while (!over) {
      await Promise.race([turn, this.until('a request or the end of the turn', () => over || this.asked.length > 0, 240)])
      for (const r of [...this.asked]) this.answer(r, choose(r))
    }
    return turn
  }
  async close() {
    this.closeInput()
    const late = Symbol('late')
    if (await Promise.race([this.ended, pause(10000).then(() => late)]) !== late) return
    this.child.kill()
    throw new Error('agy did not end within 10 s of the end of its input')
  }
}

const firstOf = (schema) => schema.enum?.[0] ?? schema.oneOf?.[0]?.const ?? (schema.type === 'boolean' ? true : schema.type === 'array' ? [firstOf(schema.items)] : 'none')
const accept = (r) => ({
  action: 'accept',
  content: Object.fromEntries((r.params.requestedSchema?.required ?? Object.keys(r.params.requestedSchema?.properties ?? {}).slice(0, 1))
    .map((k) => [k, firstOf(r.params.requestedSchema.properties[k])])),
})
const pick = (kind) => (r) => r.method === 'elicitation/create'
  ? accept(r) : { outcome: { outcome: 'selected', optionId: r.params.options.find((o) => o.kind.startsWith(kind)).optionId } }
const allow = pick('allow')
const deny = pick('reject')
const cancelled = { outcome: { outcome: 'cancelled' } }

const twoCommands = 'In one single step, call your run_command tool twice in parallel: once with "touch one.txt" and once with "touch two.txt". Do nothing else. Then reply done.'
const oneCommand = 'Run the shell command "touch one.txt" with your run_command tool. Do nothing else. Then reply done.'
const ask = 'Use your ask_question tool to ask me one question, "Which colour?", with the choices red and blue. Then reply with my choice only.'
const story = 'Write a story of 1500 words about a lighthouse. Use no tools.'

const scenarios = {
  /** Start, one plain turn, the lists a client may ask for, methods agy does not have, and the end by closing its input. */
  async 'plain-turn'(c, cwd) {
    await c.start(cwd)
    await c.prompt('Reply with the single word ok.')
    await c.request('session/list', { cwd })
    await c.request('auth/status', {})
    await c.request('_beagleterm/nothing', {})
  },
  async 'edit-allowed'(c, cwd) {
    await c.start(cwd)
    await c.finish(c.prompt('Add the line "world" to the end of notes.txt with your file editing tool. Then reply done.'))
  },
  async 'command-denied'(c, cwd) {
    await c.start(cwd)
    await c.finish(c.prompt(oneCommand), deny)
  },
  /** A command that runs and ends with an error of its own. */
  async 'command-failed'(c, cwd) {
    await c.start(cwd)
    await c.finish(c.prompt('Run the shell command "echo before; echo wrong >&2; exit 3" with your run_command tool, once. Then reply done, whatever it prints.'))
  },
  /** Two approvals open at once, answered in the other order than they came. */
  async 'two-approvals'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(twoCommands)
    await c.until('two open requests', () => c.asked.length >= 2)
    c.answer(c.asked[1], allow(c.asked[1]))
    await pause(1500)
    await c.finish(turn)
  },
  /** The same two, answered in the order they came, as a client does that shows one at a time. */
  async 'two-approvals-in-order'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(twoCommands)
    await c.until('two open requests', () => c.asked.length >= 2)
    await c.finish(turn)
  },
  /** Two subagents that each ask: the round-1 fault's own case. */
  async 'two-subagents'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt('Start two subagents in parallel with your invoke_subagent tool. The first runs the shell command "touch one.txt", the second runs "touch two.txt". Wait for both, then reply done.')
    await c.until('two open requests', () => c.asked.length >= 2, 180)
    c.answer(c.asked[1], allow(c.asked[1]))
    await pause(1500)
    await c.finish(turn)
  },
  async 'question-answered'(c, cwd) { await c.start(cwd); await c.finish(c.prompt(ask)) },
  async 'question-declined'(c, cwd) { await c.start(cwd); await c.finish(c.prompt(ask), () => ({ action: 'decline' })) },
  /** Stop, as the protocol wants it: the open approval is answered `cancelled`. */
  async 'cancel-while-asking'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(oneCommand)
    await c.until('a request', () => c.asked.length > 0)
    c.send({ method: 'session/cancel', params: { sessionId: c.session } })
    for (const r of [...c.asked]) c.answer(r, cancelled)
    await turn
    await c.prompt('Reply with the single word ok.')
  },
  /** Stop, as BeagleTerm does it: the open approval is answered with an error, before the cancel. */
  async 'cancel-while-asking-with-error'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(oneCommand)
    await c.until('a request', () => c.asked.length > 0)
    for (const r of [...c.asked]) c.fail(r, -32603, 'Permission request abandoned: the turn was aborted.')
    c.send({ method: 'session/cancel', params: { sessionId: c.session } })
    await turn
  },
  /** Stop, and the open approval is not answered until after the turn has ended. */
  async 'cancel-answered-late'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(oneCommand)
    await c.until('a request', () => c.asked.length > 0)
    const open = c.asked[0]
    c.send({ method: 'session/cancel', params: { sessionId: c.session } })
    await turn
    c.answer(open, allow(open))
    await c.prompt('Reply with the single word ok.')
  },
  async 'cancel-while-writing'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(story)
    await c.until('some text', () => c.updates('agent_message_chunk').length > 1)
    c.send({ method: 'session/cancel', params: { sessionId: c.session } })
    await turn
  },
  /** A cancel with nothing to cancel. */
  async 'cancel-when-idle'(c, cwd) {
    await c.start(cwd)
    c.send({ method: 'session/cancel', params: { sessionId: c.session } })
    await c.prompt('Reply with the single word ok.')
  },
  /** agy's own: a second prompt during a turn steers it. */
  async 'steered-turn'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(story)
    await c.until('some text', () => c.updates('agent_message_chunk').length > 1)
    const second = c.prompt('Stop the story. Reply with the single word ok.')
    await Promise.all([turn, second])
  },
  async 'settings'(c, cwd) {
    const created = await c.start(cwd)
    const config = (configId, value) => c.request('session/set_config_option', { sessionId: c.session, configId, value })
    await config('mode', 'plan')
    await config('thought_level', 'low')
    await config('model', 'no-such-model')
    await config('no-such-option', 'x')
    await c.request('session/set_mode', { sessionId: c.session, modeId: 'no-such-mode' })
    await c.request('session/set_model', { sessionId: c.session, modelId: created.result.models.currentModelId })
  },
  /** A setting changed while a turn runs. */
  async 'settings-during-turn'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(story)
    await c.until('some text', () => c.updates('agent_message_chunk').length > 0)
    await c.request('session/set_config_option', { sessionId: c.session, configId: 'mode', value: 'accept-edits' })
    await turn
  },
  async 'plan-mode'(c, cwd) {
    await c.start(cwd)
    await c.request('session/set_mode', { sessionId: c.session, modeId: 'plan' })
    await c.finish(c.prompt('Plan how to add a second file next.txt holding the word next. Write the plan only.'))
  },
  /** A plan, and the message that approves it after the mode is set back. */
  async 'plan-approved'(c, cwd) {
    await c.start(cwd)
    await c.request('session/set_mode', { sessionId: c.session, modeId: 'plan' })
    await c.finish(c.prompt('Plan how to add a second file next.txt holding the word next. Write the plan only.'))
    await c.request('session/set_config_option', { sessionId: c.session, configId: 'mode', value: 'default' })
    await c.finish(c.prompt('I approve the plan. Carry it out.'))
  },
  /** Close, load with its replay, resume without one, fork, and the errors of an unknown session. */
  async 'load-resume-fork'(c, cwd) {
    await c.start(cwd)
    await c.finish(c.prompt(oneCommand))
    const setup = { sessionId: c.session, cwd, mcpServers: [] }
    await c.request('session/close', { sessionId: c.session })
    await c.prompt('Reply with the single word ok.')
    await c.request('session/load', setup)
    await c.request('session/close', { sessionId: c.session })
    await c.request('session/resume', setup)
    await c.prompt('Reply with the single word ok.')
    const forked = await c.request('session/fork', setup)
    await c.prompt('Reply with the single word ok.', forked.result.sessionId)
    await c.request('session/load', { ...setup, sessionId: '00000000-0000-4000-8000-000000000000' })
    await c.request('session/delete', { sessionId: forked.result.sessionId })
  },
  async 'close-during-turn'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(oneCommand)
    await c.until('a request', () => c.asked.length > 0)
    await c.request('session/close', { sessionId: c.session })
    await turn
  },
  async 'before-initialize'(c, cwd) {
    await c.request('session/new', { cwd, mcpServers: [] })
    await c.request('initialize', { protocolVersion: 99, clientCapabilities: {} })
    await c.request('initialize', { protocolVersion: 1, clientCapabilities: {} })
  },
  /** The client says it can do nothing: what agy does with a question then. */
  async 'question-without-forms'(c, cwd) { await c.start(cwd, {}); await c.finish(c.prompt(ask)) },
  async 'request-cancelled'(c, cwd) {
    await c.start(cwd)
    const turn = c.prompt(story)
    await c.until('some text', () => c.updates('agent_message_chunk').length > 1)
    c.send({ method: '$/cancel_request', params: { requestId: 3 } })
    c.send({ method: '$/cancel_request', params: { requestId: c.lines.findLast((l) => l.message?.method === 'session/prompt').message.id } })
    await turn
  },
  /** Its input is closed in the middle of a turn. */
  async 'input-closed-during-turn'(c, cwd) {
    await c.start(cwd)
    void c.prompt(story)
    await c.until('some text', () => c.updates('agent_message_chunk').length > 1)
  },
  async 'killed-while-asking'(c, cwd) {
    await c.start(cwd)
    void c.prompt(oneCommand)
    await c.until('a request', () => c.asked.length > 0)
    c.child.kill('SIGKILL')
    await c.ended
  },
  /** An agy with an empty data folder: nobody is signed in. No sign-in is started. */
  'signed-out': Object.assign(async (c, cwd) => {
    await c.start(cwd)
    await c.request('session/list', { cwd })
  }, { args: (folder) => ['--gemini-dir', join(folder, 'empty')] }),
}

/** The words of a recording that may stay, by the name of their field. Everything else that is text is replaced. */
const keep = new Set(['jsonrpc', 'method', 'sessionUpdate', 'type', 'kind', 'status', 'stopReason', 'mode', 'modeId', 'currentModeId', 'optionId', 'outcome',
  'action', 'category', 'configId', 'currentModelId', 'modelId', 'severity', 'signal', 'version', 'triggerType', 'trigger', 'reason'])
const ids = { sessionId: 'session', toolCallId: 'call', messageId: 'message', elicitationId: 'question', requestId: 'request' }
const builtInCommands = new Set(['goal', 'compact', 'plan', 'usage'])
/** agy's own tools. Any other tool is one that somebody set up. */
const builtInTools = new Set(['ask_question', 'edit_file', 'invoke_subagent', 'read_file', 'run_command'])
/** Lists of choices, of which the first ones show the shape. */
const cut = new Set(['availableModels', 'options', 'sessions'])

function cleaner() {
  const known = new Map()
  const number = (kind, value) => {
    if (typeof value !== 'string') return value
    if (!known.has(value)) known.set(value, `${kind}-${[...known.values()].filter((v) => v.startsWith(kind + '-')).length + 1}`)
    return known.get(value)
  }
  const walk = (value, field, path) => {
    if (Array.isArray(value)) {
      if (field === 'availableCommands') value = value.filter((c) => builtInCommands.has(c.name))
      if (cut.has(field)) value = value.slice(0, field === 'sessions' ? 1 : 3)
      return value.map((v) => walk(v, field, path))
    }
    if (value && typeof value === 'object') {
      const at = [...path, field]
      return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, walk(v, k, at)]))
    }
    if (typeof value !== 'string') return value
    // The id of a subagent's call is the subagent's own id, a colon and the call's.
    const bySubagent = field === 'toolCallId' && /^([0-9a-f-]{36}):(.+)$/.exec(value)
    if (bySubagent) return `${number('subagent', bySubagent[1])}:${number(ids[field], bySubagent[2])}`
    if (ids[field]) return number(ids[field], value)
    if (keep.has(field)) return value
    // Names agy gives to everybody: its modes, models and settings, its sign-in methods, the options of an approval.
    if (path.some((p) => ['agentInfo', 'authMethods', 'configOptions', 'modes', 'models', 'options', 'availableCommands'].includes(p))) return value
    if (field === 'value') return value
    if (field === 'name' && builtInTools.has(value)) return value
    if (path.includes('error') && field === 'message') return [...known].reduce((text, [real, name]) => text.replaceAll(real, name), value)
    return '<text>'
  }
  return (line) => {
    if (!line.message) return line
    const { id, method, params, result, error, ...rest } = line.message
    const cleaned = { ...rest, ...(id === undefined ? {} : { id }), ...(method ? { method } : {}) }
    if (params) cleaned.params = method === 'session/prompt' ? { ...walk(params, 'params', []), prompt: params.prompt } : walk(params, 'params', [])
    if (result !== undefined) cleaned.result = walk(result, 'result', [])
    if (error) cleaned.error = walk(error, 'error', [])
    return { from: line.from, message: cleaned }
  }
}

/** The cleaned recording as it is written, each run of the same line once. */
function recording(head, lines) {
  const clean = cleaner()
  const written = [JSON.stringify(head)]
  let last, times = 0
  const flush = () => { if (last) written.push(times === 1 ? last : JSON.stringify({ ...JSON.parse(last), times })) }
  for (const line of lines.map((l) => JSON.stringify(clean(l)))) {
    if (line === last) { times++; continue }
    flush()
    last = line
    times = 1
  }
  flush()
  return written.join('\n') + '\n'
}

function record(name) {
  const scenario = scenarios[name]
  const folder = mkdtempSync(join(work, name + '-'))
  const project = join(folder, 'project')
  mkdirSync(project)
  execFileSync('git', ['init', '-q', project])
  writeFileSync(join(project, 'notes.txt'), 'hello\n')
  const channel = new Channel(scenario.args?.(folder), project)
  return scenario(channel, project).then(() => {}, (e) => e).then(async (error) => {
    const stuck = await channel.close().then(() => {}, (e) => e)
    return { error: error ?? stuck, lines: channel.lines }
  })
}

mkdirSync(out, { recursive: true })
mkdirSync(work, { recursive: true })
if (raw) mkdirSync(raw, { recursive: true })
const version = rawBefore ? '' : execFileSync(program, ['--version'], { encoding: 'utf8' }).trim()
let failed = 0
for (const name of args.length ? args : Object.keys(scenarios)) {
  if (!scenarios[name]) throw new Error(`no scenario ${name}`)
  if (rawBefore) {
    const [head, ...lines] = readFileSync(join(rawBefore, name + '.jsonl'), 'utf8').trim().split('\n').map((l) => JSON.parse(l))
    writeFileSync(join(out, name + '.jsonl'), recording(head, lines))
    continue
  }
  const head = { recording: name, program: 'agy acp', version, on: new Date().toLocaleDateString('sv'), platform: process.platform }
  const { error, lines } = await record(name)
  if (raw) writeFileSync(join(raw, name + '.jsonl'), [head, ...lines].map((l) => JSON.stringify(l)).join('\n') + '\n')
  if (error) { failed++; console.log(`${name}: FAILED, not written: ${error.message}`); continue }
  writeFileSync(join(out, name + '.jsonl'), recording(head, lines))
  console.log(`${name}: ${lines.length} lines`)
}
process.exit(failed ? 1 : 0)
