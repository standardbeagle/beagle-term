import { describe, it, expect } from 'vitest';
import {
	parseInitializeResponse, parseEffortSetting, currentModelChoice, autoModeForCliMode,
	buildSetModelRequest, buildSetPermissionModeRequest, buildSetEffortRequest, buildInitializeRequest,
	parsePermissionRequest,
	parseUserQuestion,
	shouldAutoApprove,
	ACCEPT_EDITS,
	denialOf,
	grantScope,
	detectPermissionMode,
	buildPermissionResponse,
	describeGrants,
	sessionGrantsOf,
	buildQuestionResponse,
	questionAnswers,
	questionFields,
	buildInterruptRequest,
	buildControlErrorResponse,
	classifyClaudeMessage,
} from './claude-messages';
import type { ClaudePermissionRequest } from './claude-messages';

// Shapes copied from the real CLI (2.1.x, `--permission-prompt-tool stdio`), not invented: the
// invented `assistant:control_request` this module used to parse was never emitted by any CLI.
const writePrompt = {
	type: 'control_request',
	request_id: 'a2b50a95',
	request: {
		subtype: 'can_use_tool',
		tool_name: 'Write',
		display_name: 'Write',
		input: { file_path: 'C:\\work\\probe-one.txt', content: 'one' },
		description: 'probe-one.txt',
		permission_suggestions: [{ type: 'setMode', mode: 'acceptEdits', destination: 'session' }],
		tool_use_id: 'toolu_01L',
	},
};

const askPrompt = {
	type: 'control_request',
	request_id: 'q-1',
	request: {
		subtype: 'can_use_tool',
		tool_name: 'AskUserQuestion',
		input: { questions: [{ question: 'Which DB?', header: 'DB', options: [{ label: 'pg' }], multiSelect: false }] },
		tool_use_id: 'toolu_q',
	},
};

/** Two questions in one call, as the real CLI (2.1.358) sends them. */
const askTwo = {
	type: 'control_request',
	request_id: 'q-2',
	request: {
		subtype: 'can_use_tool',
		tool_name: 'AskUserQuestion',
		input: { questions: [
			{ question: 'Which color do you want?', header: 'Color', multiSelect: false,
				options: [{ label: 'Red', description: 'Choose red.' }, { label: 'Blue', description: 'Choose blue.' }] },
			{ question: 'Which extras do you want?', header: 'Extras', multiSelect: true,
				options: [{ label: 'Wrap', description: 'Add wrapping.' }, { label: 'Tracking', description: 'Add tracking.' }, { label: 'Reviews', description: '' }] },
		] },
		tool_use_id: 'toolu_q2',
	},
};

describe('parsePermissionRequest', () => {
	it('extracts the tool, its path, the request id and the proposed input', () => {
		expect(parsePermissionRequest(writePrompt)).toEqual({
			tool: 'Write',
			path: 'C:\\work\\probe-one.txt',
			description: 'probe-one.txt',
			requestId: 'a2b50a95',
			input: { file_path: 'C:\\work\\probe-one.txt', content: 'one' },
			toolUseId: 'toolu_01L',
			offersAcceptEdits: true,
		});
	});

	it('describes a Bash prompt by its command line', () => {
		const req = parsePermissionRequest({
			type: 'control_request', request_id: 'r',
			request: { subtype: 'can_use_tool', tool_name: 'Bash', input: { command: 'rm -rf build', description: 'Clean' } },
		});
		expect(req?.description).toBe('rm -rf build');
		expect(req?.path).toBeUndefined();
	});

	it('returns null for anything that is not a can_use_tool prompt', () => {
		expect(parsePermissionRequest({ type: 'assistant' })).toBeNull();
		expect(parsePermissionRequest({ type: 'control_request', request_id: 'r', request: { subtype: 'interrupt' } })).toBeNull();
		expect(parsePermissionRequest({ type: 'control_request', request: writePrompt.request })).toBeNull();
		expect(parsePermissionRequest({ type: 'control_request', request_id: 'r', request: { subtype: 'can_use_tool' } })).toBeNull();
	});

	it('leaves a question to parseUserQuestion', () => {
		expect(parsePermissionRequest(askPrompt)).toBeNull();
	});
});

