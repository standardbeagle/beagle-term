import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { DAY, HOUR, LOCAL, MIN, NOW, ORCHARD, PAPERKITE, SECOND, TIDEPOOL, WEEK_RUNS_OUT, account, finish, machine, scenes, type SceneName } from '$lib/components/plan/plan-fixtures';
import { PLAN_PAGES_HERE } from '$lib/stores/plan-view.svelte';
import { resolveFormats, useFormats, viewerFormats } from './formats.svelte';
import { windowKeyOf } from './rail-projects';
import { accountRisks, accountRoom, accountRooms, attentionAct, attentionWords, cautions, computerRooms, isAway, leadSentence, machineRoom, moreWords, onHost, pieceWho, projectGroups, railStatus, namesRepeat, shownOf, waitsOn } from './plan-overview';
import { mergeAccounts, mergeOverviews, silentHosts, sourcesOf, type PlanOverview, type PlanProject } from './project-plan';

const before = viewerFormats();
const PAPERKITE_HERE = windowKeyOf(PAPERKITE, LOCAL);
beforeEach(() => useFormats(resolveFormats({ locale: 'en-GB', timeZone: 'UTC' })));
afterEach(() => useFormats(before));

const of = (name: SceneName) => {
  const s = scenes[name]();
  const o = mergeOverviews(s.overview)!;
  const silent = silentHosts(s.overview);
  return { s, o, silent, say: leadSentence(o, silent, NOW).map((p) => p.text).join('') };
};
const project = (o: PlanOverview, key: string) => o.projects.find((p) => p.key === key)!;

describe('the sentence at the top', () => {
  it('says what needs the user, what needs an agent, what runs and what is done next', () => {
    expect(of('normal').say).toBe('2 things need you, 2 need an agent, 3 running and 1 in the backlog. Next to finish: Compress old snapshots in tidepool, 16:00 to 16:30.');
  });

  it('says that nothing waits, and names a host that does not answer but not one that is only older', () => {
    expect(of('nothingWaits').say).toMatch(/^Nothing needs you, 2 need an agent/);
    expect(of('hostAway').say).toContain(' cellar does not answer.');
    expect(of('olderHost').say).not.toContain('cellar');
  });

  it('says how many are late, where a host can say it', () => {
    expect(of('lateWork').say).toContain('2 pieces are late.');
    expect(of('lateUnread').say).toContain('At least 2 pieces are late.');
    expect(of('normal').say).not.toContain('late');
  });

  it('never gives a count that is only the least there is as the count', () => {
    const { o, say } = of('cutShort');
    expect(say).toContain('2 things need you, at least 13 need an agent, at least 3 running and 1 in the backlog.');
    o.projects[0].counts.running = 0;
    o.projects[1].counts.running = 0;
    expect(leadSentence(o, [], NOW).map((p) => p.text).join('')).toContain(', 0 known running and');
  });

  it('names the next piece without a time where only the merge queue says that it is next', () => {
    const { o } = of('cutShort');
    const said = () => leadSentence(o, [], NOW).map((p) => p.text).join('');
    expect(said()).toMatch(/ Next to finish: Rate limits per customer in orchard-api, 16:50 to 19:20\.$/);
    o.projects[0].next = null;
    expect(said()).toMatch(/ Next to finish: Compress old snapshots in tidepool, with no basis for a time yet\.$/);
  });

  it('counts and names nothing that stands still as running or next', () => {
    const { say } = of('standsStill');
    expect(say).toContain(', 2 running and 1 in the backlog.');
    expect(say).not.toContain('Compress old snapshots');
  });

  it('gives its moment when it is an old one', () => {
    const { o } = of('normal');
    expect(leadSentence({ ...o, at: NOW - 2 * HOUR }, [], NOW)[0]).toEqual({ text: 'As of 13:20: ', strong: true });
  });

  it('names no next piece whose time is over or not known', () => {
    const { o } = of('normal');
    expect(leadSentence(o, [], NOW + 6 * HOUR).map((p) => p.text).join('')).not.toContain('Next to finish');
    expect(of('firstRead').say).not.toContain('Next to finish');
  });
});

