import { describe, it, expect } from 'vitest';
import {
	extractBuildResultData,
	getBuildIcon,
	getBuildLabel,
	getBuildResultClass,
} from './build-result';

describe('extractBuildResultData', () => {
	describe('success field extraction', () => {
		it('extracts true for success', () => {
			const data = { success: true };
			const result = extractBuildResultData(data);
			expect(result.success).toBe(true);
		});

		it('extracts false for success', () => {
			const data = { success: false };
			const result = extractBuildResultData(data);
			expect(result.success).toBe(false);
		});

		it('defaults to false when success is missing', () => {
			const data = {};
			const result = extractBuildResultData(data);
			expect(result.success).toBe(false);
		});

		it('defaults to false when success is undefined', () => {
			const data = { success: undefined };
			const result = extractBuildResultData(data);
			expect(result.success).toBe(false);
		});

		it('defaults to false when success is null', () => {
			const data = { success: null };
			const result = extractBuildResultData(data);
			expect(result.success).toBe(false);
		});

		it('treats truthy values as true', () => {
			const data = { success: 1 };
			const result = extractBuildResultData(data);
			expect(result.success).toBe(1);
		});
	});

	describe('tool field extraction', () => {
		it('extracts tool string', () => {
			const data = { tool: 'dotnet' };
			const result = extractBuildResultData(data);
			expect(result.tool).toBe('dotnet');
		});

		it('extracts npm as tool', () => {
			const data = { tool: 'npm' };
			const result = extractBuildResultData(data);
			expect(result.tool).toBe('npm');
		});

		it('extracts cmake as tool', () => {
			const data = { tool: 'cmake' };
			const result = extractBuildResultData(data);
			expect(result.tool).toBe('cmake');
		});

		it('extracts make as tool', () => {
			const data = { tool: 'make' };
			const result = extractBuildResultData(data);
			expect(result.tool).toBe('make');
		});

		it('returns undefined when tool is missing', () => {
			const data = {};
			const result = extractBuildResultData(data);
			expect(result.tool).toBeUndefined();
		});

		it('returns undefined when tool is explicitly undefined', () => {
			const data = { tool: undefined };
			const result = extractBuildResultData(data);
			expect(result.tool).toBeUndefined();
		});

		it('returns empty string for empty tool', () => {
			const data = { tool: '' };
			const result = extractBuildResultData(data);
			expect(result.tool).toBe('');
		});
	});

	describe('duration field extraction', () => {
		it('extracts duration string', () => {
			const data = { duration: '1.2s' };
			const result = extractBuildResultData(data);
			expect(result.duration).toBe('1.2s');
		});

		it('extracts ms duration', () => {
			const data = { duration: '450ms' };
			const result = extractBuildResultData(data);
			expect(result.duration).toBe('450ms');
		});

		it('extracts minute-based duration', () => {
			const data = { duration: '2m 15s' };
			const result = extractBuildResultData(data);
			expect(result.duration).toBe('2m 15s');
		});

		it('returns undefined when duration is missing', () => {
			const data = {};
			const result = extractBuildResultData(data);
			expect(result.duration).toBeUndefined();
		});

		it('returns undefined when duration is explicitly undefined', () => {
			const data = { duration: undefined };
			const result = extractBuildResultData(data);
			expect(result.duration).toBeUndefined();
		});

		it('returns empty string for empty duration', () => {
			const data = { duration: '' };
			const result = extractBuildResultData(data);
			expect(result.duration).toBe('');
		});
	});

	describe('complete data extraction', () => {
		it('extracts all fields from complete data', () => {
			const data = {
				success: true,
				tool: 'dotnet',
				duration: '1.2s',
			};
			const result = extractBuildResultData(data);
			expect(result).toEqual({
				success: true,
				tool: 'dotnet',
				duration: '1.2s',
			});
		});

		it('handles successful build with tool and duration', () => {
			const data = {
				success: true,
				tool: 'cargo',
				duration: '3.4s',
			};
			const result = extractBuildResultData(data);
			expect(result.success).toBe(true);
			expect(result.tool).toBe('cargo');
			expect(result.duration).toBe('3.4s');
		});

		it('handles failed build with tool and duration', () => {
			const data = {
				success: false,
				tool: 'go build',
				duration: '0.8s',
			};
			const result = extractBuildResultData(data);
			expect(result.success).toBe(false);
			expect(result.tool).toBe('go build');
			expect(result.duration).toBe('0.8s');
		});

		it('handles build with success only', () => {
			const data = { success: true };
			const result = extractBuildResultData(data);
			expect(result.success).toBe(true);
			expect(result.tool).toBeUndefined();
			expect(result.duration).toBeUndefined();
		});

		it('handles build with tool but no duration', () => {
			const data = {
				success: false,
				tool: 'gradle',
			};
			const result = extractBuildResultData(data);
			expect(result.success).toBe(false);
			expect(result.tool).toBe('gradle');
			expect(result.duration).toBeUndefined();
		});

		it('handles build with duration but no tool', () => {
			const data = {
				success: true,
				duration: '5.6s',
			};
			const result = extractBuildResultData(data);
			expect(result.success).toBe(true);
			expect(result.tool).toBeUndefined();
			expect(result.duration).toBe('5.6s');
		});

		it('handles empty object', () => {
			const data = {};
			const result = extractBuildResultData(data);
			expect(result).toEqual({
				success: false,
				tool: undefined,
				duration: undefined,
			});
		});
	});

	describe('edge cases', () => {
		it('handles extra unknown fields', () => {
			const data = {
				success: true,
				tool: 'bazel',
				duration: '12.3s',
				extraField: 'ignored',
				anotherField: 123,
			};
			const result = extractBuildResultData(data);
			expect(result.success).toBe(true);
			expect(result.tool).toBe('bazel');
			expect(result.duration).toBe('12.3s');
		});

		it('handles success as string "true"', () => {
			const data = { success: 'true' as unknown };
			const result = extractBuildResultData(data);
			expect(result.success).toBe('true');
		});

		it('handles success as string "false"', () => {
			const data = { success: 'false' as unknown };
			const result = extractBuildResultData(data);
			expect(result.success).toBe('false');
		});

		it('handles tool as number', () => {
			const data = { tool: 123 as unknown };
			const result = extractBuildResultData(data);
			expect(result.tool).toBe(123);
		});

		it('handles duration as number', () => {
			const data = { duration: 1200 as unknown };
			const result = extractBuildResultData(data);
			expect(result.duration).toBe(1200);
		});
	});
});

