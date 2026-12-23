import { describe, it, expect } from 'vitest';
import {
  DEFAULT_SHELL_TITLE, DEFAULT_TERMINAL_TITLE, MAX_TILE_TITLE_CHARS, agentTitleFacts, formatTileTitle,
  namedWithAgent, normalizeTileTitleTemplate,
  programFirst, programOf, tileTitleLabel, tileTitleSegments, type TileTitleFacts
} from './tile-title';
import type { PlaceView } from '$lib/stores/process-identity';

const place = (over: Partial<PlaceView> = {}): PlaceView => ({
  cwd: '/home/dev/work/core/beagle-term/src', project: 'beagle-term', branch: 'main', source: 'foreground',
  startedIn: null, remoteHost: null, home: '/home/dev', platform: 'Unix', ...over
});
const facts = (over: Partial<TileTitleFacts> = {}): TileTitleFacts => ({
  name: 'Claude Code',
  project: 'beagle-term',
  branch: 'fix/inbox-reconnect',
  host: { text: 'devbox', chip: false, title: 'devbox' },
  place: place(),
  process: 'claude',
  state: { orb: 'needs', word: 'needs you', label: 'needs you', tone: 'needs' },
  ...over
});
const keys = (t: ReturnType<typeof formatTileTitle>) => t.pieces.map((p) => (p.key === 'literal' ? `"${p.text}"` : p.key));

describe('formatTileTitle — the default templates', () => {
  it('a terminal: project (primary), branch, machine', () => {
    const t = formatTileTitle(DEFAULT_TERMINAL_TITLE, facts());
    expect(t.text).toBe('beagle-term fix/inbox-reconnect devbox');
    expect(keys(t)).toEqual(['project', '" "', 'branch', '" "', 'host']);
    expect(t.pieces.filter((p) => p.primary).map((p) => p.key)).toEqual(['project']);
    expect(t.placeKey).toBe('project');
  });

  // The UX review's two blocks both headed "web-client": one project and branch, two agents.
  it('two agents in one project have different headings, project first', () => {
    const heading = (agent: string, name: string) =>
      formatTileTitle(DEFAULT_TERMINAL_TITLE, facts({ ...agentTitleFacts(agent, { name, nameSource: 'title' }), project: 'web-client', branch: 'main' })).text;
    expect(heading('claude', 'Fix the login flow')).toBe('web-client Fix the login flow Claude Code main devbox');
    expect(heading('codex', 'Add a dark theme')).toBe('web-client Add a dark theme Codex main devbox');
  });

  it('an agent with no title of its own is still named; a plain command adds nothing', () => {
    const untitled = agentTitleFacts('claude', { name: 'Claude Code · web-client', nameSource: 'agent' });
    expect(formatTileTitle(DEFAULT_TERMINAL_TITLE, facts(untitled)).text).toBe('beagle-term Claude Code fix/inbox-reconnect devbox');
    expect(agentTitleFacts(undefined, { name: 'htop', nameSource: 'command' })).toEqual({ title: null, agent: null });
  });

  it('a long title is cut at the end, whole in its tooltip', () => {
    const title = 'Rewrite the retry loop so a cancelled connect never leaves its lock behind';
    const p = formatTileTitle('{title}', facts({ title })).pieces[0];
    expect(p.text.length).toBeLessThanOrEqual(40);
    expect(p.text.endsWith('…')).toBe(true);
    expect(p.title).toBe(title);
  });

  it('the program and its agent are one fact, said once', () => {
    expect(formatTileTitle(programFirst(DEFAULT_TERMINAL_TITLE), facts({ agent: 'Claude Code' })).text)
      .toBe('claude · beagle-term fix/inbox-reconnect devbox');
  });

  it('a console pane: its name (primary) and its machine, no place', () => {
    const t = formatTileTitle(DEFAULT_SHELL_TITLE, facts({ name: 'pwsh', place: null, project: null, branch: null }));
    expect(t.text).toBe('pwsh devbox');
    expect(t.pieces.find((p) => p.primary)?.key).toBe('name');
    expect(t.placeKey).toBeNull();
  });
});