describe('what makes the page less than sure', () => {
  const said = (name: SceneName) => { const { s, o } = of(name); return cautions(o, sourcesOf(s, NOW)); };
  it('says so where the answer is, and nothing where all is well or a source is simply not used', () => {
    expect(said('oldData')).toEqual(['GitHub was not reached (2 of 3 projects), last read 1.1 days ago. Pull requests and checks may be further than this page says.']);
    expect(said('firstRead')).toEqual(['3 projects are still being read, so there may be more.']);
    expect(said('cutShort')).toEqual(['The folders of 2 terminals did not answer, so it is not known which project they are in.']);
    expect(said('heldBack').at(-1)).toMatch(/^Read less often for now, .* it is read again from 16:10, last read 3 h ago\. Pull requests/);
    expect(said('normal')).toEqual([]);
    expect(said('noSources')).toEqual([]);
  });
});

describe('the projects', () => {
  it('puts what waits for the user first, then what runs, and folds what nobody is on', () => {
    const g = projectGroups(of('normal').o.projects);
    expect(g.busy.map((p) => p.name)).toEqual(['orchard-api', 'tidepool']);
    expect(g.resting.map((p) => p.name)).toEqual(['paperkite']);
    const many = projectGroups(of('many').o.projects);
    expect(many.busy[0].name).toBe('orchard-api');
    expect(many.busy.slice(1).map((p) => p.name)).toEqual(['atlas-tiles', 'ember-mail', 'juniper-auth', 'tidepool']);
    expect(many.busy.length + many.resting.length + many.idle.length).toBe(25);
  });

  it('never hides a single row behind a button', () => {
    expect(shownOf([1, 2, 3, 4], false)).toEqual({ shown: [1, 2, 3, 4], hidden: [] });
    expect(shownOf([1, 2, 3, 4, 5], false)).toEqual({ shown: [1, 2, 3], hidden: [4, 5] });
    expect(shownOf([1, 2, 3, 4, 5], true).hidden).toEqual([]);
    const t = project(of('normal').o, TIDEPOOL);
    expect(moreWords(t.pieces, t.name)).toBe('3 more in tidepool, 1 of them a draft');
  });

  it('says who is on a piece, and where when there are several hosts', () => {
    const [passkeys, limits] = project(of('normal').o, ORCHARD).pieces;
    expect(pieceWho(passkeys, true)).toBe('auth, on this PC');
    expect(pieceWho(limits)).toBe('limits and 1 more, #41');
    expect(pieceWho({ ...passkeys, title: 'auth' })).toBe('');
    expect(onHost(['This PC', 'cellar'])).toBe('on this PC and cellar');
  });
});

describe('what a silent host said last', () => {
  it('is marked as that, and no time is counted on for it', () => {
    const { o, say } = of('hostGone');
    const orchard = project(o, ORCHARD);
    const who = (id: string) => pieceWho(orchard.pieces.find((p) => p.id === id)!, true);
    expect(who('branch:feat/passkeys')).toBe('auth, as last known, cellar does not answer');
    expect(who('branch:feat/rate-limits')).toBe('load, #41, on this PC');
    // Its only terminal was on the silent host; the pull request is known from here.
    const limits = orchard.pieces.find((p) => p.id === 'branch:feat/rate-limits')!;
    expect(pieceWho({ ...limits, terminals: limits.terminals.filter((t) => t.old) }, true)).toBe('limits, as last known, cellar does not answer, #41, on this PC');
    expect(attentionWords(o.needsYou[0], NOW, true).why).toBe('Question from auth, since 14:28, as last known, cellar does not answer');
    expect([isAway(orchard), isAway(project(o, TIDEPOOL))]).toEqual([false, true]);
    expect(say).toContain(' cellar does not answer. What it said last is counted in.');
    expect(of('hostAway').say).not.toContain('What it said last');
  });
});

