import { describe, it, expect } from 'vitest';
import {
	getAiCommand,
	getAiCommandNames,
	parseAiCommand,
	getSlashCommandCompletions,
	getAllSlashCommandNames,
	isSlashCommandShape,
	classifyUnknownSlashCommand,
	registerAiCommand,
	unregisterAiCommand,
} from './ai-commands';
import type { AiCommand } from './ai-commands';

describe('getAiCommand', () => {
	it('returns the summarize command', () => {
		const cmd = getAiCommand('summarize');
		expect(cmd).toBeDefined();
		expect(cmd!.name).toBe('summarize');
	});

	it('returns undefined for unknown command', () => {
		expect(getAiCommand('nonexistent')).toBeUndefined();
	});
});

describe('getAiCommandNames', () => {
	it('includes all registered AI commands', () => {
		const names = getAiCommandNames();
		expect(names).toContain('summarize');
		expect(names).toContain('explain');
		expect(names).toContain('fix');
		expect(names).toContain('translate');
		expect(names).toContain('rewrite');
		expect(names).toContain('extract');
	});

	// (Removed "returns an array": getAiCommandNames is typed string[], so Array.isArray could
	// never be false. The test above already exercises the array by reading from it.)
});

describe('parseAiCommand', () => {
	it('parses /summarize with text', () => {
		const result = parseAiCommand('/summarize Hello world');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('summarize');
		expect(result!.text).toBe('Hello world');
	});

	it('parses /summarize with no text', () => {
		const result = parseAiCommand('/summarize');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('summarize');
		expect(result!.text).toBe('');
	});

	it('parses /summarize with leading/trailing whitespace', () => {
		const result = parseAiCommand('  /summarize  some text  ');
		expect(result).not.toBeNull();
		expect(result!.text).toBe('some text');
	});

	it('returns null for unknown command', () => {
		expect(parseAiCommand('/unknown text')).toBeNull();
	});

	it('returns null for non-slash input', () => {
		expect(parseAiCommand('Get-Process')).toBeNull();
	});

	it('returns null for empty input', () => {
		expect(parseAiCommand('')).toBeNull();
	});

	it('preserves multi-line text', () => {
		const result = parseAiCommand('/summarize line1\nline2\nline3');
		expect(result).not.toBeNull();
		expect(result!.text).toBe('line1\nline2\nline3');
	});
});

describe('summarize command', () => {
	it('buildSystemPrompt returns non-empty string', () => {
		const cmd = getAiCommand('summarize')!;
		const prompt = cmd.buildSystemPrompt();
		expect(prompt.length).toBeGreaterThan(0);
		expect(prompt.toLowerCase()).toContain('summar');
	});

	it('buildUserMessage includes the input text', () => {
		const cmd = getAiCommand('summarize')!;
		const msg = cmd.buildUserMessage('Test input');
		expect(msg).toContain('Test input');
	});
});

describe('explain command', () => {
	it('is registered and retrievable', () => {
		const cmd = getAiCommand('explain');
		expect(cmd).toBeDefined();
		expect(cmd!.name).toBe('explain');
	});

	it('buildSystemPrompt mentions explaining', () => {
		const cmd = getAiCommand('explain')!;
		const prompt = cmd.buildSystemPrompt();
		expect(prompt.length).toBeGreaterThan(0);
		expect(prompt.toLowerCase()).toContain('explain');
	});

	it('buildUserMessage includes input text', () => {
		const cmd = getAiCommand('explain')!;
		const msg = cmd.buildUserMessage('What is a monad?');
		expect(msg).toContain('What is a monad?');
	});

	it('is parseable via /explain', () => {
		const result = parseAiCommand('/explain some error message');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('explain');
		expect(result!.text).toBe('some error message');
	});
});

describe('fix command', () => {
	it('is registered and retrievable', () => {
		const cmd = getAiCommand('fix');
		expect(cmd).toBeDefined();
		expect(cmd!.name).toBe('fix');
	});

	it('buildSystemPrompt mentions fixing code', () => {
		const cmd = getAiCommand('fix')!;
		const prompt = cmd.buildSystemPrompt();
		expect(prompt.length).toBeGreaterThan(0);
		expect(prompt.toLowerCase()).toContain('fix');
	});

	it('buildUserMessage includes input text', () => {
		const cmd = getAiCommand('fix')!;
		const msg = cmd.buildUserMessage('TypeError: undefined is not a function');
		expect(msg).toContain('TypeError: undefined is not a function');
	});

	it('is parseable via /fix', () => {
		const result = parseAiCommand('/fix broken code here');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('fix');
		expect(result!.text).toBe('broken code here');
	});
});

describe('translate command', () => {
	it('is registered and retrievable', () => {
		const cmd = getAiCommand('translate');
		expect(cmd).toBeDefined();
		expect(cmd!.name).toBe('translate');
	});

	it('buildSystemPrompt mentions translating and target language', () => {
		const cmd = getAiCommand('translate')!;
		const prompt = cmd.buildSystemPrompt();
		expect(prompt.length).toBeGreaterThan(0);
		expect(prompt.toLowerCase()).toContain('translat');
		expect(prompt.toLowerCase()).toContain('target language');
	});

	it('buildUserMessage includes input text', () => {
		const cmd = getAiCommand('translate')!;
		const msg = cmd.buildUserMessage('to Python: for (int i = 0; i < 10; i++)');
		expect(msg).toContain('to Python: for (int i = 0; i < 10; i++)');
	});

	it('is parseable via /translate', () => {
		const result = parseAiCommand('/translate to Spanish: Hello world');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('translate');
		expect(result!.text).toBe('to Spanish: Hello world');
	});
});