describe('parseUserQuestion', () => {
	it('extracts the AskUserQuestion prompt and each question text', () => {
		expect(parseUserQuestion(askPrompt)).toEqual({
			question: 'Which DB?',
			requestId: 'q-1',
			input: askPrompt.request.input,
			questions: [{ question: 'Which DB?', header: 'DB', options: [{ label: 'pg' }], multiSelect: false }],
			toolUseId: 'toolu_q',
		});
	});

	it('keeps every question with its options, their descriptions and whether several may be chosen', () => {
		expect(parseUserQuestion(askTwo)?.questions).toEqual([
			{
				question: 'Which color do you want?', header: 'Color', multiSelect: false,
				options: [{ label: 'Red', description: 'Choose red.' }, { label: 'Blue', description: 'Choose blue.' }],
			},
			{
				question: 'Which extras do you want?', header: 'Extras', multiSelect: true,
				options: [{ label: 'Wrap', description: 'Add wrapping.' }, { label: 'Tracking', description: 'Add tracking.' }, { label: 'Reviews' }],
			},
		]);
	});

	it('returns null for a tool permission prompt', () => {
		expect(parseUserQuestion(writePrompt)).toBeNull();
	});

	it('still raises a question whose input names none, so the CLI is never left waiting', () => {
		const q = parseUserQuestion({ ...askPrompt, request: { ...askPrompt.request, input: {} } });
		expect(q?.questions).toEqual([]);
		expect(q?.question).toMatch(/asking/);
	});
});

describe('shouldAutoApprove', () => {
	const req = (tool: string): ClaudePermissionRequest => ({ tool, requestId: 'r', input: {} });

	it('dangerously-skip auto-approves everything', () => {
		expect(shouldAutoApprove(req('Edit'), 'dangerously-skip')).toBe(true);
		expect(shouldAutoApprove(req('Bash'), 'dangerously-skip')).toBe(true);
	});

	it('plan mode denies everything', () => {
		expect(shouldAutoApprove(req('Edit'), 'plan')).toBe(false);
		expect(shouldAutoApprove(req('Bash'), 'plan')).toBe(false);
	});

	it('acceptEdits auto-approves Edit, Write, MultiEdit and prompts for the rest', () => {
		expect(shouldAutoApprove(req('Edit'), 'acceptEdits')).toBe(true);
		expect(shouldAutoApprove(req('Write'), 'acceptEdits')).toBe(true);
		expect(shouldAutoApprove(req('MultiEdit'), 'acceptEdits')).toBe(true);
		expect(shouldAutoApprove(req('Bash'), 'acceptEdits')).toBeNull();
	});

	it('default mode always prompts', () => {
		expect(shouldAutoApprove(req('Edit'), 'default')).toBeNull();
	});
});

describe('detectPermissionMode', () => {
	it('detects the legacy flags', () => {
		expect(detectPermissionMode(['--dangerously-skip-permissions'])).toBe('dangerously-skip');
		expect(detectPermissionMode(['--plan'])).toBe('plan');
		expect(detectPermissionMode(['--allowedTools', 'Edit,Write'])).toBe('acceptEdits');
	});

	it('reads the CLI\'s own --permission-mode', () => {
		expect(detectPermissionMode(['--permission-mode', 'bypassPermissions'])).toBe('dangerously-skip');
		expect(detectPermissionMode(['--permission-mode', 'plan'])).toBe('plan');
		expect(detectPermissionMode(['--permission-mode', 'acceptEdits'])).toBe('acceptEdits');
		expect(detectPermissionMode(['--permission-mode', 'manual'])).toBe('default');
	});

	it('returns default when no special flags', () => {
		expect(detectPermissionMode([])).toBe('default');
	});
});