describe('what waits', () => {
  it('has the item\'s own words, what it is and how long', () => {
    const { o } = of('normal');
    expect(attentionWords(o.needsYou[0], NOW)).toEqual({ who: 'orchard-api', title: 'Keep password sign-in for old accounts?', why: 'Question from auth, waiting 52 min' });
    expect(attentionWords(o.forAgents[0], NOW).why).toBe('Has conflicts, pull request #36, for 1.1 days');
    expect(attentionWords({ ...o.needsYou[0], guess: true, project: null, owner: null, kind: 'new-kind' }, NOW).who).toBe('No project');
    expect(attentionWords({ ...o.needsYou[0], guess: true }, NOW, true).why).toBe('Question from auth, waiting 52 min, on this PC, a guess from what its screen shows');
  });

  it('leads to where it is dealt with, and has no button where nothing can be opened', () => {
    const { o } = of('normal');
    const [q] = o.needsYou;
    expect(attentionAct(q)).toEqual({ act: 'answer', label: 'Answer' });
    expect(attentionAct({ ...q, kind: 'outage' }).label).toBe('Read it');
    expect(attentionAct({ ...q, surfaceId: null }).act).toBe('terminal');
    expect(attentionAct({ ...q, surfaceId: null, owner: null }).act).toBeNull();
    expect(attentionAct(o.forAgents[0])).toEqual({ act: 'page', label: 'Open the pull request' });
    const errand = { ...q, kind: 'decision' as const, surfaceId: null, noticeId: 'n1', url: 'https://example.com/sign-in' };
    expect(attentionAct(errand)).toEqual({ act: 'answer', label: 'Show it' });
    expect(attentionWords(errand, NOW).why).toMatch(/^Waits for you/);
    const inPlan = { ...q, surfaceId: null, owner: null, itemId: 'b1' };
    expect(attentionAct(inPlan)).toEqual({ act: 'item', label: 'See the question' });
    expect(attentionAct({ ...inPlan, noticeId: 'n2' })).toEqual({ act: 'answer', label: 'Answer' });
    expect(attentionWords(inPlan, NOW).why).toBe('Question in a plan, waiting 52 min');
  });

  it('belongs to the piece with its terminal or its pull request', () => {
    const { o } = of('normal');
    const p = project(o, ORCHARD);
    expect(p.pieces.map((x) => waitsOn(x, p, o).map((i) => i.kind))).toEqual([['question'], [], [], ['conflicts']]);
    const asks = { ...o.needsYou[0], surfaceId: null, owner: null, itemId: 'b1' };
    const planned = { ...p.pieces[1], backlog: [{ id: 'b1' }] } as unknown as typeof p.pieces[0];
    expect([planned, p.pieces[2]].map((x) => waitsOn(x, p, { ...o, needsYou: [asks], forAgents: [] }).length)).toEqual([1, 0]);
  });
});

