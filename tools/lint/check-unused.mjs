#!/usr/bin/env node
// check-unused.mjs
//
// Finds code that nobody uses when it is added. Three rules:
//
//   1. Exports of src/BeagleTerm.Frontend that no other file imports and their own file does not use,
//      from knip (src/BeagleTerm.Frontend/knip.json names the entry files that nothing imports by name).
//      An export only its own file uses is alive and not reported; a test counts as a user. And Svelte
//      components no file imports: knip takes them for used, because tests read all of src/ by a glob.
//   2. Message names without a counterpart: a window message (`domain:action`) the backend registers and
//      nothing sends, the page sends and nothing registers, or one side pushes and the other never hears;
//      and a session server request (`domain.action`) no client names.
//   3. Stored settings written and never read, or read and never written: `ui:pref` and localStorage keys,
//      contributed preferences, and the session server's server.kdl settings.
//
// Rules 2 and 3 read the sources as text, comments removed. What they know of this code:
//   - A name may be a C# constant, also of another class (BeagleTerm.Capabilities).
//   - A relay registers the keys of a table; a local function may wrap `register`.
//   - A name may be built: `service:${action}`, "desktop:" + op. It counts for `service:start` when that
//     file also has the text 'start'. In the page only in a call that asks or sends: `secret:${id}` is a key.
//   - An answer is matched by its correlation id, so a Reply needs no listener by name.
//   - Some files only LIST names, as a policy. A name there is neither used nor served (LISTS below).
//
// Exceptions: tools/lint/unused-allowlist.txt, one `<rule> <name>  # reason` a line. An entry that matches
// nothing is an error, and `# max-entries: N` is its ceiling, as in event-subscription-allowlist.txt.
//
// Exit code: 0 = nothing new, 1 = findings, stale entries or a wrong max-entries, 2 = could not check.
//
// Usage: node tools/lint/check-unused.mjs [--keys]
//   --keys   Print the key of every finding, the allowed ones too, and exit 0.
//
// Needs the frontend's packages: pnpm --dir src/BeagleTerm.Frontend install --frozen-lockfile
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const LIST = 'tools/lint/unused-allowlist.txt';
const FRONTEND = 'src/BeagleTerm.Frontend';

/** Files that list names to say how each is treated. */
const LISTS = [
  'src/BeagleTerm.Frontend/src/lib/stores/late-delivery.ts',
  'src/BeagleTerm.Web/DeviceGate.cs',
  'src/BeagleTerm/App/Telemetry/FeedbackBuilder.cs'
];

function stop(text) {
  console.error(`ERROR: ${text}`);
  process.exit(2);
}

// --- sources ---------------------------------------------------------------------------------

const STRINGS = {
  cs: String.raw`"""[\s\S]*?"""|\$?@\$?"(?:[^"]|"")*"|"(?:\\.|[^"\\\n])*"|'(?:\\[^'\n]+|[^'\\\n])'`,
  go: '`[^`]*`' + String.raw`|"(?:\\.|[^"\\\n])*"|'(?:\\[^'\n]+|[^'\\\n])'`,
  ts: String.raw`"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'`
};

/** The text with its comments blanked, so that offsets and lines stay as they are. */
function withoutComments(text, language) {
  const comments = String.raw`(?<!:)\/\/.*|\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->`;
  return text.replace(new RegExp(`(${STRINGS[language]})|${comments}`, 'g'),
    (all, string) => string ?? all.replace(/[^\n]/g, ' '));
}

const LANGUAGES = { cs: 'cs', go: 'go', ts: 'ts', mts: 'ts', js: 'ts', mjs: 'ts', svelte: 'ts', html: 'ts', py: 'ts', java: 'ts', sh: 'sh', ps1: 'sh' };
const isTest = (path) => /\.test\.ts$|_test\.go$|(^|\/)tests?\/|\/test-setup\/|[-.]fixtures?\./.test(path);