describe('control responses', () => {
	const request = parsePermissionRequest(writePrompt)!;

	it('allows with the proposed input handed back as updatedInput', () => {
		expect(JSON.parse(buildPermissionResponse(request, { allow: true }))).toEqual({
			type: 'control_response',
			response: {
				subtype: 'success',
				request_id: 'a2b50a95',
				response: { behavior: 'allow', updatedInput: { file_path: 'C:\\work\\probe-one.txt', content: 'one' } },
			},
		});
	});

	// Captured from claude 2.x on 2026-12-12: a Bash prompt's own "don't ask again" suggestions.
	const bashPrompt = {
		type: 'control_request',
		request_id: 'b-1',
		request: {
			subtype: 'can_use_tool', tool_name: 'Bash', input: { command: 'touch probe-file.txt' },
			permission_suggestions: [
				{ type: 'addRules', rules: [{ toolName: 'Bash', ruleContent: 'touch probe-file.txt' }], behavior: 'allow', destination: 'localSettings' },
				{ type: 'addDirectories', directories: ['/work/repo'], destination: 'session' },
				{ type: 'setMode', mode: 'acceptEdits', destination: 'session' },
			],
		},
	};

	it('reads the CLI\'s suggestions as grants for this session only', () => {
		const req = parsePermissionRequest(bashPrompt)!;
		expect(req.sessionGrants).toEqual([
			{ type: 'addRules', behavior: 'allow', rules: [{ toolName: 'Bash', ruleContent: 'touch probe-file.txt' }], destination: 'session' },
			{ type: 'addDirectories', directories: ['/work/repo'], destination: 'session' },
		]);
		expect(describeGrants(req.sessionGrants!)).toBe('Bash(touch probe-file.txt), files in /work/repo');
		expect(sessionGrantsOf([{ type: 'addRules', behavior: 'deny', rules: [{ toolName: 'Bash' }] }, { type: 'setMode' }])).toBeUndefined();
		expect(parsePermissionRequest(writePrompt)!.sessionGrants).toBeUndefined();
	});

	it('always-allow hands the grants back as updatedPermissions; a plain allow does not', () => {
		const req = parsePermissionRequest(bashPrompt)!;
		const always = JSON.parse(buildPermissionResponse(req, { allow: true, grants: req.sessionGrants })).response.response;
		expect(always.behavior).toBe('allow');
		expect(always.updatedPermissions).toEqual(req.sessionGrants);
		expect(JSON.parse(buildPermissionResponse(req, { allow: true })).response.response.updatedPermissions).toBeUndefined();
	});

	it('denies with a reason', () => {
		const sent = JSON.parse(buildPermissionResponse(request, { allow: false }));
		expect(sent.response.request_id).toBe('a2b50a95');
		expect(sent.response.response.behavior).toBe('deny');
		expect(sent.response.response.message).toMatch(/denied/);
	});

	it('tells Claude the reason of a no, and knows both again in the result it comes back in', () => {
		const messageOf = (reason?: string) =>
			JSON.parse(buildPermissionResponse(request, { allow: false, reason })).response.response.message as string;
		expect(messageOf('use pnpm\nnot npm')).toContain('use pnpm\nnot npm');
		expect(denialOf(messageOf('use pnpm\nnot npm'))).toEqual({ reason: 'use pnpm\nnot npm' });
		expect(denialOf(messageOf('  '))).toEqual({ reason: '' });
		expect(denialOf(messageOf())).toEqual({ reason: '' });
		expect(denialOf('Exit code 1\nThe user denied this tool use.')).toBeNull();
	});

	it('offers to accept edits only for an edit, and grants that with the mode', () => {
		const offered = parsePermissionRequest({ ...writePrompt, request: { ...writePrompt.request, permission_suggestions: [{ type: 'setMode', mode: 'acceptEdits', destination: 'session' }] } })!;
		expect(offered.offersAcceptEdits).toBe(true);
		expect(parsePermissionRequest(bashPrompt)!.offersAcceptEdits).toBeUndefined();
		expect(JSON.parse(buildPermissionResponse(offered, { allow: true, grants: ACCEPT_EDITS })).response.response.updatedPermissions)
			.toEqual([{ type: 'setMode', mode: 'acceptEdits', destination: 'session' }]);
	});

	it.each([
		// As Claude Code 2.1.358 suggests them.
		['npm test', 'npm test *', 'every command that begins with “npm test”, until this session ends'],
		['npm run x', 'npm run:*', 'every command that begins with “npm run”, until this session ends'],
		['chmod 600 a', 'chmod 600 a', '“chmod 600 a”, until this session ends'],
		['ls *', 'ls * -l', 'what Claude\'s rule Bash(ls * -l) matches, until this session ends'],
		['mv a b', 'mv files and folders in Accept edits this session', 'what Claude\'s rule Bash(mv files and folders in Accept edits this session) matches, until this session ends'],
		['ls', undefined, 'every use of Bash, until this session ends'],
	])('says what always allowing "%s" by the rule %s covers, never less than the rule', (command, ruleContent, words) => {
		expect(grantScope({ input: { command }, sessionGrants: [{ type: 'addRules', behavior: 'allow', destination: 'session', rules: [{ toolName: 'Bash', ruleContent }] }] })).toBe(words);
	});

	it('leaves a finished plan to the user, whatever is skipped', () => {
		expect(shouldAutoApprove({ tool: 'ExitPlanMode', requestId: 'r', input: {} }, 'dangerously-skip')).toBeNull();
	});

	it('keeps what Claude says a command is for beside the command', () => {
		const req = parsePermissionRequest({ ...bashPrompt, request: { ...bashPrompt.request, input: { command: 'rm -rf build', description: 'Clean up' } } })!;
		expect([req.description, req.purpose]).toEqual(['rm -rf build', 'Clean up']);
	});

	it('answers a question by allowing it with answers keyed by question text', () => {
		const question = parseUserQuestion(askPrompt)!;
		const sent = JSON.parse(buildQuestionResponse(question, { 'Which DB?': 'pg' }));
		expect(sent.response).toEqual({
			subtype: 'success',
			request_id: 'q-1',
			response: { behavior: 'allow', updatedInput: { ...askPrompt.request.input, answers: { 'Which DB?': 'pg' } } },
		});
	});

	it('denies a dismissed question rather than leaving the CLI waiting', () => {
		const question = parseUserQuestion(askPrompt)!;
		const sent = JSON.parse(buildQuestionResponse(question, null));
		expect(sent.response.response.behavior).toBe('deny');
	});

	it('gives each question its own answer: choices joined with commas, own words over a single choice', () => {
		const question = parseUserQuestion(askTwo)!;
		const fields = questionFields(question);
		expect(fields.map((f) => [f.kind, f.title, f.description, f.required])).toEqual([
			['choice', 'Color', 'Which color do you want?', true],
			['multi', 'Extras', 'Which extras do you want?', true],
		]);
		expect(questionAnswers(question, { q0: 'Blue', q1: ['Tracking', 'Wrap'] })).toEqual({
			'Which color do you want?': 'Blue', 'Which extras do you want?': 'Wrap, Tracking',
		});
		expect(questionAnswers(question, { q0: 'Blue', q0_other: ' teal ', q1: ['Wrap'], q1_other: 'a card' })).toEqual({
			'Which color do you want?': 'teal', 'Which extras do you want?': 'Wrap, a card',
		});
	});

	it('takes text for a question without options, and for a call that names no question', () => {
		const ask = (input: object) => parseUserQuestion({ ...askPrompt, request: { ...askPrompt.request, input } })!;
		const open = ask({ questions: [{ question: 'What name?' }] });
		expect(questionFields(open)).toMatchObject([{ kind: 'text', key: 'q0', required: true, description: 'What name?' }]);
		expect(questionAnswers(open, { q0: 'Ada' })).toEqual({ 'What name?': 'Ada' });
		const none = ask({});
		expect(questionFields(none)).toMatchObject([{ kind: 'text', key: 'q0', required: true }]);
		expect(questionAnswers(none, { q0: 'Ada' })).toEqual({ answer: 'Ada' });
	});

	it('builds an interrupt and a refusal', () => {
		expect(JSON.parse(buildInterruptRequest('i-1'))).toEqual({
			type: 'control_request', request_id: 'i-1', request: { subtype: 'interrupt' },
		});
		expect(JSON.parse(buildControlErrorResponse('x-1', 'nope'))).toEqual({
			type: 'control_response', response: { subtype: 'error', request_id: 'x-1', error: 'nope' },
		});
	});
});