describe('the room', () => {
  const m = (over = {}) => machineRoom({ ...machine('cellar', [], over), hostKey: LOCAL, hostLabel: 'x', scheduled: true }, NOW);
  const a = (over = {}) => accountRoom({ ...account('a', 'claude', 'Claude, main', over), hostKey: LOCAL, hostLabel: 'x', onHosts: [{ hostKey: LOCAL, hostLabel: 'x' }] }, NOW);

  it('is what is free, with its age when it is old', () => {
    expect(m()).toMatchObject({ pct: 37.5, text: '6 of 16 cores, 20 of 48 GB free', old: false });
    expect(m({ asOf: NOW - 2 * HOUR }).text).toBe('6 of 16 cores, 20 of 48 GB free, as of 2 h ago');
    expect(m({ cores: 4.731, freeCores: 0 }).text).toBe('0 of 4.7 cores, 20 of 48 GB free');
    expect(m({ freeCores: null })).toMatchObject({ pct: null, text: 'Not known' });
    expect(m({ state: 'away', text: 'Does not answer', asOf: NOW - DAY })).toMatchObject({ pct: null, text: 'Does not answer, last seen 1 day ago' });
  });

  it('warns of an account only where the daemon says it runs out', () => {
    expect(a()).toMatchObject({ pct: 60, warn: null });
    expect(a({ leftPct: 3 }).warn).toBeNull();
    expect(a({ emptyFrom: NOW + 30 * MIN, emptyUntil: NOW + 3 * HOUR }).warn).toBe('Empty 15:50 to 18:20 at this pace');
    expect(a(WEEK_RUNS_OUT)).toMatchObject({ text: '25% left, refills 19:20' });
    expect(a(WEEK_RUNS_OUT).warn).toMatch(/^Empty 17:20 to 20:20 at this pace, until it refills .+15:20$/);
    expect(a({ leftPct: null })).toMatchObject({ pct: null, text: 'Limit not known' });
    // Both used up: the week's refill is the one that gives room again.
    expect(a({ ...WEEK_RUNS_OUT, leftPct: 0, emptyFrom: null, emptyUntil: null, emptyLimit: null, limits: WEEK_RUNS_OUT.limits.map((l) => ({ ...l, leftPct: 0 })) }).text).toMatch(/^0% left, refills .+15:20$/);
  });

  it('gives one that is used up its refill, and no later end of its week', () => {
    const limits = [{ name: '5h', leftPct: 0, refillsAt: NOW + HOUR, oneModel: false }, { name: 'week', leftPct: 30, refillsAt: NOW + 72 * HOUR, oneModel: false }];
    expect(a({ leftPct: 0, emptyFrom: NOW + 20 * HOUR, emptyUntil: NOW + 30 * HOUR, emptyLimit: 'week', refillsAt: NOW + HOUR, limits }))
      .toMatchObject({ text: '0% left, refills 16:20', warn: null });
  });

  it('names the host of an account only where another has the same name', () => {
    const s = scenes.normal();
    expect(namesRepeat(mergeAccounts(s.accounts))).toBe(false);
    s.accounts[1].result!.accounts = s.accounts[1].result!.accounts.slice(0, 1).map((x) => ({ ...x, limits: x.limits.map((l) => ({ ...l, refillsAt: l.refillsAt! + HOUR })) }));
    const all = mergeAccounts(s.accounts);
    expect(namesRepeat(all)).toBe(true);
    expect(accountRoom(all[0], NOW, true).text).toMatch(/^This PC: 23% left/);
    expect(accountRoom({ ...all[0], leftPct: null }, NOW, true).text).toBe('This PC: limit not known');
  });

  it('warns a piece of the one account its agent can be on, by the host of its terminal', () => {
    const accounts = mergeAccounts(scenes.normal().accounts);
    const piece = mergeOverviews(scenes.normal().overview)!.projects.flatMap((p) => p.pieces).find((p) => p.terminals.some((t) => t.agent === 'claude'))!;
    const [at] = piece.terminals.filter((t) => t.agent === 'claude');
    const risks = (o: Partial<typeof piece>, of = accounts) => accountRisks({ ...piece, terminals: [at], ...o }, of, NOW);
    // Both hosts are signed in to it and both know the piece; the newest reading is the other host's.
    expect(risks({ onHosts: accounts.map((a) => ({ hostKey: a.hostKey, hostLabel: a.hostLabel })) })).toEqual(['Claude, main: empty 15:50 to 18:20 at this pace']);
    expect(risks({ terminals: [at, { ...at, processId: 'other' }] })).toHaveLength(1);
    const mine = accounts.find((a) => a.provider === 'claude' && a.onHosts.some((h) => h.hostKey === at.hostKey))!;
    expect(risks({}, [...accounts, { ...mine, id: 'second' }])).toEqual([]);
    const spent = { ...mine, leftPct: 0, refillsAt: NOW + HOUR, limits: [{ name: '5h', leftPct: 0, refillsAt: NOW + HOUR, oneModel: false }] };
    expect(risks({}, accounts.map((a) => (a === mine ? spent : a)))).toEqual(['Claude, main: nothing left, refills 16:20']);
    expect(risks({ terminals: [{ ...at, hostKey: 'elsewhere' }] })).toEqual([]);
  });
});

