import { describe, it, expect } from 'vitest';
import {
	getSlashCommandCompletions,
	getAllSlashCommandNames,
	isSlashCommandShape,
	classifyUnknownSlashCommand,
	slashHelpText,
} from './ai-commands';

const terminal = (import.meta.glob<string>('/src/lib/components/Terminal.svelte', { query: '?raw', import: 'default', eager: true }))['/src/lib/components/Terminal.svelte'];

describe('getSlashCommandCompletions', () => {
	it('returns all commands for "/" prefix', () => {
		const results = getSlashCommandCompletions('/');
		expect(results.length).toBeGreaterThan(0);
		for (const r of results) {
			expect(r.name.startsWith('/')).toBe(true);
		}
	});

	it('filters by prefix', () => {
		const results = getSlashCommandCompletions('/cl');
		expect(results.length).toBeGreaterThanOrEqual(1);
		expect(results.some(r => r.name === '/claude')).toBe(true);
		expect(results.every(r => r.name.startsWith('/cl'))).toBe(true);
	});

	it('returns empty array for no match', () => {
		const results = getSlashCommandCompletions('/zzz_no_match');
		expect(results).toEqual([]);
	});

	it('includes builtin commands', () => {
		const results = getSlashCommandCompletions('/he');
		expect(results.some(r => r.name === '/help')).toBe(true);
	});

	it('registers /db, so it completes and is never reported as an unknown command', () => {
		expect(getSlashCommandCompletions('/d').some(r => r.name === '/db')).toBe(true);
		expect(getAllSlashCommandNames()).toContain('/db');
		expect(classifyUnknownSlashCommand('/db /tmp/app.sqlite')).toBeNull();
	});

	it('offers no Copilot SDK commands: /pilot and the one-shot AI commands are gone', () => {
		expect(getSlashCommandCompletions('/pi')).toEqual([]);
		expect(getSlashCommandCompletions('/cop')).toEqual([]);
		expect(getSlashCommandCompletions('/summ')).toEqual([]);
	});

	it.each([
		'/sessions', '/ls', '/attach', '/fg', '/detach', '/kill', '/rename', '/bg',
	])('%s is gone: an unknown command like any other, offered nowhere', (removed) => {
		for (const typed of [removed, `${removed} build`, removed.toUpperCase()]) {
			// Not null is what keeps it from the shell: Terminal.svelte answers an unknown command itself.
			const unknown = classifyUnknownSlashCommand(typed);
			expect(unknown?.name).toBe(typed.split(' ')[0]);
			expect(unknown?.suggestions).not.toContain(removed);
		}
		expect(getAllSlashCommandNames()).not.toContain(removed);
		expect(slashHelpText()).not.toMatch(new RegExp(`${removed}\\b`));
	});

	it('knows every command Terminal.svelte acts on', () => {
		const acted = [...terminal.matchAll(/case '(\/[a-z]+)'/g)].map((m) => m[1]);
		expect(acted).toContain('/help');
		expect(acted.filter((c) => !getAllSlashCommandNames().includes(c))).toEqual([]);
	});

	it('is case-insensitive', () => {
		const results = getSlashCommandCompletions('/CLA');
		expect(results.some(r => r.name === '/claude')).toBe(true);
	});

	it('each completion has name and description', () => {
		const results = getSlashCommandCompletions('/');

		// `typeof r.name === 'string'` restates the type signature and cannot fail. The real
		// invariant is that a completion is USABLE: it needs a non-empty name to insert and a
		// non-empty description to show beside it.
		expect(results.length).toBeGreaterThan(0);
		for (const r of results) {
			expect(r.name.length).toBeGreaterThan(0);
			expect(r.description.length).toBeGreaterThan(0);
		}
	});
});

describe('getAllSlashCommandNames', () => {
	it('includes built-in commands with leading slash', () => {
		const names = getAllSlashCommandNames();
		expect(names).toContain('/claude');
		expect(names).toContain('/acp');
		expect(names).toContain('/help');
		expect(names).not.toContain('/pilot');
		expect(names).not.toContain('/copilot');
	});

	it('every name starts with a slash', () => {
		for (const n of getAllSlashCommandNames()) {
			expect(n.startsWith('/')).toBe(true);
		}
	});
});

