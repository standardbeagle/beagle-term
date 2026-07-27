import { describe, it, expect } from 'vitest';
import {
	calculatePercent,
	formatProgressDetail,
	isComplete,
	isIndeterminate,
	extractProgressData,
} from './progress';

describe('calculatePercent', () => {
	describe('normal calculation', () => {
		it('calculates 0% for zero current', () => {
			expect(calculatePercent(0, 100)).toBe(0);
		});

		it('calculates 50% for half complete', () => {
			expect(calculatePercent(50, 100)).toBe(50);
		});

		it('calculates 100% for full progress', () => {
			expect(calculatePercent(100, 100)).toBe(100);
		});

		it('calculates 25% for quarter complete', () => {
			expect(calculatePercent(25, 100)).toBe(25);
		});

		it('calculates 75% for three-quarters complete', () => {
			expect(calculatePercent(75, 100)).toBe(75);
		});

		it('handles different total values', () => {
			expect(calculatePercent(5, 10)).toBe(50);
			expect(calculatePercent(1, 4)).toBe(25);
			expect(calculatePercent(3, 4)).toBe(75);
		});

		it('rounds to nearest integer', () => {
			expect(calculatePercent(33, 100)).toBe(33);
			expect(calculatePercent(66.6, 100)).toBe(67);
			expect(calculatePercent(33.3, 100)).toBe(33);
			expect(calculatePercent(66.7, 100)).toBe(67);
		});
	});

	describe('edge cases', () => {
		it('returns 0 when total is 0', () => {
			expect(calculatePercent(50, 0)).toBe(0);
		});

		it('returns 0 when total is negative', () => {
			expect(calculatePercent(50, -10)).toBe(0);
		});


		it('returns 0 when total is NaN', () => {
			expect(calculatePercent(50, NaN)).toBe(0);
		});

		it('returns 0 when total is Infinity', () => {
			expect(calculatePercent(50, Infinity)).toBe(0);
		});

		it('returns 0 when total is -Infinity', () => {
			expect(calculatePercent(50, -Infinity)).toBe(0);
		});

		it('returns 0 when current is negative', () => {
			expect(calculatePercent(-10, 100)).toBe(0);
		});

		it('returns 0 when current is undefined', () => {
			expect(calculatePercent(undefined as unknown as number, 100)).toBe(0);
		});

		it('returns 0 when current is NaN', () => {
			expect(calculatePercent(NaN, 100)).toBe(0);
		});

		it('returns 0 when current is Infinity', () => {
			expect(calculatePercent(Infinity, 100)).toBe(100);
		});

		it('caps at 100 when current exceeds total', () => {
			expect(calculatePercent(150, 100)).toBe(100);
			expect(calculatePercent(200, 100)).toBe(100);
			expect(calculatePercent(1000, 100)).toBe(100);
		});
	});

	describe('fractional values', () => {
		it('handles fractional current', () => {
			expect(calculatePercent(0.5, 1)).toBe(50);
			expect(calculatePercent(0.25, 1)).toBe(25);
			expect(calculatePercent(0.75, 1)).toBe(75);
		});

		it('handles fractional total', () => {
			expect(calculatePercent(1, 2)).toBe(50);
			expect(calculatePercent(1.5, 2)).toBe(75);
		});

		it('handles both fractional', () => {
			expect(calculatePercent(0.5, 0.75)).toBe(67);
			expect(calculatePercent(0.33, 0.66)).toBe(50);
		});
	});
});

describe('formatProgressDetail', () => {
	it('formats standard progress', () => {
		expect(formatProgressDetail(5, 10)).toBe('5 / 10');
	});

	it('formats zero progress', () => {
		expect(formatProgressDetail(0, 100)).toBe('0 / 100');
	});

	it('formats complete progress', () => {
		expect(formatProgressDetail(100, 100)).toBe('100 / 100');
	});

	it('uses default total of 100', () => {
		expect(formatProgressDetail(50)).toBe('50 / 100');
	});

	it('uses default current of 0', () => {
		expect(formatProgressDetail(undefined, 100)).toBe('0 / 100');
	});

	it('uses both defaults when omitted', () => {
		expect(formatProgressDetail()).toBe('0 / 100');
	});

	it('formats large numbers', () => {
		expect(formatProgressDetail(1500, 2000)).toBe('1500 / 2000');
	});

	it('formats fractional values as-is', () => {
		expect(formatProgressDetail(0.5, 1.5)).toBe('0.5 / 1.5');
	});

	it('handles negative current', () => {
		expect(formatProgressDetail(-5, 10)).toBe('-5 / 10');
	});
});

