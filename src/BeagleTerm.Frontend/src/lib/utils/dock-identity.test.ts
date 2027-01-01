import { describe, it, expect } from 'vitest';
import { agentFace, chosenName, cleanTitle, dockIdentity, givenName, isKnownAgent, KNOWN_AGENTS, programOf, type DockIdentityInput } from './dock-identity';
import type { RepoIdentity } from '$lib/types/terminal';

const repo = (root: string, branch?: string, extra: Partial<RepoIdentity> = {}): RepoIdentity =>
  ({ state: 'repo', root, mainRoot: root, ...(branch ? { branch } : {}), ...extra });

const pty = (over: Partial<DockIdentityInput> = {}): DockIdentityInput => ({
  type: 'pty', command: 'pwsh', displayName: 'pwsh', ...over
});

describe('the mark and colour say which agent runs', () => {
  it('names a terminal by the agent the daemon found in it, not by its spawn command', () => {
    const id = dockIdentity(pty({ command: 'pwsh -NoLogo', daemonAgent: 'claude' }));
    expect(id.agent).toBe('claude');
    expect(id.who).toBe('Claude Code');
    expect(id.mark).toBe('Cl');
    expect(id.color).toBe('#d97757');
  });

  it('takes a name that other programs have too for the agent only on the word of the daemon', () => {
    expect(['pi', 'atomic'].map(isKnownAgent)).toEqual([false, false]);
    expect(dockIdentity(pty({ command: 'pi 1000', daemonAgent: undefined })).who).not.toBe('Pi');
    expect(dockIdentity(pty({ command: 'pi', daemonAgent: 'pi' })).who).toBe('Pi');
  });

  it('gives every known agent its own mark and colour', () => {
    const names = [...KNOWN_AGENTS];
    const faces = names.map(agentFace);
    expect(new Set(faces.map((f) => f.mark)).size).toBe(names.length);
    expect(new Set(faces.map((f) => f.color)).size).toBe(names.length);
  });

  it('makes a face for an agent it has never heard of, stable per name', () => {
    const a = agentFace('frobnicator');
    expect(a.mark).toBe('Fr');
    expect(a.label).toBe('frobnicator');
    expect(a.color).toMatch(/^hsl\(\d+ 55% 50%\)$/);
    expect(agentFace('frobnicator').color).toBe(a.color);
    expect(agentFace('zork').color).not.toBe(a.color);
  });

  it('is case-insensitive about the daemon\'s word', () => {
    expect(dockIdentity(pty({ daemonAgent: 'Codex' })).agent).toBe('codex');
  });

  it('names an ACP chat by the agent its command really starts', () => {
    const chat = (chatCommand: string, chatCommandIsLabel = false) =>
      dockIdentity({ type: 'agent', agentKind: 'acp', command: 'acp', displayName: 'ACP', chatCommand, chatCommandIsLabel }).who;
    expect(chat('agy --yolo')).toBe('Antigravity');
    expect(chat('/usr/local/bin/codex-acp')).toBe('Codex');
    expect(chat('cursor')).toBe('Cursor Agent');
    expect(chat('frobnicator --serve')).toBe('frobnicator');
    // A label may be the prompt the chat was named from: its first word is no agent.
    expect(chat('fix the build', true)).toBe('ACP agent');
    expect(chat('codex', true)).toBe('Codex');
  });

  it('names an agent chat by its provider', () => {
    expect(dockIdentity({ type: 'agent', agentKind: 'copilot', command: 'copilot', displayName: 'Copilot' }).mark).toBe('Co');
    expect(dockIdentity({ type: 'agent', agentKind: 'claude', command: 'claude', displayName: 'Claude' }).agent).toBe('claude');
    expect(dockIdentity({ type: 'agent', agentKind: 'acp', command: 'acp', displayName: 'ACP' }).who).toBe('ACP agent');
  });

  it('draws a plain program neutral, with its own monogram', () => {
    const htop = dockIdentity(pty({ command: '/usr/bin/htop -d 5', displayName: 'htop' }));
    expect(htop.agent).toBeNull();
    expect(htop.color).toBeNull();
    expect(htop.mark).toBe('Ht');
    expect(htop.who).toBe('htop');
    const ps = dockIdentity({ type: 'powershell', command: '', displayName: 'Local' });
    expect(ps.mark).toBe('PS');
    expect(ps.who).toBe('PowerShell');
  });
});