describe('isSlashCommandShape', () => {
	it('accepts a bare slash-word', () => {
		expect(isSlashCommandShape('/ai')).toBe(true);
		expect(isSlashCommandShape('/claude')).toBe(true);
	});

	it('accepts a slash-word with trailing args', () => {
		expect(isSlashCommandShape('/claude explain this')).toBe(true);
	});

	it('rejects absolute paths (multiple slashes)', () => {
		expect(isSlashCommandShape('/usr/bin/ls')).toBe(false);
		expect(isSlashCommandShape('/bin/echo hi')).toBe(false);
	});

	it('rejects a lone slash', () => {
		expect(isSlashCommandShape('/')).toBe(false);
	});

	it('rejects non-slash input', () => {
		expect(isSlashCommandShape('Get-Process')).toBe(false);
		expect(isSlashCommandShape('')).toBe(false);
	});
});

describe('classifyUnknownSlashCommand', () => {
	it('returns null for a known command', () => {
		expect(classifyUnknownSlashCommand('/claude')).toBeNull();
		expect(classifyUnknownSlashCommand('/acp')).toBeNull();
		expect(classifyUnknownSlashCommand('/acp copilot')).toBeNull();
	});

	it('reports /pilot and /copilot as unknown commands (agents are chosen inside /acp)', () => {
		for (const typed of ['/pilot', '/pilot explain this', '/copilot', '/copilot hi']) {
			const result = classifyUnknownSlashCommand(typed);
			expect(result).not.toBeNull();
			expect(result!.name).toBe(typed.split(' ')[0]);
			// Did-you-mean only ever names real commands; /acp is the only agent it could offer.
			for (const s of result!.suggestions) expect(getAllSlashCommandNames()).toContain(s);
			expect(result!.suggestions).not.toContain('/pilot');
		}
	});

	it('the /acp row names the agents it can open', async () => {
		const { getAllSlashCommands } = await import('./ai-commands');
		const acp = getAllSlashCommands().find((c) => c.name === '/acp');
		expect(acp?.usage).toBe('[--cwd <dir>] [agent]');
		for (const agent of ['copilot', 'agy', 'opencode', 'codex', 'cursor']) expect(acp?.description).toContain(agent);
		expect(acp?.description).not.toMatch(/gemini/i);
	});

	it('returns null for non-slash input', () => {
		expect(classifyUnknownSlashCommand('Get-Process')).toBeNull();
	});

	it('returns null for an absolute path', () => {
		expect(classifyUnknownSlashCommand('/usr/bin/ls')).toBeNull();
	});

	it('flags an unknown slash command', () => {
		const result = classifyUnknownSlashCommand('/ai');
		expect(result).not.toBeNull();
		expect(result!.name).toBe('/ai');
	});

	it('preserves the typed name including trailing args', () => {
		const result = classifyUnknownSlashCommand('/aii do a thing');
		expect(result).not.toBeNull();
		expect(result!.name).toBe('/aii');
	});

	it('suggests a prefix completion for a truncated command', () => {
		const result = classifyUnknownSlashCommand('/clau');
		expect(result).not.toBeNull();
		expect(result!.suggestions).toContain('/claude');
	});

	it('suggests a near-exact typo correction', () => {
		const result = classifyUnknownSlashCommand('/workspaec');
		expect(result).not.toBeNull();
		expect(result!.suggestions).toContain('/workspace');
	});

	it('does not emit noisy suggestions for a short unmatched name', () => {
		// "/ai" is edit-distance 2 from many commands; none should be surfaced
		// as a confident suggestion.
		const result = classifyUnknownSlashCommand('/ai');
		expect(result!.suggestions).toEqual([]);
	});

	it('caps suggestions at three', () => {
		const result = classifyUnknownSlashCommand('/s');
		expect(result).not.toBeNull();
		expect(result!.suggestions.length).toBeLessThanOrEqual(3);
	});
});

describe('/help text', () => {
	it('lists every command completion offers, with its argument hint', async () => {
		const { slashHelpText, getAllSlashCommands } = await import('./ai-commands');
		const help = slashHelpText();
		for (const c of getAllSlashCommands()) expect(help).toContain(c.name);
		expect(help).toMatch(/\/acp \[--cwd <dir>\] \[agent\]/);
		expect(help).toMatch(/\/browser <url>/);
		expect(help).not.toMatch(/\/pilot|\/summarize/);
	});
});