function readSources() {
  const listed = execFileSync('git', ['ls-files', '-co', '--exclude-standard', '--', 'src', 'tools', 'sdk', 'scripts'],
    { cwd: ROOT, encoding: 'utf8', maxBuffer: 1 << 26 }).split('\n');
  const files = [];
  for (const path of new Set(listed)) {
    const language = LANGUAGES[path.split('.').pop()];
    if (!language || isTest(path) || path.startsWith('tools/lint/') || !existsSync(join(ROOT, path))) continue;
    const text = readFileSync(join(ROOT, path), 'utf8');
    files.push({ path, language, text: language === 'sh' ? text : withoutComments(text, language) });
  }
  for (const path of LISTS) {
    if (!files.some((f) => f.path === path)) stop(`${path} is gone. Correct LISTS in tools/lint/check-unused.mjs.`);
  }
  return files.filter((f) => !LISTS.includes(f.path));
}

const lineAt = (file, index) => file.text.slice(0, index).split('\n').length;

// --- names -----------------------------------------------------------------------------------

/** The string constants of the C# files: `resolve(expression, file, index)` gives the text of one, or undefined. */
function constantsOf(files) {
  const values = new Map();      // Class.Name -> expression and where it stands
  const homes = new Map();       // Class -> files that declare it (partial classes)
  const classAt = (file, index) => {
    let name = '';
    for (const c of file.classes) { if (c.index > index) break; name = c.name; }
    return name;
  };
  for (const file of files) {
    file.classes = [...file.text.matchAll(/\b(?:class|struct|record|interface)\s+([A-Z]\w*)/g)].map((m) => ({ index: m.index, name: m[1] }));
    file.aliases = new Map([...file.text.matchAll(/^using (\w+) = ([\w.:]+);/gm)].map((m) => [m[1], m[2].split('.').pop()]));
    file.constants = new Map();
    for (const c of file.classes) homes.set(c.name, (homes.get(c.name) ?? new Set()).add(file));
    for (const m of file.text.matchAll(/\b(?:const|static readonly) string\s+(\w+)\s*=\s*([^;]+);/g)) {
      const constant = { expression: m[2].trim(), file, index: m.index };
      file.constants.set(m[1], constant);
      values.set(`${classAt(file, m.index)}.${m[1]}`, constant);
    }
  }
  function resolveText(expression, file, index, depth = 0) {
    if (depth > 6) return undefined;
    const parts = expression.split(/\s*\+\s*/);
    if (parts.length > 1) {
      const texts = parts.map((p) => resolveText(p, file, index, depth + 1));
      return texts.includes(undefined) ? undefined : texts.join('');
    }
    const literal = /^"([^"\\]*)"$/.exec(expression);
    if (literal) return literal[1];
    if (!/^[\w.:]+$/.test(expression)) return undefined;
    const path = expression.split(/\.|::/);
    const name = path.pop();
    const owner = path.length ? file.aliases.get(path.at(-1)) ?? path.at(-1) : classAt(file, index);
    const found = values.get(`${owner}.${name}`)
      ?? (path.length ? undefined : file.constants.get(name))
      ?? [...(homes.get(owner) ?? [])].map((f) => f.constants.get(name)).find(Boolean);
    return found && resolveText(found.expression, found.file, found.index, depth + 1);
  }
  const names = new Set([...values.keys()].map((k) => k.split('.')[1]));
  return { resolve: resolveText, names, homes };
}

const NAME = { ':': /^[a-z][\w-]*(?::[A-Za-z][\w-]*)+(?<!-)$/, '.': /^[a-z][\w-]*(?:\.[A-Za-z][\w-]*)+(?<!-)$/ };

const ASKS = /^(?:try)?request$|^send$|^ask$|^call$/i;