describe('the sidebar\'s line', () => {
  const line = (name: SceneName, key: string) => { const { o, silent } = of(name); return railStatus(project(o, key), o, new Set(silent.map((h) => h.hostKey)), NOW); };

  it('says what waits, what runs and what is open', () => {
    expect(line('normal', ORCHARD)).toEqual({ text: 'Needs you, 52 min, 1 running, 1 in the backlog, 1 open, 3 issues', tone: 'need', next: '16:50 to 19:20' });
    expect(line('normal', PAPERKITE_HERE)).toMatchObject({ text: '1 open', tone: 'quiet', next: null });
  });

  it('says nothing open, and out of reach only when no host of it answers', () => {
    const p: PlanProject = { ...project(of('normal').o, PAPERKITE_HERE), pieces: [], piecesTotal: 0 };
    const { o } = of('normal');
    expect(railStatus(p, o, new Set(), NOW).text).toBe('Nothing open');
    expect(railStatus(p, o, new Set([LOCAL]), NOW).text).toBe('Out of reach');
    expect(railStatus(project(o, ORCHARD), o, new Set([SECOND]), NOW).text).toContain('Needs you');
  });

  it('says what is late after what waits', () => {
    expect(line('lateWork', ORCHARD).text).toMatch(/^Needs you, 52 min, 2 late, 1 running/);
    expect(line('lateUnread', ORCHARD).text).toMatch(/^Needs you, 52 min, at least 2 late, 2 running/);
  });

  it('says of what it could not count in full that it is the least', () => {
    expect(line('cutShort', ORCHARD).text).toBe('Needs you, 52 min, at least 1 running, 1 in the backlog, at least 348 open, 3 issues');
    expect(line('cutShort', TIDEPOOL).next).toBeNull();
  });

  it('gives no time that is over', () => {
    const { o } = of('normal');
    const p = { ...project(o, TIDEPOOL), next: { pieceId: 'x', title: 'x', finish: finish({ halfBy: NOW - MIN }), hostKey: LOCAL, hostLabel: 'x' } };
    expect(railStatus(p, o, new Set(), NOW).next).toBeNull();
  });
});

it('offers the pages that there are', () => { expect(PLAN_PAGES_HERE).toContain('overview'); });

describe('accounts and computers, each once', () => {
  const MACHINE = { hostKey: LOCAL, hostLabel: 'This PC' };
  const at = (m: ReturnType<typeof machine>) => ({ ...m, ...MACHINE }) as unknown as Parameters<typeof computerRooms>[0][number];
  const mine = (a: ReturnType<typeof account>) => ({ ...a, ...MACHINE, onHosts: [MACHINE] }) as unknown as Parameters<typeof accountRooms>[0][number];

  it('has one row for a computer and its Windows side, led by the one that takes work', () => {
    const rows = computerRooms([
      at(machine('cellar-win', [], { host: 'cellar', os: 'windows', state: 'away', text: 'Off' })), at(machine('cellar', [], { host: 'cellar', os: 'linux' })), at(machine('attic', []))], NOW);
    expect(rows.map((r) => r.name)).toEqual(['cellar', 'attic']);
    expect(rows[0].text).toMatch(/free\. Windows: off/);
  });

  it('says "off" once of a computer that is switched off, and no connection error', () => {
    const off = { state: 'away', text: 'Off' } as const;
    const [room, ...more] = computerRooms([at(machine('garage', [], { host: 'garage', os: 'linux', ...off })), at(machine('garage-win', [], { host: 'garage', os: 'windows', ...off }))], NOW);
    expect(more).toEqual([]);
    expect(room.text).toMatch(/^Off/);
    expect(room.text).not.toContain('Windows');
  });

  it('has Claude first, then Codex and Antigravity, and only names those nobody can read', () => {
    const { rows, unread } = accountRooms([mine(account('1', 'agy', 'two')), mine(account('2', 'codex', 'one')), mine(account('3', 'claude', 'spare', { leftPct: null })), mine(account('4', 'claude', 'main'))], NOW);
    expect(rows.map((r) => r.provider)).toEqual(['claude', 'codex', 'agy']);
    expect(unread).toEqual(['claude spare']);
  });

  it('does not show what was left before a limit filled up again', () => {
    const room = accountRoom(mine(account('1', 'claude', 'main', { leftPct: 3, asOf: NOW - 3 * HOUR, refillsAt: NOW - HOUR })), NOW);
    expect(room).toMatchObject({ pct: null, old: true });
    expect(room.text).toMatch(/^Refilled .*, not read since$/);
  });
});