describe('the lead says what it is working on', () => {
  it('leads with the project and its branch, and keeps the title as the task', () => {
    const id = dockIdentity(pty({
      daemonAgent: 'claude',
      repo: repo('/home/u/src/beagle-term', 'feat/dock'),
      cwd: '/home/u/src/beagle-term/src',
      title: '✳ Fix the dock hover'
    }));
    expect(id).toMatchObject({ lead: 'beagle-term', leadKind: 'project', branch: 'feat/dock', task: 'Fix the dock hover' });
  });

  it('names the project by its origin, so two worktrees of one repository read as one project', () => {
    const id = dockIdentity(pty({ repo: repo('/w/tmp-wt-3', 'main', { originUrl: 'github.com/acme/widgets', mainRoot: '/w/widgets' }) }));
    expect(id.lead).toBe('widgets');
  });

  it('tells two cards of the same agent apart by project', () => {
    const a = dockIdentity(pty({ daemonAgent: 'claude', repo: repo('/src/alpha', 'main') }));
    const b = dockIdentity(pty({ daemonAgent: 'claude', repo: repo('/src/beta', 'main') }));
    expect(a.mark).toBe(b.mark);
    expect(a.lead).not.toBe(b.lead);
  });

  it('says detached for a HEAD on no branch', () => {
    expect(dockIdentity(pty({ repo: repo('/src/a', undefined, { detached: true }) })).branch).toBe('detached');
  });

  it('falls back to the program\'s title, then the folder, then the name', () => {
    expect(dockIdentity(pty({ title: 'Refactor parser', cwd: '/work/x' }))).toMatchObject({ lead: 'Refactor parser', leadKind: 'task' });
    expect(dockIdentity(pty({ cwd: 'C:\\Users\\me\\scratch\\' }))).toMatchObject({ lead: 'scratch', leadKind: 'folder' });
    expect(dockIdentity(pty({ displayName: 'build box' }))).toMatchObject({ lead: 'build box', leadKind: 'name' });
    // A repository that is not one is not a project.
    expect(dockIdentity(pty({ repo: { state: 'none' }, cwd: '/work/y' })).leadKind).toBe('folder');
  });
});

describe('title and program helpers', () => {
  it('drops decoration and titles that only repeat the program or a path', () => {
    expect(cleanTitle('⠋ Running tests', 'claude')).toBe('Running tests');
    expect(cleanTitle('claude', 'claude')).toBeNull();
    expect(cleanTitle('Administrator: claude-task', 'claude')).toBe('claude-task');
    expect(cleanTitle('Administrator:  C:\\WINDOWS\\system32\\cmd.exe', 'claude')).toBeNull();
    expect(cleanTitle('C:\\tools\\claude.exe', 'claude')).toBeNull();
    expect(cleanTitle('/usr/bin/htop', 'htop')).toBeNull();
    expect(cleanTitle('   ', 'x')).toBeNull();
    expect(cleanTitle(undefined, 'x')).toBeNull();
  });

  it('reads the program a command line runs', () => {
    expect(programOf('C:\\Program Files\\Tools\\Codex.exe --yolo')).toBe('codex');
    expect(programOf('"C:\\a b\\claude.cmd" -p hi')).toBe('claude');
    expect(programOf('/usr/local/bin/gemini')).toBe('gemini');
    expect(programOf('')).toBe('');
  });
});