describe('getBuildIcon', () => {
	it('returns checkmark for success', () => {
		expect(getBuildIcon(true)).toBe('\u2713');
	});

	it('returns X for failure', () => {
		expect(getBuildIcon(false)).toBe('\u2717');
	});

	it('handles falsy values as failure', () => {
		expect(getBuildIcon(0 as unknown as boolean)).toBe('\u2717');
	});
});

describe('getBuildLabel', () => {
	it('returns "Build Succeeded" for success', () => {
		expect(getBuildLabel(true)).toBe('Build Succeeded');
	});

	it('returns "Build Failed" for failure', () => {
		expect(getBuildLabel(false)).toBe('Build Failed');
	});
});

describe('getBuildResultClass', () => {
	it('returns "success" for success', () => {
		expect(getBuildResultClass(true)).toBe('success');
	});

	it('returns "failure" for failure', () => {
		expect(getBuildResultClass(false)).toBe('failure');
	});
});

describe('integration scenarios', () => {
	it('correctly processes a successful dotnet build', () => {
		const data = {
			success: true,
			tool: 'dotnet',
			duration: '2.3s',
		};
		const extracted = extractBuildResultData(data);
		expect(extracted.success).toBe(true);
		expect(getBuildIcon(extracted.success)).toBe('\u2713');
		expect(getBuildLabel(extracted.success)).toBe('Build Succeeded');
		expect(getBuildResultClass(extracted.success)).toBe('success');
	});

	it('correctly processes a failed cargo build', () => {
		const data = {
			success: false,
			tool: 'cargo',
			duration: '0.9s',
		};
		const extracted = extractBuildResultData(data);
		expect(extracted.success).toBe(false);
		expect(getBuildIcon(extracted.success)).toBe('\u2717');
		expect(getBuildLabel(extracted.success)).toBe('Build Failed');
		expect(getBuildResultClass(extracted.success)).toBe('failure');
	});

	it('correctly processes a build with missing optional fields', () => {
		const data = { success: false };
		const extracted = extractBuildResultData(data);
		expect(extracted.success).toBe(false);
		expect(extracted.tool).toBeUndefined();
		expect(extracted.duration).toBeUndefined();
		expect(getBuildLabel(extracted.success)).toBe('Build Failed');
	});

	it('correctly processes a successful build with only tool', () => {
		const data = {
			success: true,
			tool: 'make',
		};
		const extracted = extractBuildResultData(data);
		expect(extracted.success).toBe(true);
		expect(extracted.tool).toBe('make');
		expect(extracted.duration).toBeUndefined();
		expect(getBuildIcon(extracted.success)).toBe('\u2713');
	});

	it('correctly processes a failed build with only duration', () => {
		const data = {
			success: false,
			duration: '1.1s',
		};
		const extracted = extractBuildResultData(data);
		expect(extracted.success).toBe(false);
		expect(extracted.tool).toBeUndefined();
		expect(extracted.duration).toBe('1.1s');
		expect(getBuildResultClass(extracted.success)).toBe('failure');
	});

	it('handles default (empty) data as failed build', () => {
		const data = {};
		const extracted = extractBuildResultData(data);
		expect(extracted.success).toBe(false);
		expect(getBuildIcon(extracted.success)).toBe('\u2717');
		expect(getBuildLabel(extracted.success)).toBe('Build Failed');
		expect(getBuildResultClass(extracted.success)).toBe('failure');
	});
});
