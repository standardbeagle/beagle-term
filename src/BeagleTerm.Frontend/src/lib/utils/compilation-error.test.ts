import { describe, it, expect } from 'vitest';
import {
	extractCompilationErrorData,
	getErrorMessage,
	formatLocation,
	getErrorIcon,
} from './compilation-error';

describe('getErrorMessage', () => {
	describe('errorMessage field extraction', () => {
		it('extracts errorMessage string', () => {
			const data = { errorMessage: 'syntax error' };
			expect(getErrorMessage(data)).toBe('syntax error');
		});

		it('extracts empty errorMessage', () => {
			const data = { errorMessage: '' };
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when errorMessage is missing', () => {
			const data = {};
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when errorMessage is explicitly undefined', () => {
			const data = { errorMessage: undefined };
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when errorMessage is null', () => {
			const data = { errorMessage: null };
			expect(getErrorMessage(data)).toBe('');
		});
	});

	describe('message field fallback', () => {
		it('extracts message when errorMessage is missing', () => {
			const data = { message: 'unexpected token' };
			expect(getErrorMessage(data)).toBe('unexpected token');
		});

		it('extracts message when errorMessage is null', () => {
			const data = { errorMessage: null, message: 'type error' };
			expect(getErrorMessage(data)).toBe('type error');
		});

		it('prioritizes errorMessage over message', () => {
			const data = { errorMessage: 'first error', message: 'second error' };
			expect(getErrorMessage(data)).toBe('first error');
		});

		it('returns empty string when message is empty', () => {
			const data = { message: '' };
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when message is undefined', () => {
			const data = { message: undefined };
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when message is null', () => {
			const data = { message: null };
			expect(getErrorMessage(data)).toBe('');
		});
	});

	describe('both fields missing', () => {
		it('returns empty string for empty object', () => {
			const data = {};
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when both are null', () => {
			const data = { errorMessage: null, message: null };
			expect(getErrorMessage(data)).toBe('');
		});

		it('returns empty string when both are undefined', () => {
			const data = { errorMessage: undefined, message: undefined };
			expect(getErrorMessage(data)).toBe('');
		});
	});

	describe('real-world error messages', () => {
		it('handles TypeScript error message', () => {
			const data = { errorMessage: "Type 'string' is not assignable to type 'number'" };
			expect(getErrorMessage(data)).toBe("Type 'string' is not assignable to type 'number'");
		});

		it('handles ESLint error message', () => {
			const data = { message: 'Unexpected console statement' };
			expect(getErrorMessage(data)).toBe('Unexpected console statement');
		});

		it('handles multi-line error message', () => {
			const data = { errorMessage: 'error TS2304: Cannot find name \'foo\'' };
			expect(getErrorMessage(data)).toBe('error TS2304: Cannot find name \'foo\'');
		});

		it('handles error message with newlines', () => {
			const data = { errorMessage: 'line 1\nline 2' };
			expect(getErrorMessage(data)).toBe('line 1\nline 2');
		});
	});
});