describe('formatTileTitle — every placeholder', () => {
  it('renders each from its fact', () => {
    const t = formatTileTitle('{project}|{branch}|{host}|{cwd}|{dir}|{name}|{process}|{state}', facts());
    expect(t.pieces.filter((p) => p.key !== 'literal').map((p) => [p.key, p.text])).toEqual([
      ['project', 'beagle-term'],
      ['branch', 'fix/inbox-reconnect'],
      ['host', 'devbox'],
      ['cwd', '~/work/core/beagle-term/src'],
      ['dir', 'src'],
      ['name', 'Claude Code'],
      ['process', 'claude'],
      ['state', 'needs you']
    ]);
    expect(t.pieces.find((p) => p.key === 'state')?.tone).toBe('needs');
    expect(t.placeKey).toBe('cwd');
  });

  it('a host chip off the home machine carries chip and its tooltip', () => {
    const t = formatTileTitle('{host}', facts({ host: { text: 'stage3', chip: true, title: 'stage3 (build box)' } }));
    expect(t.pieces[0]).toMatchObject({ key: 'host', text: 'stage3', chip: true, title: 'stage3 (build box)' });
  });

  it('a long branch is middle-elided, the whole one its tooltip', () => {
    const branch = 'feature/a-really-long-branch-name-that-goes-on';
    const p = formatTileTitle('{branch}', facts({ branch })).pieces[0];
    expect(p.text.length).toBeLessThanOrEqual(24);
    expect(p.title).toBe(branch);
  });

  it('`{state}` is empty when the orb says it (no word)', () => {
    const t = formatTileTitle('{name} {state}', facts({ state: { orb: 'working', word: null, label: 'working', tone: null } }));
    expect(t.text).toBe('Claude Code');
  });

  it('`{cwd}` behind ssh with no report says `location unknown`, faint; with nothing known it is empty', () => {
    expect(formatTileTitle('{cwd}', facts({ place: place({ cwd: null, source: 'unknown' }) })).pieces[0])
      .toMatchObject({ text: 'location unknown', faint: true });
    expect(formatTileTitle('{cwd} {name}', facts({ place: place({ cwd: null, source: null }) })).text).toBe('Claude Code');
  });
});

describe('formatTileTitle — empty pieces collapse with their separators', () => {
  it('no dangling separator when a middle piece is empty', () => {
    const t = formatTileTitle('{project} · {branch} · {host}', facts({ branch: null }));
    expect(t.text).toBe('beagle-term · devbox');
    expect(keys(t)).toEqual(['project', '" · "', 'host']);
  });

  it('the separator written before the next shown piece is the one kept', () => {
    expect(formatTileTitle('{project} on {branch} @ {host}', facts({ branch: null })).text).toBe('beagle-term @ devbox');
  });

  it('no leading or trailing separator when the first or last piece is empty', () => {
    expect(formatTileTitle('{branch} / {project}', facts({ branch: '' })).text).toBe('beagle-term');
    expect(formatTileTitle('{project} / {branch}', facts({ branch: '' })).text).toBe('beagle-term');
  });

  it('a prefix and a suffix stay while anything shows', () => {
    expect(formatTileTitle('[{project}]', facts()).text).toBe('[beagle-term]');
  });

  it('nothing to show at all: the name alone, primary', () => {
    const t = formatTileTitle('{branch} · {host}', facts({ branch: null, host: null }));
    expect(t.text).toBe('Claude Code');
    expect(t.pieces).toEqual([{ key: 'name', text: 'Claude Code', primary: true }]);
  });

  it('a template of only literal text is the name', () => {
    expect(formatTileTitle('just words', facts()).text).toBe('Claude Code');
  });
});

describe('formatTileTitle — unknown placeholders, the primary marker, the no-repository fallback', () => {
  it('an unknown placeholder is kept literally, so a typo shows', () => {
    const t = formatTileTitle('{project} {porject}', facts());
    expect(t.text).toBe('beagle-term {porject}');
    expect(t.pieces.at(-1)).toEqual({ key: 'literal', text: ' {porject}' });
  });

  it('`*` marks the primary piece', () => {
    const t = formatTileTitle('{project} {*branch} {host}', facts());
    expect(t.pieces.filter((p) => p.primary).map((p) => p.key)).toEqual(['branch']);
  });

  it('a marked piece that is empty: the first shown piece is primary', () => {
    const t = formatTileTitle('{project} {*branch}', facts({ branch: null }));
    expect(t.pieces.find((p) => p.primary)?.key).toBe('project');
  });

  it('not in a repository, `{project}` is the folder (marked as such) and a `{dir}` beside it is not repeated', () => {
    const t = formatTileTitle('{project} {dir} {host}', facts({ project: null, branch: null, place: place({ cwd: '/work/scratch', project: null }) }));
    expect(t.text).toBe('scratch devbox');
    expect(t.pieces[0]).toMatchObject({ key: 'project', text: 'scratch', fallback: true });
  });

  it('no place and no project: `{project}` is empty', () => {
    expect(formatTileTitle('{project} {host}', facts({ project: null, place: null })).text).toBe('devbox');
  });

  it('a name that repeats the project is said once', () => {
    expect(formatTileTitle('{project} {name}', facts({ name: 'beagle-term' })).text).toBe('beagle-term');
  });
});

describe('tileTitleLabel — the accessible name reads the whole title', () => {
  it('title, then state, then the name and directory the title left out', () => {
    const t = formatTileTitle(DEFAULT_TERMINAL_TITLE, facts());
    expect(tileTitleLabel(t, { name: 'Claude Code', state: 'needs you', cwd: '/home/dev/work/core/beagle-term/src' }))
      .toBe('beagle-term fix/inbox-reconnect devbox, needs you, Claude Code, /home/dev/work/core/beagle-term/src');
  });

  it('does not repeat what the title already says', () => {
    const t = formatTileTitle('{name} {cwd} {state}', facts());
    expect(tileTitleLabel(t, { name: 'Claude Code', state: 'needs you', cwd: '/home/dev/work/core/beagle-term/src' }))
      .toBe('Claude Code ~/work/core/beagle-term/src needs you');
  });
});