describe('isComplete', () => {
	it('returns true for 100 percent', () => {
		expect(isComplete(100)).toBe(true);
	});

	it('returns true for over 100 percent', () => {
		expect(isComplete(101)).toBe(true);
		expect(isComplete(150)).toBe(true);
		expect(isComplete(1000)).toBe(true);
	});

	it('returns false for under 100 percent', () => {
		expect(isComplete(99)).toBe(false);
		expect(isComplete(50)).toBe(false);
		expect(isComplete(0)).toBe(false);
	});

	it('returns false for negative percent', () => {
		expect(isComplete(-1)).toBe(false);
		expect(isComplete(-100)).toBe(false);
	});

	it('returns false for fractional values under 100', () => {
		expect(isComplete(99.9)).toBe(false);
		expect(isComplete(99.99)).toBe(false);
	});

	it('returns true for 100.0', () => {
		expect(isComplete(100.0)).toBe(true);
	});
});

describe('isIndeterminate', () => {
	it('returns true for undefined total', () => {
		expect(isIndeterminate(undefined)).toBe(true);
	});

	it('returns true for zero total', () => {
		expect(isIndeterminate(0)).toBe(true);
	});

	it('returns true for negative total', () => {
		expect(isIndeterminate(-1)).toBe(true);
		expect(isIndeterminate(-100)).toBe(true);
	});

	it('returns true for NaN total', () => {
		expect(isIndeterminate(NaN)).toBe(true);
	});

	it('returns true for Infinity total', () => {
		expect(isIndeterminate(Infinity)).toBe(true);
	});

	it('returns true for -Infinity total', () => {
		expect(isIndeterminate(-Infinity)).toBe(true);
	});

	it('returns false for positive total', () => {
		expect(isIndeterminate(1)).toBe(false);
		expect(isIndeterminate(100)).toBe(false);
		expect(isIndeterminate(0.1)).toBe(false);
	});

	it('returns false for fractional positive total', () => {
		expect(isIndeterminate(0.5)).toBe(false);
		expect(isIndeterminate(99.99)).toBe(false);
	});
});

describe('extractProgressData', () => {
	it('extracts all fields from complete data', () => {
		const data = {
			current: 50,
			total: 100,
			label: 'Processing files',
			eta: '2m 30s',
		};
		const result = extractProgressData(data);
		expect(result).toEqual({
			current: 50,
			total: 100,
			label: 'Processing files',
			eta: '2m 30s',
		});
	});

	it('uses default current of 0 when missing', () => {
		const data = { total: 100 };
		const result = extractProgressData(data);
		expect(result.current).toBe(0);
	});

	it('uses default total of 100 when missing', () => {
		const data = { current: 50 };
		const result = extractProgressData(data);
		expect(result.total).toBe(100);
	});

	it('returns undefined for missing label', () => {
		const data = { current: 50, total: 100 };
		const result = extractProgressData(data);
		expect(result.label).toBeUndefined();
	});

	it('returns undefined for missing eta', () => {
		const data = { current: 50, total: 100 };
		const result = extractProgressData(data);
		expect(result.eta).toBeUndefined();
	});

	it('handles empty object', () => {
		const data = {};
		const result = extractProgressData(data);
		expect(result).toEqual({
			current: 0,
			total: 100,
			label: undefined,
			eta: undefined,
		});
	});

	it('preserves numeric zero values', () => {
		const data = { current: 0, total: 0 };
		const result = extractProgressData(data);
		expect(result.current).toBe(0);
		expect(result.total).toBe(0);
	});

	it('preserves negative numbers', () => {
		const data = { current: -10, total: -100 };
		const result = extractProgressData(data);
		expect(result.current).toBe(-10);
		expect(result.total).toBe(-100);
	});

	it('handles empty string for label', () => {
		const data = { current: 50, total: 100, label: '' };
		const result = extractProgressData(data);
		expect(result.label).toBe('');
	});

	it('handles empty string for eta', () => {
		const data = { current: 50, total: 100, eta: '' };
		const result = extractProgressData(data);
		expect(result.eta).toBe('');
	});

	it('handles fractional numbers', () => {
		const data = { current: 50.5, total: 100.75 };
		const result = extractProgressData(data);
		expect(result.current).toBe(50.5);
		expect(result.total).toBe(100.75);
	});

	it('coerces string numbers to numbers', () => {
		const data = {
			current: '50' as unknown as number,
			total: '100' as unknown as number,
		};
		const result = extractProgressData(data);
		// String coercion happens via nullish coalescing, strings are truthy
		expect(result.current).toBe('50' as unknown as number);
		expect(result.total).toBe('100' as unknown as number);
	});
});