describe('rewrite command', () => {
	it('is registered and retrievable', () => {
		const cmd = getAiCommand('rewrite');
		expect(cmd).toBeDefined();
		expect(cmd!.name).toBe('rewrite');
	});

	it('buildSystemPrompt mentions rewriting', () => {
		const cmd = getAiCommand('rewrite')!;
		const prompt = cmd.buildSystemPrompt();
		expect(prompt.length).toBeGreaterThan(0);
		expect(prompt.toLowerCase()).toContain('rewrite');
	});

	it('buildUserMessage includes input text', () => {
		const cmd = getAiCommand('rewrite')!;
		const msg = cmd.buildUserMessage('make it shorter: long text here');
		expect(msg).toContain('make it shorter: long text here');
	});

	it('is parseable via /rewrite', () => {
		const result = parseAiCommand('/rewrite use async/await: callback code');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('rewrite');
		expect(result!.text).toBe('use async/await: callback code');
	});
});

describe('extract command', () => {
	it('is registered and retrievable', () => {
		const cmd = getAiCommand('extract');
		expect(cmd).toBeDefined();
		expect(cmd!.name).toBe('extract');
	});

	it('buildSystemPrompt mentions structured data extraction', () => {
		const cmd = getAiCommand('extract')!;
		const prompt = cmd.buildSystemPrompt();
		expect(prompt.length).toBeGreaterThan(0);
		expect(prompt.toLowerCase()).toContain('extract');
		expect(prompt.toLowerCase()).toContain('structured data');
	});

	it('buildUserMessage includes input text', () => {
		const cmd = getAiCommand('extract')!;
		const msg = cmd.buildUserMessage('Name: John, Age: 30, City: NYC');
		expect(msg).toContain('Name: John, Age: 30, City: NYC');
	});

	it('is parseable via /extract', () => {
		const result = parseAiCommand('/extract as JSON: key=value pairs');
		expect(result).not.toBeNull();
		expect(result!.command.name).toBe('extract');
		expect(result!.text).toBe('as JSON: key=value pairs');
	});
});

describe('getSlashCommandCompletions', () => {
	it('returns all commands for "/" prefix', () => {
		const results = getSlashCommandCompletions('/');
		expect(results.length).toBeGreaterThan(0);
		for (const r of results) {
			expect(r.name.startsWith('/')).toBe(true);
		}
	});

	it('filters by prefix', () => {
		const results = getSlashCommandCompletions('/su');
		expect(results.length).toBeGreaterThanOrEqual(1);
		expect(results.some(r => r.name === '/summarize')).toBe(true);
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

	it('includes AI commands', () => {
		const results = getSlashCommandCompletions('/summ');
		expect(results.some(r => r.name === '/summarize')).toBe(true);
	});

	it('is case-insensitive', () => {
		const results = getSlashCommandCompletions('/SUM');
		expect(results.some(r => r.name === '/summarize')).toBe(true);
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
		expect(names).toContain('/pilot');
		expect(names).toContain('/acp');
		expect(names).toContain('/help');
	});

	it('includes registered AI commands', () => {
		const names = getAllSlashCommandNames();
		expect(names).toContain('/summarize');
		expect(names).toContain('/explain');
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
		expect(classifyUnknownSlashCommand('/summarize some text')).toBeNull();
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
		const result = classifyUnknownSlashCommand('/summarize'.replace('rize', 'rise')); // /summarise
		expect(result).not.toBeNull();
		expect(result!.suggestions).toContain('/summarize');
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

describe('registerAiCommand', () => {
	it('allows registering a new command', () => {
		const testCmd: AiCommand = {
			name: '_test_cmd',
			description: 'Test command',
			buildSystemPrompt: () => 'test prompt',
			buildUserMessage: (input: string) => input,
		};
		registerAiCommand(testCmd);
		expect(getAiCommand('_test_cmd')).toBe(testCmd);
		expect(getAiCommandNames()).toContain('_test_cmd');
	});

	it('registered command appears in slash completions', () => {
		const results = getSlashCommandCompletions('/_test');
		expect(results.some(r => r.name === '/_test_cmd')).toBe(true);
	});

	it('unregisters test-only custom commands for isolated slash command tests', () => {
		const testCmd: AiCommand = {
			name: '_ephemeral_cmd',
			description: 'Ephemeral test command',
			buildSystemPrompt: () => 'test prompt',
			buildUserMessage: (input: string) => input,
		};

		registerAiCommand(testCmd);
		expect(getSlashCommandCompletions('/_ephemeral')).toEqual([
			{ name: '/_ephemeral_cmd', description: 'Ephemeral test command' }
		]);

		unregisterAiCommand('_ephemeral_cmd');
		expect(getAiCommand('_ephemeral_cmd')).toBeUndefined();
		expect(getSlashCommandCompletions('/_ephemeral')).toEqual([]);
	});
});

describe('/help text', () => {
	it('lists every command completion offers, with its argument hint', async () => {
		const { slashHelpText, getAllSlashCommands } = await import('./ai-commands');
		const help = slashHelpText();
		for (const c of getAllSlashCommands()) expect(help).toContain(c.name);
		expect(help).toMatch(/\/acp \[--cwd <dir>\] \[agent\]/);
		expect(help).toMatch(/\/browser <url>/);
		expect(help).toMatch(/\/summarize/);
	});
});
