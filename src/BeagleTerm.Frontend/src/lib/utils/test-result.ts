/**
 * Pure utility functions for TestResultWidget.
 * Extracted for testability and reusability.
 */

/** Test result data extracted from raw widget data. */
export interface TestResultData {
	passed: number;
	failed: number;
	skipped: number;
	total: number;
	passPercent: number;
	isSuccess: boolean;
	duration: string | undefined;
	file: string | undefined;
}

/**
 * Extract typed test result data from raw widget data with safe defaults.
 */
export function extractTestResultData(data: Record<string, unknown>): TestResultData {
	const passed = (data.passed as number) ?? 0;
	const failed = (data.failed as number) ?? 0;
	const skipped = (data.skipped as number) ?? 0;
	const total = passed + failed + skipped;

	return {
		passed,
		failed,
		skipped,
		total,
		passPercent: total > 0 ? Math.round((passed / total) * 100) : 0,
		isSuccess: failed === 0,
		duration: (data.duration as string | undefined),
		file: (data.file as string | undefined),
	};
}

/**
 * Get the title text for a test result.
 */
export function getTestResultTitle(isSuccess: boolean): string {
	return isSuccess ? 'Tests Passed' : 'Tests Failed';
}

/**
 * Get the CSS class for the banner based on success state.
 */
export function getTestResultClass(isSuccess: boolean): string {
	return isSuccess ? 'success' : 'failure';
}

/**
 * Calculate the width percentage for the pass bar segment.
 */
export function getPassBarWidth(passed: number, total: number): number {
	return total > 0 ? Math.round((passed / total) * 100) : 0;
}

/**
 * Calculate the width percentage for the fail bar segment.
 */
export function getFailBarWidth(failed: number, total: number): number {
	return total > 0 ? Math.round((failed / total) * 100) : 0;
}

/**
 * Calculate the width percentage for the skip bar segment.
 */
export function getSkipBarWidth(skipped: number, total: number): number {
	return total > 0 ? Math.round((skipped / total) * 100) : 0;
}