describe('classifyClaudeMessage', () => {
	it('classifies a system init message', () => {
		const msg = classifyClaudeMessage({ type: 'system', subtype: 'init', model: 'claude-3' });
		expect(msg).toEqual({ type: 'system', subtype: 'init', model: 'claude-3' });
	});

	it('keeps the init message\'s session_id — what --resume takes after a daemon restart', () => {
		const msg = classifyClaudeMessage({
			type: 'system', subtype: 'init', model: 'claude-3', session_id: 'sess-42'
		});
		expect(msg).toEqual({ type: 'system', subtype: 'init', model: 'claude-3', sessionId: 'sess-42' });
	});

	it('classifies an assistant message with text and tool_use blocks', () => {
		const msg = classifyClaudeMessage({
			type: 'assistant',
			message: {
				stop_reason: null,
				content: [
					{ type: 'text', text: 'hello' },
					{ type: 'tool_use', name: 'Bash', input: { command: 'ls' } },
				],
			},
		});
		expect(msg.type).toBe('assistant');
		if (msg.type !== 'assistant') throw new Error('expected assistant');
		expect(msg.message?.stop_reason).toBeNull();
		expect(msg.message?.content).toEqual([
			{ type: 'text', text: 'hello', name: undefined, input: undefined },
			{ type: 'tool_use', text: undefined, name: 'Bash', input: { command: 'ls' } },
		]);
	});

	it('yields a null body when the assistant message is not an object', () => {
		expect(classifyClaudeMessage({ type: 'assistant', message: 'oops' })).toEqual({ type: 'assistant', message: null });
	});

	it('classifies a permission prompt and a question', () => {
		expect(classifyClaudeMessage(writePrompt)).toMatchObject({ type: 'permission_request', request: { tool: 'Write' } });
		expect(classifyClaudeMessage(askPrompt)).toMatchObject({ type: 'question_request', question: { questions: [{ question: 'Which DB?' }] } });
	});

	it('classifies a control request it does not implement, so it can be refused', () => {
		expect(classifyClaudeMessage({ type: 'control_request', request_id: 'h-1', request: { subtype: 'hook_callback' } }))
			.toEqual({ type: 'control_request_unsupported', requestId: 'h-1', subtype: 'hook_callback' });
	});

	it('classifies the interrupt\'s cancel and acknowledgement', () => {
		expect(classifyClaudeMessage({ type: 'control_cancel_request', request_id: 'beca2ea1' }))
			.toEqual({ type: 'control_cancel', requestId: 'beca2ea1' });
		expect(classifyClaudeMessage({
			type: 'control_response',
			response: { subtype: 'success', request_id: 'probe-interrupt-1', response: { still_queued: [] } },
		})).toEqual({ type: 'control_response', requestId: 'probe-interrupt-1', ok: true, response: { still_queued: [] } });
		expect(classifyClaudeMessage({
			type: 'control_response', response: { subtype: 'error', request_id: 'i', error: 'busy' },
		})).toEqual({ type: 'control_response', requestId: 'i', ok: false, error: 'busy' });
	});

	it('collects the tool calls a user record settles', () => {
		expect(classifyClaudeMessage({
			type: 'user',
			message: { role: 'user', content: [{ tool_use_id: 'toolu_01L', type: 'tool_result', content: 'ok' }] },
		})).toEqual({ type: 'user', toolResults: [{ id: 'toolu_01L', text: 'ok' }] });
		expect(classifyClaudeMessage({
			type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] },
		})).toEqual({ type: 'user', toolResults: [], interrupted: true });
	});

	// The shapes below are the real CLI's (2.1.358), shortened.
	it('says that a turn failed, and why', () => {
		const failure = (fields: object) => {
			const msg = classifyClaudeMessage({ type: 'result', ...fields });
			return msg.type === 'result' ? msg.failure : undefined;
		};
		expect(failure({ subtype: 'success', is_error: false, result: 'done' })).toBeUndefined();
		// The API refused the call: an error whose subtype still says success.
		expect(failure({ subtype: 'success', is_error: true, terminal_reason: 'api_error', result: 'There\'s an issue with the selected model.' }))
			.toEqual({ reason: 'There\'s an issue with the selected model.', stopped: false });
		expect(failure({ subtype: 'error_max_turns', is_error: true, errors: ['Reached maximum number of turns (3)'] }))
			.toEqual({ reason: 'Reached maximum number of turns (3)', stopped: false });
		expect(failure({ subtype: 'error_during_execution', is_error: true })).toEqual({ reason: 'error during execution', stopped: false });
		expect(failure({ subtype: 'success', is_error: true })).toEqual({ reason: '', stopped: false });
	});

	it('knows a turn the user stopped from one that failed', () => {
		const msg = classifyClaudeMessage({
			type: 'result', subtype: 'error_during_execution', is_error: true, terminal_reason: 'aborted_tools',
			errors: ['[ede_diagnostic] result_type=user last_content_type=n/a stop_reason=tool_use'],
		});
		expect(msg).toMatchObject({ type: 'result', failure: { reason: 'error during execution', stopped: true } });
	});

	it('keeps which message a record belongs to, and whether a subagent wrote it', () => {
		const record = { type: 'assistant', message: { id: 'msg_1', content: [{ type: 'text', text: 'hi' }] } };
		expect(classifyClaudeMessage(record)).toMatchObject({ type: 'assistant', message: { id: 'msg_1' } });
		expect(classifyClaudeMessage({ ...record, parent_tool_use_id: null })).not.toHaveProperty('parentToolUseId');
		expect(classifyClaudeMessage({ ...record, parent_tool_use_id: 'toolu_1' })).toMatchObject({ parentToolUseId: 'toolu_1' });
	});

	it('shows a seeded prompt (a terminal conversation opened as a chat) and never a CLI line\'s text', () => {
		expect(classifyClaudeMessage({
			type: 'user', beagleterm_seed: true, message: { role: 'user', content: 'Remember AUBERGINE-42' },
		})).toEqual({ type: 'user', toolResults: [], seededText: 'Remember AUBERGINE-42' });
		expect(classifyClaudeMessage({
			type: 'user', beagleterm_seed: true,
			message: { role: 'user', content: [{ type: 'text', text: 'a' }, { type: 'text', text: 'b' }] },
		})).toEqual({ type: 'user', toolResults: [], seededText: 'a\nb' });
		// A seeded tool result settles its call like any other and is not a prompt.
		expect(classifyClaudeMessage({
			type: 'user', beagleterm_seed: true,
			message: { role: 'user', content: [{ tool_use_id: 'toolu_9', type: 'tool_result', content: 'ok' }] },
		})).toEqual({ type: 'user', toolResults: [{ id: 'toolu_9', text: 'ok' }] });
	});

	it('takes the notice of a stop in a seeded conversation for that, not for the user\'s words', () => {
		expect(classifyClaudeMessage({
			type: 'user', beagleterm_seed: true,
			message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] },
		})).toEqual({ type: 'user', toolResults: [], interrupted: true, seeded: true });
	});

	it('classifies a result message with usage and cost', () => {
		const msg = classifyClaudeMessage({
			type: 'result',
			total_cost_usd: 0.42,
			usage: { input_tokens: 10, output_tokens: 20 },
		});
		expect(msg).toEqual({
			type: 'result',
			total_cost_usd: 0.42,
			usage: { input_tokens: 10, output_tokens: 20 },
		});
	});

	it.each([
		['null', null],
		['undefined', undefined],
		['a string', 'oops'],
		['a number', 42],
		['an array', [1, 2, 3]],
		['an object without type', { foo: 'bar' }],
		['an unrecognized type', { type: 'stream_event', delta: 'x' }],
		['a control request with no id', { type: 'control_request', request: { subtype: 'interrupt' } }],
		['the invented legacy shape', { type: 'assistant:control_request', tool: 'Edit' }],
	])('classifies malformed payload (%s) as unknown without throwing', (_label, raw) => {
		expect(classifyClaudeMessage(raw)).toEqual({ type: 'unknown', raw });
	});
});

