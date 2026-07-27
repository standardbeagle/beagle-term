import { describe, it, expect } from 'vitest';
import {
	extractTestResultData,
	getTestResultTitle,
	getTestResultClass,
	getPassBarWidth,
	getFailBarWidth,
	getSkipBarWidth,
} from './test-result';

describe('extractTestResultData', () => {
	describe('passed field extraction', () => {
		it('extracts passed number', () => {
			const data = { passed: 10 };
			const result = extractTestResultData(data);
			expect(result.passed).toBe(10);
		});

		it('extracts zero passed', () => {
			const data = { passed: 0 };
			const result = extractTestResultData(data);
			expect(result.passed).toBe(0);
		});

		it('defaults to 0 when passed is missing', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.passed).toBe(0);
		});

		it('defaults to 0 when passed is undefined', () => {
			const data = { passed: undefined };
			const result = extractTestResultData(data);
			expect(result.passed).toBe(0);
		});

		it('defaults to 0 when passed is null', () => {
			const data = { passed: null };
			const result = extractTestResultData(data);
			expect(result.passed).toBe(0);
		});
	});

	describe('failed field extraction', () => {
		it('extracts failed number', () => {
			const data = { failed: 5 };
			const result = extractTestResultData(data);
			expect(result.failed).toBe(5);
		});

		it('extracts zero failed', () => {
			const data = { failed: 0 };
			const result = extractTestResultData(data);
			expect(result.failed).toBe(0);
		});

		it('defaults to 0 when failed is missing', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.failed).toBe(0);
		});

		it('defaults to 0 when failed is undefined', () => {
			const data = { failed: undefined };
			const result = extractTestResultData(data);
			expect(result.failed).toBe(0);
		});

		it('defaults to 0 when failed is null', () => {
			const data = { failed: null };
			const result = extractTestResultData(data);
			expect(result.failed).toBe(0);
		});
	});

	describe('skipped field extraction', () => {
		it('extracts skipped number', () => {
			const data = { skipped: 3 };
			const result = extractTestResultData(data);
			expect(result.skipped).toBe(3);
		});

		it('extracts zero skipped', () => {
			const data = { skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.skipped).toBe(0);
		});

		it('defaults to 0 when skipped is missing', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.skipped).toBe(0);
		});

		it('defaults to 0 when skipped is undefined', () => {
			const data = { skipped: undefined };
			const result = extractTestResultData(data);
			expect(result.skipped).toBe(0);
		});

		it('defaults to 0 when skipped is null', () => {
			const data = { skipped: null };
			const result = extractTestResultData(data);
			expect(result.skipped).toBe(0);
		});
	});

	describe('total calculation', () => {
		it('calculates total with all three types', () => {
			const data = { passed: 10, failed: 2, skipped: 1 };
			const result = extractTestResultData(data);
			expect(result.total).toBe(13);
		});

		it('calculates total with passed only', () => {
			const data = { passed: 10 };
			const result = extractTestResultData(data);
			expect(result.total).toBe(10);
		});

		it('calculates total with failed only', () => {
			const data = { failed: 5 };
			const result = extractTestResultData(data);
			expect(result.total).toBe(5);
		});

		it('calculates total with skipped only', () => {
			const data = { skipped: 3 };
			const result = extractTestResultData(data);
			expect(result.total).toBe(3);
		});

		it('returns 0 for empty object', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.total).toBe(0);
		});
	});

	describe('passPercent calculation', () => {
		it('calculates 100% for all passed', () => {
			const data = { passed: 10, failed: 0, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(100);
		});

		it('calculates 0% for all failed', () => {
			const data = { passed: 0, failed: 10, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(0);
		});

		it('calculates 50% for half passed', () => {
			const data = { passed: 5, failed: 5, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(50);
		});

		it('calculates percentage with skipped included in total', () => {
			const data = { passed: 7, failed: 2, skipped: 1 };
			const result = extractTestResultData(data);
			expect(result.total).toBe(10);
			expect(result.passPercent).toBe(70);
		});

		it('rounds to nearest integer', () => {
			const data = { passed: 1, failed: 2, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(33);
		});

		it('returns 0 when total is 0', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(0);
		});
	});

	describe('isSuccess calculation', () => {
		it('returns true when no failures', () => {
			const data = { passed: 10, failed: 0, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(true);
		});

		it('returns true when only passed', () => {
			const data = { passed: 10 };
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(true);
		});

		it('returns true with passed and skipped but no failures', () => {
			const data = { passed: 10, failed: 0, skipped: 2 };
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(true);
		});

		it('returns false when there are failures', () => {
			const data = { passed: 10, failed: 1, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(false);
		});

		it('returns false when only failed', () => {
			const data = { failed: 5 };
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(false);
		});

		it('returns false when failed with skipped', () => {
			const data = { passed: 0, failed: 1, skipped: 5 };
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(false);
		});

		it('returns true for empty object (default failed is 0)', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.isSuccess).toBe(true);
		});
	});

	describe('duration field extraction', () => {
		it('extracts duration string', () => {
			const data = { duration: '1.2s' };
			const result = extractTestResultData(data);
			expect(result.duration).toBe('1.2s');
		});

		it('extracts ms duration', () => {
			const data = { duration: '450ms' };
			const result = extractTestResultData(data);
			expect(result.duration).toBe('450ms');
		});

		it('extracts minute-based duration', () => {
			const data = { duration: '2m 15s' };
			const result = extractTestResultData(data);
			expect(result.duration).toBe('2m 15s');
		});

		it('returns undefined when duration is missing', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.duration).toBeUndefined();
		});

		it('returns undefined when duration is explicitly undefined', () => {
			const data = { duration: undefined };
			const result = extractTestResultData(data);
			expect(result.duration).toBeUndefined();
		});

		it('returns empty string for empty duration', () => {
			const data = { duration: '' };
			const result = extractTestResultData(data);
			expect(result.duration).toBe('');
		});
	});

	describe('file field extraction', () => {
		it('extracts file string', () => {
			const data = { file: 'src/test.test.ts' };
			const result = extractTestResultData(data);
			expect(result.file).toBe('src/test.test.ts');
		});

		it('extracts relative file path', () => {
			const data = { file: './tests/unit.test.js' };
			const result = extractTestResultData(data);
			expect(result.file).toBe('./tests/unit.test.js');
		});

		it('extracts absolute file path', () => {
			const data = { file: '/home/user/project/test.spec.ts' };
			const result = extractTestResultData(data);
			expect(result.file).toBe('/home/user/project/test.spec.ts');
		});

		it('returns undefined when file is missing', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result.file).toBeUndefined();
		});

		it('returns undefined when file is explicitly undefined', () => {
			const data = { file: undefined };
			const result = extractTestResultData(data);
			expect(result.file).toBeUndefined();
		});

		it('returns empty string for empty file', () => {
			const data = { file: '' };
			const result = extractTestResultData(data);
			expect(result.file).toBe('');
		});
	});

	describe('complete data extraction', () => {
		it('extracts all fields from complete data', () => {
			const data = {
				passed: 10,
				failed: 2,
				skipped: 1,
				duration: '1.5s',
				file: 'src/test.test.ts',
			};
			const result = extractTestResultData(data);
			expect(result).toEqual({
				passed: 10,
				failed: 2,
				skipped: 1,
				total: 13,
				passPercent: 77,
				isSuccess: false,
				duration: '1.5s',
				file: 'src/test.test.ts',
			});
		});

		it('handles successful test run', () => {
			const data = {
				passed: 25,
				failed: 0,
				skipped: 0,
				duration: '3.2s',
			};
			const result = extractTestResultData(data);
			expect(result).toEqual({
				passed: 25,
				failed: 0,
				skipped: 0,
				total: 25,
				passPercent: 100,
				isSuccess: true,
				duration: '3.2s',
				file: undefined,
			});
		});

		it('handles failed test run', () => {
			const data = {
				passed: 8,
				failed: 3,
				skipped: 1,
				duration: '0.9s',
				file: 'tests/integration.spec.ts',
			};
			const result = extractTestResultData(data);
			expect(result).toEqual({
				passed: 8,
				failed: 3,
				skipped: 1,
				total: 12,
				passPercent: 67,
				isSuccess: false,
				duration: '0.9s',
				file: 'tests/integration.spec.ts',
			});
		});

		it('handles test run with skipped tests', () => {
			const data = {
				passed: 15,
				failed: 0,
				skipped: 5,
			};
			const result = extractTestResultData(data);
			expect(result).toEqual({
				passed: 15,
				failed: 0,
				skipped: 5,
				total: 20,
				passPercent: 75,
				isSuccess: true,
				duration: undefined,
				file: undefined,
			});
		});

		it('handles empty object', () => {
			const data = {};
			const result = extractTestResultData(data);
			expect(result).toEqual({
				passed: 0,
				failed: 0,
				skipped: 0,
				total: 0,
				passPercent: 0,
				isSuccess: true,
				duration: undefined,
				file: undefined,
			});
		});
	});

	describe('edge cases', () => {
		it('handles extra unknown fields', () => {
			const data = {
				passed: 5,
				failed: 0,
				skipped: 0,
				extraField: 'ignored',
				anotherField: 123,
			};
			const result = extractTestResultData(data);
			expect(result.passed).toBe(5);
			expect(result.failed).toBe(0);
			expect(result.skipped).toBe(0);
		});

		it('handles passed as string number', () => {
			const data = { passed: '10' as unknown };
			const result = extractTestResultData(data);
			expect(result.passed).toBe('10');
		});

		it('handles negative passed count', () => {
			const data = { passed: -1 };
			const result = extractTestResultData(data);
			expect(result.passed).toBe(-1);
		});

		it('handles large test counts', () => {
			const data = { passed: 10000, failed: 0, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.total).toBe(10000);
			expect(result.passPercent).toBe(100);
		});

		it('handles fractional percentage rounding down', () => {
			const data = { passed: 1, failed: 3, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(25);
		});

		it('handles fractional percentage rounding up', () => {
			const data = { passed: 2, failed: 3, skipped: 0 };
			const result = extractTestResultData(data);
			expect(result.passPercent).toBe(40);
		});
	});
});

