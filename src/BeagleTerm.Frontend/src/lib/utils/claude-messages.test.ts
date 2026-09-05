import { describe, it, expect } from 'vitest';
import {
	parsePermissionRequest,
	parseUserQuestion,
	shouldAutoApprove,
	detectPermissionMode,
	buildPermissionResponse,
	buildQuestionResponse,
	classifyClaudeMessage,
} from './claude-messages';
import type { ClaudePermissionRequest } from './claude-messages';

describe('parsePermissionRequest', () => {
	it('extracts a full permission request', () => {
		const msg = {
			type: 'assistant:control_request',
			tool: 'Edit',
			path: '/path/to/file.ts',
			description: 'Edit file to fix bug',
		};
		expect(parsePermissionRequest(msg)).toEqual({
			tool: 'Edit',
			path: '/path/to/file.ts',
			description: 'Edit file to fix bug',
		});
	});

	it('extracts request with only tool name', () => {
		const msg = { type: 'assistant:control_request', tool: 'Bash' };
		expect(parsePermissionRequest(msg)).toEqual({
			tool: 'Bash',
			path: undefined,
			description: undefined,
		});
	});

	it('returns null for non-permission messages', () => {
		expect(parsePermissionRequest({ type: 'assistant' })).toBeNull();
		expect(parsePermissionRequest({ type: 'system' })).toBeNull();
		expect(parsePermissionRequest({ type: 'result' })).toBeNull();
	});

	it('returns null when tool is missing', () => {
		expect(parsePermissionRequest({ type: 'assistant:control_request' })).toBeNull();
	});

	it('returns null when tool is empty string', () => {
		expect(parsePermissionRequest({ type: 'assistant:control_request', tool: '' })).toBeNull();
	});

	it('returns null when tool is not a string', () => {
		expect(parsePermissionRequest({ type: 'assistant:control_request', tool: 42 })).toBeNull();
	});

	it('ignores non-string path and description', () => {
		const msg = {
			type: 'assistant:control_request',
			tool: 'Read',
			path: 123,
			description: true,
		};
		expect(parsePermissionRequest(msg)).toEqual({
			tool: 'Read',
			path: undefined,
			description: undefined,
		});
	});
});

describe('parseUserQuestion', () => {
	it('extracts a question', () => {
		const msg = {
			type: 'assistant:ask_user_question',
			question: 'What database should I use?',
		};
		expect(parseUserQuestion(msg)).toEqual({
			question: 'What database should I use?',
		});
	});

	it('returns null for non-question messages', () => {
		expect(parseUserQuestion({ type: 'assistant' })).toBeNull();
		expect(parseUserQuestion({ type: 'system' })).toBeNull();
	});

	it('returns null when question is missing', () => {
		expect(parseUserQuestion({ type: 'assistant:ask_user_question' })).toBeNull();
	});

	it('returns null when question is empty', () => {
		expect(parseUserQuestion({ type: 'assistant:ask_user_question', question: '' })).toBeNull();
	});

	it('returns null when question is not a string', () => {
		expect(parseUserQuestion({ type: 'assistant:ask_user_question', question: 42 })).toBeNull();
	});
});

describe('shouldAutoApprove', () => {
	const editReq: ClaudePermissionRequest = { tool: 'Edit' };
	const writeReq: ClaudePermissionRequest = { tool: 'Write' };
	const multiEditReq: ClaudePermissionRequest = { tool: 'MultiEdit' };
	const bashReq: ClaudePermissionRequest = { tool: 'Bash' };
	const readReq: ClaudePermissionRequest = { tool: 'Read' };

	it('dangerously-skip auto-approves everything', () => {
		expect(shouldAutoApprove(editReq, 'dangerously-skip')).toBe(true);
		expect(shouldAutoApprove(bashReq, 'dangerously-skip')).toBe(true);
		expect(shouldAutoApprove(readReq, 'dangerously-skip')).toBe(true);
	});

	it('plan mode denies everything', () => {
		expect(shouldAutoApprove(editReq, 'plan')).toBe(false);
		expect(shouldAutoApprove(bashReq, 'plan')).toBe(false);
	});

	it('acceptEdits auto-approves Edit, Write, MultiEdit', () => {
		expect(shouldAutoApprove(editReq, 'acceptEdits')).toBe(true);
		expect(shouldAutoApprove(writeReq, 'acceptEdits')).toBe(true);
		expect(shouldAutoApprove(multiEditReq, 'acceptEdits')).toBe(true);
	});

	it('acceptEdits prompts for non-edit tools', () => {
		expect(shouldAutoApprove(bashReq, 'acceptEdits')).toBeNull();
		expect(shouldAutoApprove(readReq, 'acceptEdits')).toBeNull();
	});

	it('default mode always prompts', () => {
		expect(shouldAutoApprove(editReq, 'default')).toBeNull();
		expect(shouldAutoApprove(bashReq, 'default')).toBeNull();
	});
});

