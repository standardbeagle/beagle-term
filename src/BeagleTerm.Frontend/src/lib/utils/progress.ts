/**
 * Progress widget utility functions.
 * Pure functions for calculating progress percentages and formatting display.
 */

/**
 * Calculates the percentage complete from current and total values.
 * Returns 0 if total is 0, negative, or undefined.
 * Rounds to nearest integer percentage.
 *
 * @param current - Current progress value
 * @param total - Total value (must be positive to calculate percentage)
 * @returns Percentage from 0 to 100
 */
export function calculatePercent(current: number = 0, total: number = 100): number {
	// Handle invalid total values first
	if (!Number.isFinite(total) || total <= 0) {
		return 0;
	}
	// Infinity for current should cap at 100%
	if (current === Infinity) {
		return 100;
	}
	// NaN or -Infinity for current returns 0%
	if (!Number.isFinite(current)) {
		return 0;
	}
	const percent = (current / total) * 100;
	return Math.min(Math.max(Math.round(percent), 0), 100);
}

/**
 * Formats the progress detail string as "current / total".
 *
 * @param current - Current progress value
 * @param total - Total value
 * @returns Formatted string like "5 / 10"
 */
export function formatProgressDetail(current: number = 0, total: number = 100): string {
	return `${current} / ${total}`;
}

/**
 * Checks if progress is complete (100%).
 *
 * @param percent - Percentage value
 * @returns True if percent is 100 or greater
 */
export function isComplete(percent: number): boolean {
	return percent >= 100;
}

/**
 * Checks if progress is in indeterminate state.
 * Indeterminate when total is 0, negative, undefined, or not a finite number.
 *
 * @param total - Total value
 * @returns True if progress cannot be determined
 */
export function isIndeterminate(total: number | undefined): boolean {
	return total === undefined || !Number.isFinite(total) || total <= 0;
}

/**
 * Extracts progress data from a generic data object.
 * Provides defaults for missing values.
 *
 * @param data - Generic data object from PowerShell
 * @returns Extracted progress data with defaults
 */
export interface ProgressData {
	current: number;
	total: number;
	label: string | undefined;
	eta: string | undefined;
}

export function extractProgressData(data: Record<string, unknown>): ProgressData {
	const current = (data.current as number) ?? 0;
	const total = (data.total as number) ?? 100;
	const label = data.label as string | undefined;
	const eta = data.eta as string | undefined;

	return { current, total, label, eta };
}