describe('getTestResultTitle', () => {
	it('returns "Tests Passed" for success', () => {
		expect(getTestResultTitle(true)).toBe('Tests Passed');
	});

	it('returns "Tests Failed" for failure', () => {
		expect(getTestResultTitle(false)).toBe('Tests Failed');
	});
});

describe('getTestResultClass', () => {
	it('returns "success" for success', () => {
		expect(getTestResultClass(true)).toBe('success');
	});

	it('returns "failure" for failure', () => {
		expect(getTestResultClass(false)).toBe('failure');
	});
});

describe('getPassBarWidth', () => {
	it('returns 100% when all passed', () => {
		expect(getPassBarWidth(10, 10)).toBe(100);
	});

	it('returns 0% when none passed', () => {
		expect(getPassBarWidth(0, 10)).toBe(0);
	});

	it('returns 50% when half passed', () => {
		expect(getPassBarWidth(5, 10)).toBe(50);
	});

	it('returns 0 when total is 0', () => {
		expect(getPassBarWidth(0, 0)).toBe(0);
	});

	it('rounds to nearest integer', () => {
		expect(getPassBarWidth(1, 3)).toBe(33);
	});
});

describe('getFailBarWidth', () => {
	it('returns 100% when all failed', () => {
		expect(getFailBarWidth(10, 10)).toBe(100);
	});

	it('returns 0% when none failed', () => {
		expect(getFailBarWidth(0, 10)).toBe(0);
	});

	it('returns 50% when half failed', () => {
		expect(getFailBarWidth(5, 10)).toBe(50);
	});

	it('returns 0 when total is 0', () => {
		expect(getFailBarWidth(0, 0)).toBe(0);
	});

	it('rounds to nearest integer', () => {
		expect(getFailBarWidth(2, 3)).toBe(67);
	});
});