describe('formatLocation', () => {
	describe('file only', () => {
		it('returns just file path when line is undefined', () => {
			expect(formatLocation('src/main.ts')).toBe('src/main.ts');
		});

		it('returns just file path when line is omitted', () => {
			expect(formatLocation('src/main.ts', undefined)).toBe('src/main.ts');
		});

		it('handles relative file paths', () => {
			expect(formatLocation('./index.js')).toBe('./index.js');
		});

		it('handles absolute file paths', () => {
			expect(formatLocation('/home/user/project/app.ts')).toBe('/home/user/project/app.ts');
		});

		it('handles Windows-style paths', () => {
			expect(formatLocation('C:\\Projects\\app\\main.ts')).toBe('C:\\Projects\\app\\main.ts');
		});
	});

	describe('file and line', () => {
		it('formats file with line number', () => {
			expect(formatLocation('src/main.ts', 42)).toBe('src/main.ts:42');
		});

		it('handles line 0', () => {
			expect(formatLocation('index.js', 0)).toBe('index.js:0');
		});

		it('handles large line numbers', () => {
			expect(formatLocation('app.ts', 9999)).toBe('app.ts:9999');
		});
	});

	describe('file, line, and column', () => {
		it('formats file with line and column', () => {
			expect(formatLocation('src/main.ts', 42, 7)).toBe('src/main.ts:42:7');
		});

		it('handles column 0', () => {
			expect(formatLocation('index.js', 1, 0)).toBe('index.js:1:0');
		});

		it('handles large column numbers', () => {
			expect(formatLocation('app.ts', 100, 200)).toBe('app.ts:100:200');
		});
	});

	describe('edge cases', () => {
		it('returns undefined when file is empty string', () => {
			expect(formatLocation('')).toBe(undefined);
		});

		it('returns undefined when file is undefined', () => {
			expect(formatLocation(undefined)).toBe(undefined);
		});

		it('ignores line and column when file is missing', () => {
			expect(formatLocation(undefined, 42, 7)).toBe(undefined);
		});

		it('ignores column when line is undefined', () => {
			expect(formatLocation('file.ts', undefined, 7)).toBe('file.ts');
		});

		it('handles negative line numbers', () => {
			expect(formatLocation('file.ts', -1)).toBe('file.ts:-1');
		});

		it('handles negative column numbers', () => {
			expect(formatLocation('file.ts', 1, -1)).toBe('file.ts:1:-1');
		});
	});

	describe('real-world file paths', () => {
		it('handles TypeScript file', () => {
			expect(formatLocation('src/components/Button.svelte', 15, 3)).toBe('src/components/Button.svelte:15:3');
		});

		it('handles deeply nested path', () => {
			expect(formatLocation('packages/ui/src/components/forms/Input.tsx', 123, 45))
				.toBe('packages/ui/src/components/forms/Input.tsx:123:45');
		});

		it('handles file with spaces', () => {
			expect(formatLocation('src/my file.ts', 10)).toBe('src/my file.ts:10');
		});

		it('handles file with special characters', () => {
			expect(formatLocation('src/file[1].ts', 5, 2)).toBe('src/file[1].ts:5:2');
		});
	});
});