describe('a name the user gave leads; the bare program name never does', () => {
  it('a rename outranks the program\'s title, the project and the folder, and keeps them as details', () => {
    const id = dockIdentity(pty({
      command: 'claude', displayName: 'label fix', daemonAgent: 'claude', givenName: 'label fix',
      repo: repo('/home/u/work/beagle-term', 'fix/labels'), cwd: '/home/u/work/beagle-term', title: '✳ Fix the labels'
    }));
    expect(id).toMatchObject({ agent: 'claude', lead: 'label fix', leadKind: 'name', branch: 'fix/labels', task: 'Fix the labels' });
  });

  it('without a rename, an agent leads with what is known before ever falling back to "claude"', () => {
    const base = { command: 'claude', displayName: 'claude', daemonAgent: 'claude' };
    expect(dockIdentity(pty({ ...base, repo: repo('/w/BifrostQL'), cwd: '/w/BifrostQL' })).lead).toBe('BifrostQL');
    expect(dockIdentity(pty({ ...base, title: '✳ my-project' })).lead).toBe('my-project');
    expect(dockIdentity(pty({ ...base, cwd: '/w/track' })).lead).toBe('track');
    expect(dockIdentity(pty({ ...base, title: 'claude' })).lead).toBe('claude');
  });

  it('a spawn name is not a choice: the program, its path, its argv or a fallback', () => {
    expect(givenName('claude', 'claude')).toBeNull();
    expect(givenName('Claude', '/usr/local/bin/claude')).toBeNull();
    expect(givenName('claude --resume 1234', 'claude')).toBeNull();
    expect(givenName('terminal', '')).toBeNull();
    expect(givenName('shell', '')).toBeNull();
    expect(givenName('  ', 'claude')).toBeNull();
    expect(givenName('pwsh -NoLogo', 'pwsh -NoLogo')).toBeNull();
  });

  it('a tile named after the agent it runs is not a choice either', () => {
    const id = dockIdentity(pty({ command: 'pwsh', displayName: 'claude', daemonAgent: 'claude', givenName: 'claude', cwd: '/w/alpha' }));
    expect(id).toMatchObject({ lead: 'alpha', leadKind: 'folder' });
  });

  it('anything else the tile is called is a choice', () => {
    expect(givenName('my-project', 'claude')).toBe('my-project');
    expect(givenName(' researcher ', 'claude')).toBe('researcher');
    expect(givenName('build watch', '')).toBe('build watch');
  });
});

describe('chosenName: where the name came from, never a string comparison', () => {
  // `cdsp` is a shell alias for claude: the row's command is what ran (`claude`), its name the line typed.
  const alias = { name: 'cdsp -c', command: 'claude' };

  it('an auto name is never a choice, however it compares with the command', () => {
    expect(chosenName({ ...alias, nameSource: 'auto' })).toBeNull();
    expect(chosenName({ name: 'track', command: 'claude', nameSource: 'auto' })).toBeNull();
  });

  it('a user name is a choice, even one that looks like a command line', () => {
    expect(chosenName({ ...alias, nameSource: 'user' })).toBe('cdsp -c');
    expect(chosenName({ name: 'release run', command: 'claude', nameSource: 'user' })).toBe('release run');
    expect(chosenName({ name: 'terminal', command: 'claude', nameSource: 'user' })).toBeNull();
  });

  it('an older row (no source) whose name is its launch line is automatic', () => {
    expect(chosenName(alias)).toBeNull();
    expect(chosenName({ name: 'claude --dangerously-skip-permissions -c', command: 'claude' })).toBeNull();
    expect(chosenName({ name: 'claude', command: 'claude' })).toBeNull();
    // A plain name on an older row is still taken as the choice it most likely was.
    expect(chosenName({ name: 'release run', command: 'claude' })).toBe('release run');
  });

  it('an alias-launched agent leads with its project, the program\'s title beside it', () => {
    const id = dockIdentity(pty({
      command: 'claude', daemonAgent: 'claude', displayName: 'cdsp -c',
      repo: repo('/home/u/work/ai-storyteller', 'main', { originUrl: 'github.com/acme/ai-storyteller' }),
      title: "I'm playing one of the scenarios",
      givenName: chosenName({ ...alias }) ?? undefined
    }));
    expect(id).toMatchObject({ agent: 'claude', lead: 'ai-storyteller', leadKind: 'project', branch: 'main' });
  });

  it('with no repository the page knows, the daemon\'s project for where it started leads', () => {
    const id = dockIdentity(pty({
      command: 'claude', daemonAgent: 'claude', displayName: 'cdsp -c',
      title: 'Acme run-fast stage setup', project: 'acme-2020'
    }));
    expect(id).toMatchObject({ lead: 'acme-2020', leadKind: 'project', task: 'Acme run-fast stage setup' });
  });
});

describe('a command shown beside its panels', () => {
  const at = { type: 'pty', command: '/work/x/usage-fake --open', displayName: 'usage-fake', project: 'beagle' } as DockIdentityInput;

  it('is titled by its program, as its tab and "from …" call it', () => {
    expect(dockIdentity({ ...at, besidePanels: true }).lead).toBe('usage-fake');
    expect(dockIdentity(at).lead).toBe('beagle');
  });

  it('keeps a name the user chose', () => {
    expect(dockIdentity({ ...at, givenName: 'spend', besidePanels: true }).lead).toBe('spend');
  });
});