describe('namedWithAgent — one terminal in a list', () => {
  it('says what it is on and which agent, else the name the daemon gave', () => {
    expect(namedWithAgent('claude', { name: 'Fix the login flow', nameSource: 'title' })).toBe('Fix the login flow · Claude Code');
    expect(namedWithAgent('claude', { name: 'Claude Code · web-client', nameSource: 'agent' })).toBe('Claude Code · web-client');
    expect(namedWithAgent('claude', { name: 'Claude Code', nameSource: 'title' })).toBe('Claude Code');
    expect(namedWithAgent(undefined, { name: 'htop', nameSource: 'command' })).toBe('htop');
  });
});

describe('templates as stored', () => {
  it('empty means the default; a long one is bounded', () => {
    expect(normalizeTileTitleTemplate('', DEFAULT_TERMINAL_TITLE)).toBe(DEFAULT_TERMINAL_TITLE);
    expect(normalizeTileTitleTemplate('   ', DEFAULT_SHELL_TITLE)).toBe(DEFAULT_SHELL_TITLE);
    expect(normalizeTileTitleTemplate(null, DEFAULT_SHELL_TITLE)).toBe(DEFAULT_SHELL_TITLE);
    expect(normalizeTileTitleTemplate('x'.repeat(500), DEFAULT_SHELL_TITLE)).toHaveLength(MAX_TILE_TITLE_CHARS);
  });

  it('programOf names the program a command line runs', () => {
    expect(programOf('/usr/local/bin/claude --resume x')).toBe('claude');
    expect(programOf('"C:\\Program Files\\PowerShell\\7\\pwsh.exe" -NoLogo')).toBe('pwsh');
    expect(programOf('C:\\tools\\pwsh.exe -NoLogo')).toBe('pwsh');
    expect(programOf('/x htop')).toBe('htop');
    expect(programOf('')).toBeNull();
  });
});

describe('tileTitleSegments — what holds its room and what drops first', () => {
  const seg = (t: ReturnType<typeof formatTileTitle>) => {
    const { lead, rest } = tileTitleSegments(t);
    const say = (s: { piece: { key: string }; before?: string; after?: string }) =>
      `${s.before ?? ''}[${s.piece.key}]${s.after ?? ''}`;
    return { lead: lead.map(say), rest: rest.map(say) };
  };

  it('the default terminal title: the project is the lead; branch and machine drop whole, each with its separator', () => {
    expect(seg(formatTileTitle(DEFAULT_TERMINAL_TITLE, facts()))).toEqual({
      lead: ['[project]'], rest: [' [branch]', ' [host]']
    });
  });

  it('a project that is only a folder (no repository) still leads, ahead of the machine', () => {
    const t = formatTileTitle(DEFAULT_TERMINAL_TITLE, facts({ project: null, branch: null }));
    expect(seg(t)).toEqual({ lead: ['[project]'], rest: [' [host]'] });
    expect(t.pieces.find((p) => p.key === 'project')?.text).toBe('src');
  });

  it('a starred primary later in the template: the pieces before it give way before it does', () => {
    expect(seg(formatTileTitle('{host} · {*project} · {branch}', facts()))).toEqual({
      lead: ['[host]', ' · [project]'], rest: [' · [branch]']
    });
  });

  it('prefix and suffix stay with the first and last pieces', () => {
    expect(seg(formatTileTitle('[{project} {branch}]', facts()))).toEqual({
      lead: ['[[project]'], rest: [' [branch]]']
    });
  });

  it('every piece is accounted for exactly once, by its index', () => {
    const t = formatTileTitle(DEFAULT_TERMINAL_TITLE, facts());
    const { lead, rest } = tileTitleSegments(t);
    expect([...lead, ...rest].map((s) => s.at)).toEqual(t.pieces.flatMap((p, i) => (p.key === 'literal' ? [] : [i])));
  });
});

describe('a command beside its panels names its program first', () => {
  it('leads with the program, then the template, unless the template names it already', () => {
    expect(programFirst(DEFAULT_TERMINAL_TITLE)).toBe(`{*process} · ${DEFAULT_TERMINAL_TITLE}`);
    expect(programFirst('{name} {host}')).toBe('{name} {host}');
    expect(programFirst('{*process} {host}')).toBe('{*process} {host}');
    const t = formatTileTitle(programFirst(DEFAULT_TERMINAL_TITLE), { process: 'ai-usage', project: 'beagle' } as TileTitleFacts);
    expect(t.pieces.find((p) => p.primary)?.text).toBe('ai-usage');
  });
});