describe('getSkipBarWidth', () => {
	it('returns 100% when all skipped', () => {
		expect(getSkipBarWidth(10, 10)).toBe(100);
	});

	it('returns 0% when none skipped', () => {
		expect(getSkipBarWidth(0, 10)).toBe(0);
	});

	it('returns 50% when half skipped', () => {
		expect(getSkipBarWidth(5, 10)).toBe(50);
	});

	it('returns 0 when total is 0', () => {
		expect(getSkipBarWidth(0, 0)).toBe(0);
	});

	it('rounds to nearest integer', () => {
		expect(getSkipBarWidth(1, 3)).toBe(33);
	});
});

describe('integration scenarios', () => {
	it('correctly processes a successful test run', () => {
		const data = {
			passed: 42,
			failed: 0,
			skipped: 0,
			duration: '2.5s',
			file: 'tests/unit.test.ts',
		};
		const extracted = extractTestResultData(data);
		expect(extracted.isSuccess).toBe(true);
		expect(getTestResultTitle(extracted.isSuccess)).toBe('Tests Passed');
		expect(getTestResultClass(extracted.isSuccess)).toBe('success');
		expect(getPassBarWidth(extracted.passed, extracted.total)).toBe(100);
		expect(getFailBarWidth(extracted.failed, extracted.total)).toBe(0);
	});

	it('correctly processes a failed test run', () => {
		const data = {
			passed: 10,
			failed: 3,
			skipped: 1,
			duration: '1.2s',
		};
		const extracted = extractTestResultData(data);
		expect(extracted.isSuccess).toBe(false);
		expect(getTestResultTitle(extracted.isSuccess)).toBe('Tests Failed');
		expect(getTestResultClass(extracted.isSuccess)).toBe('failure');
		expect(getPassBarWidth(extracted.passed, extracted.total)).toBe(71);
		expect(getFailBarWidth(extracted.failed, extracted.total)).toBe(21);
		expect(getSkipBarWidth(extracted.skipped, extracted.total)).toBe(7);
	});

	it('correctly processes a test run with only skipped', () => {
		const data = {
			passed: 0,
			failed: 0,
			skipped: 5,
		};
		const extracted = extractTestResultData(data);
		expect(extracted.isSuccess).toBe(true);
		expect(extracted.passPercent).toBe(0);
		expect(getPassBarWidth(extracted.passed, extracted.total)).toBe(0);
		expect(getFailBarWidth(extracted.failed, extracted.total)).toBe(0);
		expect(getSkipBarWidth(extracted.skipped, extracted.total)).toBe(100);
	});

	it('handles test run with no duration or file', () => {
		const data = {
			passed: 8,
			failed: 0,
			skipped: 0,
		};
		const extracted = extractTestResultData(data);
		expect(extracted.duration).toBeUndefined();
		expect(extracted.file).toBeUndefined();
	});

	it('handles large test suite', () => {
		const data = {
			passed: 726,
			failed: 0,
			skipped: 15,
			duration: '45s',
		};
		const extracted = extractTestResultData(data);
		expect(extracted.total).toBe(741);
		expect(extracted.passPercent).toBe(98);
		expect(extracted.isSuccess).toBe(true);
	});

	it('handles single passing test', () => {
		const data = {
			passed: 1,
			failed: 0,
			skipped: 0,
		};
		const extracted = extractTestResultData(data);
		expect(extracted.total).toBe(1);
		expect(extracted.passPercent).toBe(100);
		expect(extracted.isSuccess).toBe(true);
	});

	it('handles single failing test', () => {
		const data = {
			passed: 0,
			failed: 1,
			skipped: 0,
		};
		const extracted = extractTestResultData(data);
		expect(extracted.total).toBe(1);
		expect(extracted.passPercent).toBe(0);
		expect(extracted.isSuccess).toBe(false);
	});

	it('processes multiple independent test results', () => {
		const result1 = extractTestResultData({ passed: 10, failed: 0, skipped: 0 });
		const result2 = extractTestResultData({ passed: 5, failed: 2, skipped: 1 });
		const result3 = extractTestResultData({ passed: 0, failed: 1, skipped: 0 });

		expect(result1.isSuccess).toBe(true);
		expect(result2.isSuccess).toBe(false);
		expect(result3.isSuccess).toBe(false);

		expect(result1.passPercent).toBe(100);
		expect(result2.passPercent).toBe(63); // 5/8 = 0.625 rounds to 63%
		expect(result3.passPercent).toBe(0);
	});
});