describe('extractCompilationErrorData', () => {
	describe('file field extraction', () => {
		it('extracts file string', () => {
			const data = { file: 'src/main.ts' };
			const result = extractCompilationErrorData(data);
			expect(result.file).toBe('src/main.ts');
		});

		it('returns undefined when file is missing', () => {
			const data = {};
			const result = extractCompilationErrorData(data);
			expect(result.file).toBeUndefined();
		});

		it('returns undefined when file is explicitly undefined', () => {
			const data = { file: undefined };
			const result = extractCompilationErrorData(data);
			expect(result.file).toBeUndefined();
		});

		it('returns empty string for empty file', () => {
			const data = { file: '' };
			const result = extractCompilationErrorData(data);
			expect(result.file).toBe('');
		});
	});

	describe('line field extraction', () => {
		it('extracts line number', () => {
			const data = { line: 42 };
			const result = extractCompilationErrorData(data);
			expect(result.line).toBe(42);
		});

		it('extracts line 0', () => {
			const data = { line: 0 };
			const result = extractCompilationErrorData(data);
			expect(result.line).toBe(0);
		});

		it('returns undefined when line is missing', () => {
			const data = {};
			const result = extractCompilationErrorData(data);
			expect(result.line).toBeUndefined();
		});

		it('returns undefined when line is explicitly undefined', () => {
			const data = { line: undefined };
			const result = extractCompilationErrorData(data);
			expect(result.line).toBeUndefined();
		});

		it('handles negative line numbers', () => {
			const data = { line: -1 };
			const result = extractCompilationErrorData(data);
			expect(result.line).toBe(-1);
		});
	});

	describe('column field extraction', () => {
		it('extracts column number', () => {
			const data = { column: 7 };
			const result = extractCompilationErrorData(data);
			expect(result.column).toBe(7);
		});

		it('extracts column 0', () => {
			const data = { column: 0 };
			const result = extractCompilationErrorData(data);
			expect(result.column).toBe(0);
		});

		it('returns undefined when column is missing', () => {
			const data = {};
			const result = extractCompilationErrorData(data);
			expect(result.column).toBeUndefined();
		});

		it('returns undefined when column is explicitly undefined', () => {
			const data = { column: undefined };
			const result = extractCompilationErrorData(data);
			expect(result.column).toBeUndefined();
		});
	});

	describe('code field extraction', () => {
		it('extracts error code string', () => {
			const data = { code: 'TS2304' };
			const result = extractCompilationErrorData(data);
			expect(result.code).toBe('TS2304');
		});

		it('extracts ESLint rule code', () => {
			const data = { code: 'no-console' };
			const result = extractCompilationErrorData(data);
			expect(result.code).toBe('no-console');
		});

		it('returns undefined when code is missing', () => {
			const data = {};
			const result = extractCompilationErrorData(data);
			expect(result.code).toBeUndefined();
		});

		it('returns undefined when code is explicitly undefined', () => {
			const data = { code: undefined };
			const result = extractCompilationErrorData(data);
			expect(result.code).toBeUndefined();
		});

		it('returns empty string for empty code', () => {
			const data = { code: '' };
			const result = extractCompilationErrorData(data);
			expect(result.code).toBe('');
		});
	});

	describe('errorMessage extraction via getErrorMessage', () => {
		it('extracts errorMessage', () => {
			const data = { errorMessage: 'test error' };
			const result = extractCompilationErrorData(data);
			expect(result.errorMessage).toBe('test error');
		});

		it('falls back to message field', () => {
			const data = { message: 'fallback message' };
			const result = extractCompilationErrorData(data);
			expect(result.errorMessage).toBe('fallback message');
		});

		it('prioritizes errorMessage over message', () => {
			const data = { errorMessage: 'primary', message: 'fallback' };
			const result = extractCompilationErrorData(data);
			expect(result.errorMessage).toBe('primary');
		});

		it('returns empty string when both are missing', () => {
			const data = {};
			const result = extractCompilationErrorData(data);
			expect(result.errorMessage).toBe('');
		});
	});

	describe('complete data extraction', () => {
		it('extracts all fields from complete data', () => {
			const data = {
				file: 'src/app.ts',
				line: 42,
				column: 7,
				code: 'TS2322',
				errorMessage: 'Type error',
			};
			const result = extractCompilationErrorData(data);
			expect(result).toEqual({
				file: 'src/app.ts',
				line: 42,
				column: 7,
				code: 'TS2322',
				errorMessage: 'Type error',
			});
		});

		it('handles data with file and message only', () => {
			const data = {
				file: 'index.js',
				message: 'Unexpected token',
			};
			const result = extractCompilationErrorData(data);
			expect(result).toEqual({
				file: 'index.js',
				line: undefined,
				column: undefined,
				code: undefined,
				errorMessage: 'Unexpected token',
			});
		});

		it('handles data with line and column only', () => {
			const data = {
				line: 10,
				column: 5,
				errorMessage: 'Syntax error',
			};
			const result = extractCompilationErrorData(data);
			expect(result).toEqual({
				file: undefined,
				line: 10,
				column: 5,
				code: undefined,
				errorMessage: 'Syntax error',
			});
		});

		it('handles empty object', () => {
			const data = {};
			const result = extractCompilationErrorData(data);
			expect(result).toEqual({
				file: undefined,
				line: undefined,
				column: undefined,
				code: undefined,
				errorMessage: '',
			});
		});
	});

	describe('edge cases', () => {
		it('handles extra unknown fields', () => {
			const data = {
				file: 'test.ts',
				line: 1,
				column: 2,
				code: 'E001',
				errorMessage: 'error',
				extraField: 'ignored',
				anotherField: 123,
			};
			const result = extractCompilationErrorData(data);
			expect(result.file).toBe('test.ts');
			expect(result.line).toBe(1);
			expect(result.column).toBe(2);
			expect(result.code).toBe('E001');
			expect(result.errorMessage).toBe('error');
		});

		it('handles file as non-string', () => {
			const data = { file: 123 as unknown };
			const result = extractCompilationErrorData(data);
			expect(result.file).toBe(123);
		});

		it('handles line as string number', () => {
			const data = { line: '42' as unknown };
			const result = extractCompilationErrorData(data);
			expect(result.line).toBe('42');
		});

		it('handles column as string number', () => {
			const data = { column: '7' as unknown };
			const result = extractCompilationErrorData(data);
			expect(result.column).toBe('7');
		});
	});
});