/** The function a value is handed to as its first argument, without its receiver. */
function calleeBefore(text, index) {
  const before = text.slice(Math.max(0, index - 300), index);
  return /(\w+)\s*(?:<[^()]*>)?\(\s*$/.exec(before)?.[1];
}

/**
 * Every place a file names something of the form `domain<separator>action`, in a string or by a constant, and the
 * beginnings and ends of the names it builds (`service:${action}`, "desktop:" + op, `${kind}:list`).
 */
function mentionsOf(file, separator, constants) {
  const mentions = [];
  const starts = [];
  const ends = [...file.text.matchAll(/`\$\{[^{}`]*\}([:.][\w:.-]+)`/g)].map((m) => m[1]).filter((e) => e[0] === separator);
  const add = (name, index, end) => {
    if (NAME[separator].test(name)) mentions.push({ name, file, index, end, callee: calleeBefore(file.text, index) });
  };
  for (const m of file.text.matchAll(/(["'`])([a-z][\w:.-]*)\1/g)) {
    if (m[2].endsWith(separator) && /^\s*\+/.test(file.text.slice(m.index + m[0].length, m.index + m[0].length + 20))) starts.push(m[2]);
    else add(m[2], m.index, m.index + m[0].length);
  }
  for (const m of file.text.matchAll(/(?:`([a-z][\w:.-]*)\$\{|\$"([a-z][\w:.-]*)\{)/g)) {
    const start = m[1] ?? m[2];
    if (start.endsWith(separator) && (file.language !== 'ts' || ASKS.test(calleeBefore(file.text, m.index) ?? ''))) starts.push(start);
  }
  if (file.language === 'cs') {
    for (const m of file.text.matchAll(/(?<![\w."])(?:[A-Z_]\w*\.)*[A-Z]\w*(?![\w(])/g)) {
      if (!constants.names.has(m[0].split('.').pop())) continue;
      if (/\b(?:const|readonly) string\s+$/.test(file.text.slice(Math.max(0, m.index - 40), m.index))) continue;
      add(constants.resolve(m[0], file, m.index) ?? '', m.index, m.index + m[0].length);
    }
  }
  // The definition of a class's constant is not a use of it. One inside a method (const string method = …) stands beside its use.
  const isDefinition = (at) => file.language === 'cs' && /\b(?:const|static readonly) string\s+[A-Z_]\w*\s*=\s*$/.test(file.text.slice(Math.max(0, at - 120), at));
  return { mentions: mentions.filter((x) => !isDefinition(x.index)), starts, ends };
}

/** What one side of the wire names. `has` also answers for the names it builds. */
function sideOf(files, separator, constants) {
  const mentions = [];
  const built = [];      // what each file builds, and the texts it can build it of
  const textsOf = (file) => [...file.text.matchAll(/["'`]([A-Za-z][\w:.-]*)["'`]/g)].map((m) => m[1]);
  for (const file of files) {
    const { mentions: found, starts, ends } = mentionsOf(file, separator, constants);
    mentions.push(...found);
    if (!starts.length && !ends.length) continue;
    // foreach (var op in ConsoleOps.All): the texts of the class that lists them.
    const listed = [...file.text.matchAll(/\b([A-Z]\w*)\.All\b/g)].flatMap((m) => [...(constants.homes.get(m[1]) ?? [])]);
    built.push({ starts, ends, words: new Set([file, ...listed].flatMap(textsOf)) });
  }
  return {
    mentions,
    builds: (name) => built.some(({ starts, ends, words }) => starts.some((s) => name.startsWith(s) && words.has(name.slice(s.length)))
      || ends.some((e) => name.endsWith(e) && words.has(name.slice(0, -e.length))))
  };
}

// --- rule 1: exports -------------------------------------------------------------------------

function unusedExports() {
  const knip = join(ROOT, FRONTEND, 'node_modules/knip/bin/knip.js');
  if (!existsSync(knip)) stop(`knip is not installed. Run: pnpm --dir ${FRONTEND} install --frozen-lockfile`);
  const run = spawnSync(process.execPath, [knip, '--include', 'exports,types', '--reporter', 'json', '--no-exit-code'],
    { cwd: join(ROOT, FRONTEND), encoding: 'utf8', maxBuffer: 1 << 26 });
  let issues;
  try { ({ issues } = JSON.parse(run.stdout)); } catch { stop(`knip gave no result (exit ${run.status}):\n${run.stderr || run.stdout}`); }
  // The browser tests import fixtures from here, and knip does not look outside the frontend.
  const importers = spawnSync('git', ['grep', '-l', 'BeagleTerm\\.Frontend/', '--', '*.ts', '*.js', '*.mjs', `:!${FRONTEND}`], { cwd: ROOT, encoding: 'utf8' });
  const outside = importers.stdout.split('\n').filter(Boolean).map((path) => readFileSync(join(ROOT, path), 'utf8')).join('\n');
  const findings = [];
  for (const issue of issues) {
    const path = issue.file.replaceAll('\\', '/');
    const file = `${FRONTEND}/${path}`;
    for (const x of [...issue.exports, ...issue.types]) {
      if (!new RegExp(`\\b${x.name}\\b`).test(outside)) findings.push({ rule: 'export', name: `${path}::${x.name}`, at: `${file}:${x.line}` });
    }
  }
  return findings;
}

/** The components whose file name stands in no import, tests included. */
function unusedComponents() {
  const paths = execFileSync('git', ['ls-files', '-co', '--exclude-standard', '--', `${FRONTEND}/src`], { cwd: ROOT, encoding: 'utf8', maxBuffer: 1 << 26 })
    .split('\n').filter((p) => /\.(?:svelte|ts)$/.test(p) && existsSync(join(ROOT, p)));
  const imported = new Set();
  for (const path of paths) {
    for (const m of withoutComments(readFileSync(join(ROOT, path), 'utf8'), 'ts').matchAll(/(?:\bfrom|\bimport\s*\(?)\s*['"]([^'"]+\.svelte)['"]/g)) {
      imported.add(m[1].split('/').pop());
    }
  }
  return paths.filter((p) => p.endsWith('.svelte') && !imported.has(p.split('/').pop()))
    .map((p) => ({ rule: 'component', name: p.slice(FRONTEND.length + 1), at: p }));
}

// --- rule 2: messages ------------------------------------------------------------------------

const at = (mention) => `${mention.file.path}:${lineAt(mention.file, mention.index)}`;

/** One finding for each name, at the first place it stands. */
function findingsOf(rule, mentions, isUsed) {
  const seen = new Map();
  for (const m of mentions) if (!seen.has(m.name) && !isUsed(m.name)) seen.set(m.name, { rule, name: m.name, at: at(m) });
  return [...seen.values()];
}

/** The local functions of a file that hand their first parameter to `register`. */
function registrarsOf(text, register) {
  const names = new Set([register]);
  for (const m of text.matchAll(/\b(\w+)\(string (\w+),/g)) {
    if (new RegExp(`\\b${register}\\(\\s*${m[2]}\\b`).test(text.slice(m.index, m.index + 500))) names.add(m[1]);
  }
  return names;
}

function isRegistration(mention, register) {
  const { file, index, end } = mention;
  file.registrars ??= registrarsOf(file.text, register);
  if (file.registrars.has(mention.callee)) return true;
  // The key of a table whose keys are registered in a loop: ["git:status"] = …
  return new RegExp(`\\b${register}\\([a-z]\\w*,`).test(file.text)
    && /\[\s*$/.test(file.text.slice(Math.max(0, index - 20), index)) && /^\s*\]\s*=/.test(file.text.slice(end, end + 20));
}

const LISTENERS = new Set(['on', 'hear', 'listen', 'subscribe']);

/** Whether the page only listens for the name here. */
function isHeard({ file, index, callee }) {
  if (LISTENERS.has(callee)) return true;
  const before = file.text.slice(Math.max(0, index - 400), index);
  return /(?:\bcase|[=!]==)\s*$/.test(before) || /\b(?:result|error|progress)Types\s*:\s*\[[^\]]*$/.test(before);
}

const SENDS = /^_?send(?:Async)?$|^Emit$|^_?notify$|^Broadcast$/i;

function windowMessages(files, constants) {
  // shots/ plays the backend for the pictures it takes.
  const page = sideOf(files.filter((f) => f.path.startsWith(`${FRONTEND}/`) && !f.path.startsWith(`${FRONTEND}/shots/`)), ':', constants);
  const host = sideOf(files.filter((f) => f.language === 'cs' && /^src\/BeagleTerm(\.Web|\.Core|\.Services)?\//.test(f.path)), ':', constants);
  // bctl hands the window messages for the page over the control socket.
  const cli = new Set(sideOf(files.filter((f) => f.path.startsWith('tools/bctl/')), ':', constants).mentions.map((m) => m.name));
  const registered = host.mentions.filter((m) => isRegistration(m, 'register'));
  const others = host.mentions.filter((m) => !isRegistration(m, 'register'));
  const heard = page.mentions.filter(isHeard);
  const said = page.mentions.filter((m) => !isHeard(m));
  const pushed = others.filter((m) => SENDS.test(m.callee ?? ''));
  const namesOf = (mentions) => new Set(mentions.map((m) => m.name));
  const [registeredNames, heardNames, saidNames, otherNames] = [registered, heard, said, others].map(namesOf);
  const domains = new Set([...registeredNames].map((n) => n.split(':')[0]));
  // `x:y:result` and `x:y:error` are the answer to `x:y`.
  const isAnswer = (name) => /:(?:result|error)$/.test(name) && registeredNames.has(name.replace(/:\w+$/, ''));
  return [
    ...findingsOf('message-unsent', registered, (n) => saidNames.has(n) || page.builds(n)),
    ...findingsOf('message-unregistered', said.filter((m) => m.callee && domains.has(m.name.split(':')[0])),
      (n) => registeredNames.has(n) || otherNames.has(n) || host.builds(n)),
    ...findingsOf('message-unheard', pushed, (n) => heardNames.has(n) || saidNames.has(n) || page.builds(n) || isAnswer(n)),
    ...findingsOf('message-never-comes', heard.filter((m) => m.callee === 'on'), (n) => otherNames.has(n) || cli.has(n) || host.builds(n) || isAnswer(n))
  ];
}

function serverRequests(files, constants) {
  const server = sideOf(files.filter((f) => f.path.startsWith('src/BeagleTerm.SessionServer/')), '.', constants);
  const clients = sideOf(files.filter((f) => !f.path.startsWith('src/BeagleTerm.SessionServer/')), '.', constants);
  const named = new Set(clients.mentions.map((m) => m.name));
  return findingsOf('request-uncalled', server.mentions.filter((m) => isRegistration(m, 'Register')), (n) => named.has(n) || clients.builds(n));
}

// --- rule 3: settings ------------------------------------------------------------------------

/** Settings the page stores itself: a key is written where it is saved, and read where its value is taken, not where it is only loaded. */
function storedKeys(files, constants) {
  const pages = files.filter((f) => f.path.startsWith(`${FRONTEND}/`));
  const texts = new Map();      // constant -> its key, by file and for the files that import it
  const constant = /\bconst (\w+)(?:\s*:\s*string)?\s*=\s*(['"])([^'"\n]+)\2/g;
  for (const f of pages) for (const m of f.text.matchAll(constant)) texts.set(`${f.path} ${m[1]}`, m[3]).set(m[1], m[3]);
  const keys = new Map();
  const note = (use, file, index, expression, known) => {
    const key = /^['"]/.test(expression) ? expression.slice(1, -1) : texts.get(`${file.path} ${expression}`) ?? texts.get(expression);
    if (!key || (known && !keys.has(key))) return;
    if (!keys.has(key)) keys.set(key, { at: `${file.path}:${lineAt(file, index)}` });
    keys.get(key)[use] = true;
  };
  const K = String.raw`(['"][^'"\n]+['"]|[A-Z][A-Z0-9_]*)`;
  const compared = [];
  for (const file of pages.filter((f) => /ui:pref|loadUiPrefs|(?:local|session)Storage/.test(f.text))) {
    // A local function that saves the key it is handed: function persist(key: string, value: string) { … }
    const savers = new Set();
    for (const m of file.text.matchAll(/'ui:pref:set',\s*\{\s*key\b(?!:)/g)) {
      const heads = [...file.text.slice(0, m.index).matchAll(/(\w+)\s*(?:=\s*)?\(key: string/g)];
      if (heads.length) savers.add(heads.at(-1)[1]);
    }
    const uses = {
      written: [String.raw`'ui:pref:set',\s*\{\s*key:\s*${K}`, String.raw`Storage\??\.setItem\(\s*${K}`, ...[...savers].map((s) => String.raw`\b${s}\(\s*${K}\s*,`)],
      read: [
        String.raw`'ui:pref:get',\s*\{\s*key:\s*${K}`, String.raw`Storage\??\.getItem\(\s*${K}`,
        String.raw`loadUiPrefs\(\s*\[\s*${K}\s*\]`
      ],
      loaded: [String.raw`(?<=\[[^\[\];(){}]*)\b([A-Z][A-Z0-9_]*(?:KEY|PREF)[A-Z0-9_]*)\b(?=[^\[\];(){}]*\])`]
    };
    for (const [use, patterns] of Object.entries(uses)) {
      for (const p of patterns) for (const m of file.text.matchAll(new RegExp(p, 'g'))) note(use, file, m.index, m[1]);
    }
    for (const m of file.text.matchAll(/(?:\bcase\s+|===\s*|\.get\(\s*)([A-Z][A-Z0-9_]*)\b/g)) compared.push([file, m.index, m[1]]);
  }
  // A value that arrives is told apart by its key. That is a reading of a key known from above, and says nothing of other constants.
  for (const [file, index, name] of compared) note('read', file, index, name, true);
  // The window backend reads and writes some of them in its own store.
  for (const file of files.filter((f) => /^src\/BeagleTerm(\.Core|\.Services)?\/.*\.cs$/.test(f.path))) {
    for (const m of file.text.matchAll(/"([^"\n]+)"|(?<![\w."])(?:[A-Z_]\w*\.)*[A-Z]\w*(?![\w(])/g)) {
      if (!m[1] && !constants.names.has(m[0].split('.').pop())) continue;
      const before = file.text.slice(Math.max(0, m.index - 80), m.index);
      if (/\bstring\s+(?:\w+\s*=\s*)?$/.test(before)) continue;
      const key = keys.get(m[1] ?? constants.resolve(m[0], file, m.index));
      if (key) key[/SetUiPreference\(\s*$/.test(before) ? 'written' : 'read'] = true;
    }
  }
  return [...keys].flatMap(([name, k]) => [
    ...(k.read ? [] : [{ rule: 'setting-unread', name, at: k.at }]),
    ...(k.written ? [] : [{ rule: 'setting-unwritten', name, at: k.at }])
  ]);
}

/** Contributed preferences (the Settings page writes them) whose value no code takes. */
function contributedPreferences(files) {
  const pages = files.filter((f) => f.path.startsWith(`${FRONTEND}/`));
  const code = pages.map((f) => f.text.replace(/\bimport\s[^;'"]*from\s*['"][^'"]+['"]/g, '')).join('\n');
  return pages.flatMap((file) => [...file.text.matchAll(/\bconst (\w+) = contributePreference\(/g)]
    .filter((m) => !new RegExp(String.raw`(?<!const )\b${m[1]}\b(?!\.(?:set|reset|modified|id)\b)`).test(code))
    .map((m) => ({ rule: 'setting-unread', name: m[1], at: `${file.path}:${lineAt(file, m.index)}` })));
}

/** What server.kdl sets on ServerSettings and the session server never asks for. */
function serverSettings(files) {
  const server = files.filter((f) => f.path.startsWith('src/BeagleTerm.SessionServer/') && f.language === 'cs');
  const code = server.map((f) => f.text).join('\n');
  const seen = new Set();
  return server.filter((f) => /\bpartial record ServerSettings\b/.test(f.text)).flatMap((file) =>
    [...file.text.matchAll(/\bs(?:\.\w+)? with \{ (\w+) =/g)]
      .filter((m) => !seen.has(m[1]) && seen.add(m[1]) && !new RegExp(String.raw`\.${m[1]}\b(?! with\b)`).test(code))
      .map((m) => ({ rule: 'setting-unread', name: `ServerSettings.${m[1]}`, at: `${file.path}:${lineAt(file, m.index)}` })));
}

// --- the report ------------------------------------------------------------------------------

const ADVICE = {
  export: 'No other file uses this export, nor its own file. Delete it, or use it.',
  component: 'No file imports this component. Delete it, or use it.',
  'message-unsent': 'The backend registers this window message and nothing sends it. Delete the handler, or send it.',
  'message-unregistered': 'The page sends this window message and the backend registers no handler. Register one, or delete the sender.',
  'message-unheard': 'The backend sends this window message and the page never listens for it. Delete it, or listen for it.',
  'message-never-comes': 'The page listens for this window message and the backend never sends it. Delete the listener, or send it.',
  'request-uncalled': 'No client names this session server request. Delete the handler, or call it.',
  'setting-unread': 'This setting is stored and its value is never used. Use it, or delete it.',
  'setting-unwritten': 'This setting is read and nothing stores it. Store it, or delete the reader.'
};

const files = readSources();
const constants = constantsOf(files.filter((f) => f.language === 'cs'));
const findings = [
  ...unusedExports(),
  ...unusedComponents(),
  ...windowMessages(files, constants),
  ...serverRequests(files, constants),
  ...storedKeys(files, constants),
  ...contributedPreferences(files),
  ...serverSettings(files)
];
const keyOf = (f) => `${f.rule} ${f.name}`;

if (process.argv[2] === '--keys') {
  console.log([...new Set(findings.map(keyOf))].sort().join('\n'));
  process.exit(0);
}

const listText = readFileSync(join(ROOT, LIST), 'utf8');
const entries = listText.split(/\r?\n/).filter((l) => l.trim() && !l.startsWith('#')).map((l) => {
  const [key, ...reason] = l.split('  #');
  return { key: key.trim(), reason: reason.join('  #').trim() };
});
const allowed = new Set(entries.map((e) => e.key));
const live = new Set(findings.map(keyOf));
const problems = [];

for (const [rule, advice] of Object.entries(ADVICE)) {
  const found = findings.filter((f) => f.rule === rule && !allowed.has(keyOf(f)));
  if (found.length) problems.push([advice, ...found.map((f) => `  ${f.at}: ${f.name.split('::').pop()}`)].join('\n'));
}
const stale = entries.filter((e) => !live.has(e.key));
if (stale.length) {
  problems.push([`These entries match nothing any more. Delete them from ${LIST} and lower its max-entries:`, ...stale.map((e) => `  ${e.key}`)].join('\n'));
}
const bare = entries.filter((e) => !e.reason);
if (bare.length) problems.push([`These entries of ${LIST} give no reason ("  # why"):`, ...bare.map((e) => `  ${e.key}`)].join('\n'));
if (allowed.size < entries.length) problems.push(`${LIST} names something twice.`);
const max = [...listText.matchAll(/^# max-entries: (\d+)\s*$/gm)];
if (max.length !== 1) problems.push(`${LIST} needs exactly one '# max-entries: N' line.`);
else if (entries.length > +max[0][1]) problems.push(`${LIST} holds ${entries.length} entries and may hold ${max[0][1]}. It only shrinks: remove the unused code instead.`);
else if (entries.length < +max[0][1]) problems.push(`${LIST} shrank to ${entries.length} entries. Lower its max-entries line from ${max[0][1]} to ${entries.length}.`);

if (problems.length) {
  console.error(`ERROR: code nobody uses, or a wrong exception list.\n\n${problems.join('\n\n')}`);
  console.error(`\nA name something outside this repository or an older window still uses goes in ${LIST} with that reason; a reviewer decides.`);
  process.exit(1);
}
console.log(`OK: no new unused exports, messages, requests or settings (${entries.length} known, in ${LIST}).`);
