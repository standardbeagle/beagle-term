/**
 * Pure utility functions for BuildResultWidget.
 * Extracted for testability and reusability.
 */

/** Build result data extracted from raw widget data. */
export interface BuildResultData {
	success: boolean;
	tool: string | undefined;
	duration: string | undefined;
}

/**
 * Extract typed build result data from raw widget data with safe defaults.
 */
export function extractBuildResultData(data: Record<string, unknown>): BuildResultData {
	return {
		success: (data.success as boolean) ?? false,
		tool: (data.tool as string | undefined),
		duration: (data.duration as string | undefined),
	};
}

/**
 * Get the icon character for a build result.
 * Returns checkmark for success, X for failure.
 */
export function getBuildIcon(success: boolean): string {
	return success ? '\u2713' : '\u2717';
}

/**
 * Get the label text for a build result.
 */
export function getBuildLabel(success: boolean): string {
	return success ? 'Build Succeeded' : 'Build Failed';
}

/**
 * Get the CSS class for the banner based on success state.
 */
export function getBuildResultClass(success: boolean): string {
	return success ? 'success' : 'failure';
}