describe('getErrorIcon', () => {
	it('returns X mark character', () => {
		expect(getErrorIcon()).toBe('\u2717');
	});

	it('returns consistent value across calls', () => {
		const icon1 = getErrorIcon();
		const icon2 = getErrorIcon();
		expect(icon1).toBe(icon2);
	});

	it('returns non-empty string', () => {
		expect(getErrorIcon().length).toBeGreaterThan(0);
	});
});

describe('integration scenarios', () => {
	it('processes TypeScript compilation error', () => {
		const data = {
			file: 'src/main.ts',
			line: 42,
			column: 7,
			code: 'TS2322',
			errorMessage: "Type 'string' is not assignable to type 'number'",
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.file).toBe('src/main.ts');
		expect(extracted.line).toBe(42);
		expect(extracted.column).toBe(7);
		expect(extracted.code).toBe('TS2322');
		expect(extracted.errorMessage).toBe("Type 'string' is not assignable to type 'number'");
		expect(formatLocation(extracted.file, extracted.line, extracted.column)).toBe('src/main.ts:42:7');
	});

	it('processes ESLint error with message field', () => {
		const data = {
			file: 'src/index.js',
			line: 10,
			column: 3,
			code: 'no-console',
			message: 'Unexpected console statement',
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.errorMessage).toBe('Unexpected console statement');
		expect(formatLocation(extracted.file, extracted.line, extracted.column)).toBe('src/index.js:10:3');
	});

	it('processes error with file only', () => {
		const data = {
			file: 'src/app.ts',
			errorMessage: 'Module not found',
		};
		const extracted = extractCompilationErrorData(data);
		expect(formatLocation(extracted.file)).toBe('src/app.ts');
		expect(extracted.errorMessage).toBe('Module not found');
	});

	it('processes error with location only', () => {
		const data = {
			line: 100,
			column: 50,
			errorMessage: 'Unexpected token',
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.file).toBeUndefined();
		expect(formatLocation(extracted.file, extracted.line, extracted.column)).toBe(undefined);
	});

	it('processes error with code only', () => {
		const data = {
			code: 'E0001',
			message: 'Generic error',
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.code).toBe('E0001');
		expect(extracted.errorMessage).toBe('Generic error');
	});

	it('processes empty data as error with no details', () => {
		const data = {};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.file).toBeUndefined();
		expect(extracted.line).toBeUndefined();
		expect(extracted.column).toBeUndefined();
		expect(extracted.code).toBeUndefined();
		expect(extracted.errorMessage).toBe('');
	});

	it('processes multiple independent errors', () => {
		const error1 = { file: 'a.ts', line: 1, errorMessage: 'error A' };
		const error2 = { file: 'b.ts', line: 2, errorMessage: 'error B' };
		const extracted1 = extractCompilationErrorData(error1);
		const extracted2 = extractCompilationErrorData(error2);
		expect(extracted1.errorMessage).toBe('error A');
		expect(extracted2.errorMessage).toBe('error B');
		expect(formatLocation(extracted1.file, extracted1.line)).toBe('a.ts:1');
		expect(formatLocation(extracted2.file, extracted2.line)).toBe('b.ts:2');
	});

	it('handles webpack-style error with message field', () => {
		const data = {
			moduleName: './src/index.js',
			loc: '10:5',
			message: 'Module parse failed',
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.errorMessage).toBe('Module parse failed');
		expect(extracted.file).toBeUndefined();
		expect(extracted.code).toBeUndefined();
	});

	it('handles rollup-style error with code field', () => {
		const data = {
			code: 'PLUGIN_ERROR',
			id: 'virtual-module',
			message: 'Plugin failed',
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.code).toBe('PLUGIN_ERROR');
		expect(extracted.errorMessage).toBe('Plugin failed');
	});

	it('handles babel-style error with reason field ignored', () => {
		const data = {
			file: 'code.js',
			line: 5,
			column: 12,
			message: 'Unexpected token',
			reason: 'This field is ignored',
		};
		const extracted = extractCompilationErrorData(data);
		expect(extracted.errorMessage).toBe('Unexpected token');
		expect(formatLocation(extracted.file, extracted.line, extracted.column)).toBe('code.js:5:12');
	});
});