describe('detectPermissionMode', () => {
	it('detects dangerously-skip from args', () => {
		expect(detectPermissionMode(['--dangerously-skip-permissions'])).toBe('dangerously-skip');
	});

	it('detects plan mode', () => {
		expect(detectPermissionMode(['--plan'])).toBe('plan');
	});

	it('detects acceptEdits from --allowedTools', () => {
		expect(detectPermissionMode(['--allowedTools', 'Edit,Write'])).toBe('acceptEdits');
	});

	it('returns default when no special flags', () => {
		expect(detectPermissionMode([])).toBe('default');
		expect(detectPermissionMode(['-p', 'hello'])).toBe('default');
	});

	it('dangerously-skip takes precedence over plan', () => {
		expect(detectPermissionMode(['--dangerously-skip-permissions', '--plan'])).toBe('dangerously-skip');
	});
});

describe('buildPermissionResponse', () => {
	it('builds an approve response', () => {
		const json = buildPermissionResponse(true);
		expect(JSON.parse(json)).toEqual({ type: 'control_response', allowed: true });
	});

	it('builds a deny response', () => {
		const json = buildPermissionResponse(false);
		expect(JSON.parse(json)).toEqual({ type: 'control_response', allowed: false });
	});
});

describe('buildQuestionResponse', () => {
	it('builds a response with user text', () => {
		const json = buildQuestionResponse('PostgreSQL');
		expect(JSON.parse(json)).toEqual({ type: 'user_response', response: 'PostgreSQL' });
	});

	it('handles empty response', () => {
		const json = buildQuestionResponse('');
		expect(JSON.parse(json)).toEqual({ type: 'user_response', response: '' });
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
		expect(msg.message).not.toBeNull();
		expect(msg.message?.stop_reason).toBeNull();
		expect(msg.message?.content).toEqual([
			{ type: 'text', text: 'hello', name: undefined, input: undefined },
			{ type: 'tool_use', text: undefined, name: 'Bash', input: { command: 'ls' } },
		]);
	});

	it('yields a null body when the assistant message is not an object', () => {
		const msg = classifyClaudeMessage({ type: 'assistant', message: 'oops' });
		expect(msg).toEqual({ type: 'assistant', message: null });
	});

	it('yields an empty content array when content is not an array', () => {
		const msg = classifyClaudeMessage({ type: 'assistant', message: { content: 'nope' } });
		if (msg.type !== 'assistant') throw new Error('expected assistant');
		expect(msg.message?.content).toEqual([]);
	});

	it('classifies a control request, extracting the permission request', () => {
		const msg = classifyClaudeMessage({ type: 'assistant:control_request', tool: 'Edit', path: '/a.ts' });
		expect(msg).toEqual({
			type: 'assistant:control_request',
			request: { tool: 'Edit', path: '/a.ts', description: undefined },
		});
	});

	it('classifies a control request with no tool as a null request', () => {
		const msg = classifyClaudeMessage({ type: 'assistant:control_request' });
		expect(msg).toEqual({ type: 'assistant:control_request', request: null });
	});

	it('classifies an ask_user_question, extracting the question', () => {
		const msg = classifyClaudeMessage({ type: 'assistant:ask_user_question', question: 'Which DB?' });
		expect(msg).toEqual({
			type: 'assistant:ask_user_question',
			question: { question: 'Which DB?' },
		});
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

	it('drops non-numeric cost/usage on a result message', () => {
		const msg = classifyClaudeMessage({ type: 'result', total_cost_usd: 'free', usage: 'none' });
		expect(msg).toEqual({ type: 'result', total_cost_usd: undefined, usage: undefined });
	});

	it.each([
		['null', null],
		['undefined', undefined],
		['a string', 'oops'],
		['a number', 42],
		['an array', [1, 2, 3]],
		['an object without type', { foo: 'bar' }],
		['an unrecognized type', { type: 'stream_event', delta: 'x' }],
	])('classifies malformed payload (%s) as unknown without throwing', (_label, raw) => {
		const msg = classifyClaudeMessage(raw);
		expect(msg).toEqual({ type: 'unknown', raw });
	});
});