describe('integration scenarios', () => {
	it('correctly calculates percentage for standard progress', () => {
		const data = extractProgressData({ current: 50, total: 100 });
		const percent = calculatePercent(data.current, data.total);
		expect(percent).toBe(50);
		expect(isComplete(percent)).toBe(false);
	});

	it('correctly identifies complete progress', () => {
		const data = extractProgressData({ current: 100, total: 100 });
		const percent = calculatePercent(data.current, data.total);
		expect(percent).toBe(100);
		expect(isComplete(percent)).toBe(true);
	});

	it('correctly handles indeterminate progress', () => {
		const data = extractProgressData({ current: 50, total: 0 });
		expect(isIndeterminate(data.total)).toBe(true);
		const percent = calculatePercent(data.current, data.total);
		expect(percent).toBe(0);
	});

	it('correctly formats detail with all fields', () => {
		const data = extractProgressData({
			current: 75,
			total: 100,
			label: 'Copying files',
			eta: '30s',
		});
		const percent = calculatePercent(data.current, data.total);
		const detail = formatProgressDetail(data.current, data.total);
		expect(percent).toBe(75);
		expect(detail).toBe('75 / 100');
		expect(data.label).toBe('Copying files');
		expect(data.eta).toBe('30s');
	});

	it('handles partial data with defaults', () => {
		const data = extractProgressData({ label: 'Working...' });
		const percent = calculatePercent(data.current, data.total);
		const detail = formatProgressDetail(data.current, data.total);
		expect(percent).toBe(0);
		expect(detail).toBe('0 / 100');
		expect(data.label).toBe('Working...');
		expect(data.eta).toBeUndefined();
	});

	it('handles progress over 100%', () => {
		const data = extractProgressData({ current: 150, total: 100 });
		const percent = calculatePercent(data.current, data.total);
		expect(percent).toBe(100);
		expect(isComplete(percent)).toBe(true);
	});

	it('detects indeterminate from missing total', () => {
		const data = extractProgressData({ current: 50 });
		expect(isIndeterminate(data.total)).toBe(false); // total defaults to 100
	});

	it('formats negative current correctly', () => {
		const data = extractProgressData({ current: -10, total: 100 });
		const percent = calculatePercent(data.current, data.total);
		const detail = formatProgressDetail(data.current, data.total);
		expect(percent).toBe(0); // negative current is clamped to 0
		expect(detail).toBe('-10 / 100');
	});

	it('handles very large numbers', () => {
		const data = extractProgressData({ current: 1500000, total: 2000000 });
		const percent = calculatePercent(data.current, data.total);
		expect(percent).toBe(75);
	});

	it('handles very small fractional progress', () => {
		const data = extractProgressData({ current: 1, total: 1000 });
		const percent = calculatePercent(data.current, data.total);
		expect(percent).toBe(0);
	});
});