describe('session controls', () => {
	// The shape `initialize` answers with on 2.1.331, trimmed.
	const init = {
		commands: [{ name: 'compact', description: 'Compact', argumentHint: '<instructions>' }, { name: 'clear' }, { description: 'nameless' }],
		models: [
			{ value: 'default', resolvedModel: 'claude-opus-5-5', displayName: 'Default (recommended)', supportsEffort: true,
				supportedEffortLevels: ['low', 'high'], supportsAutoMode: true },
			{ value: 'opus', resolvedModel: 'claude-opus-5-5', displayName: 'Opus 5.5', supportsEffort: true, supportedEffortLevels: ['low'] },
			{ value: 'haiku', resolvedModel: 'claude-haiku-5-5', displayName: 'Haiku', supportsEffort: false, supportedEffortLevels: ['low'] },
		],
		current_permission_mode: 'default',
	};

	it('reads the commands, the models with their effort levels, and the mode from initialize', () => {
		const c = parseInitializeResponse(init)!;
		expect(c.commands.map((x) => x.name)).toEqual(['compact', 'clear']);
		expect(c.commands[0].argumentHint).toBe('<instructions>');
		expect(c.models.map((m) => [m.value, m.effortLevels, m.supportsAutoMode])).toEqual([
			['default', ['low', 'high'], true], ['opus', ['low'], false], ['haiku', [], false],
		]);
		expect(c.permissionMode).toBe('default');
		expect(parseInitializeResponse({ still_queued: [] })).toBeNull();
		expect(parseInitializeResponse(undefined)).toBeNull();
	});

	it('names the running model by the choice that was made, else the first that resolves to it', () => {
		const { models } = parseInitializeResponse(init)!;
		expect(currentModelChoice(models, 'claude-opus-5-5', null)?.value).toBe('default');
		expect(currentModelChoice(models, 'claude-opus-5-5', 'opus')?.value).toBe('opus');
		// A choice the CLI is no longer running is not what the picker shows.
		expect(currentModelChoice(models, 'claude-haiku-5-5', 'opus')?.value).toBe('haiku');
		expect(currentModelChoice(models, 'something-else', null)).toBeNull();
	});

	it('reads the effective effort level, and none', () => {
		expect(parseEffortSetting({ effective: { effortLevel: 'high' } })).toBe('high');
		expect(parseEffortSetting({ effective: {} })).toBeNull();
	});

	it('answers locally only what the CLI mode still asks, and lets a plan exit reach the user', () => {
		expect(autoModeForCliMode('bypassPermissions')).toBe('dangerously-skip');
		// What it still asks about is outside the working folder: not covered by "accept edits".
		expect(autoModeForCliMode('acceptEdits')).toBe('default');
		expect(autoModeForCliMode('plan')).toBe('default');
		expect(autoModeForCliMode('auto')).toBe('default');
	});

	it('builds the requests the CLI takes', () => {
		expect(JSON.parse(buildSetModelRequest('r', 'opus'))).toEqual(
			{ type: 'control_request', request_id: 'r', request: { subtype: 'set_model', model: 'opus' } });
		expect(JSON.parse(buildSetPermissionModeRequest('r', 'plan')).request).toEqual({ subtype: 'set_permission_mode', mode: 'plan' });
		expect(JSON.parse(buildSetEffortRequest('r', null)).request).toEqual(
			{ subtype: 'apply_flag_settings', settings: { effortLevel: null } });
		expect(JSON.parse(buildInitializeRequest('r')).request).toEqual({ subtype: 'initialize' });
	});

	it('keeps the permission mode a status record reports', () => {
		expect(classifyClaudeMessage({ type: 'system', subtype: 'status', permissionMode: 'plan' }))
			.toEqual({ type: 'system', subtype: 'status', model: undefined, permissionMode: 'plan' });
	});

	it('keeps the compaction status and the boundary metadata', () => {
		expect(classifyClaudeMessage({ type: 'system', subtype: 'status', status: 'compacting' }))
			.toEqual({ type: 'system', subtype: 'status', model: undefined, status: 'compacting' });
		expect(classifyClaudeMessage({ type: 'system', subtype: 'compact_boundary', compact_metadata: { trigger: 'manual', pre_tokens: 9 } }))
			.toEqual({ type: 'system', subtype: 'compact_boundary', model: undefined, compactMetadata: { trigger: 'manual', pre_tokens: 9 } });
	});
});
