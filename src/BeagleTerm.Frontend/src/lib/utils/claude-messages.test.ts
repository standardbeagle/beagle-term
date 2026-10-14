import { describe, it, expect } from 'vitest';
import {
	parsePermissionRequest,
	parseUserQuestion,
	shouldAutoApprove,
	detectPermissionMode,
	buildPermissionResponse,
	buildQuestionResponse,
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

describe('parsePermissionRequest', () => {
	it('extracts the tool, its path, the request id and the proposed input', () => {
		expect(parsePermissionRequest(writePrompt)).toEqual({
			tool: 'Write',
			path: 'C:\\work\\probe-one.txt',
			description: 'probe-one.txt',
			requestId: 'a2b50a95',
			input: { file_path: 'C:\\work\\probe-one.txt', content: 'one' },
			toolUseId: 'toolu_01L',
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
			questions: ['Which DB?'],
			toolUseId: 'toolu_q',
		});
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
		expect(JSON.parse(buildPermissionResponse(request, true))).toEqual({
			type: 'control_response',
			response: {
				subtype: 'success',
				request_id: 'a2b50a95',
				response: { behavior: 'allow', updatedInput: { file_path: 'C:\\work\\probe-one.txt', content: 'one' } },
			},
		});
	});

	it('denies with a reason', () => {
		const sent = JSON.parse(buildPermissionResponse(request, false));
		expect(sent.response.request_id).toBe('a2b50a95');
		expect(sent.response.response.behavior).toBe('deny');
		expect(sent.response.response.message).toMatch(/denied/);
	});

	it('answers a question by allowing it with answers keyed by question text', () => {
		const question = parseUserQuestion(askPrompt)!;
		const sent = JSON.parse(buildQuestionResponse(question, 'pg'));
		expect(sent.response).toEqual({
			subtype: 'success',
			request_id: 'q-1',
			response: { behavior: 'allow', updatedInput: { ...askPrompt.request.input, answers: { 'Which DB?': 'pg' } } },
		});
	});

	it('denies a dismissed question rather than leaving the CLI waiting', () => {
		const question = parseUserQuestion(askPrompt)!;
		const sent = JSON.parse(buildQuestionResponse(question, '  '));
		expect(sent.response.response.behavior).toBe('deny');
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
		expect(classifyClaudeMessage(askPrompt)).toMatchObject({ type: 'question_request', question: { questions: ['Which DB?'] } });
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
		})).toEqual({ type: 'control_response', requestId: 'probe-interrupt-1', ok: true });
		expect(classifyClaudeMessage({
			type: 'control_response', response: { subtype: 'error', request_id: 'i', error: 'busy' },
		})).toEqual({ type: 'control_response', requestId: 'i', ok: false, error: 'busy' });
	});

	it('collects the tool calls a user record settles', () => {
		expect(classifyClaudeMessage({
			type: 'user',
			message: { role: 'user', content: [{ tool_use_id: 'toolu_01L', type: 'tool_result', content: 'ok' }] },
		})).toEqual({ type: 'user', toolResultIds: ['toolu_01L'] });
		expect(classifyClaudeMessage({
			type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] },
		})).toEqual({ type: 'user', toolResultIds: [] });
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
