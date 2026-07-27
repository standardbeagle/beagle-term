/**
 * Pure utility functions for CompilationErrorWidget.
 * Extracted for testability and reusability.
 */

/** Compilation error data extracted from raw widget data. */
export interface CompilationErrorData {
	file: string | undefined;
	line: number | undefined;
	column: number | undefined;
	code: string | undefined;
	errorMessage: string;
}

/**
 * Extract typed compilation error data from raw widget data with safe defaults.
 */
export function extractCompilationErrorData(data: Record<string, unknown>): CompilationErrorData {
	return {
		file: (data.file as string | undefined),
		line: (data.line as number | undefined),
		column: (data.column as number | undefined),
		code: (data.code as string | undefined),
		errorMessage: getErrorMessage(data),
	};
}

/**
 * Extract error message with fallback chain: errorMessage -> message -> ''.
 */
export function getErrorMessage(data: Record<string, unknown>): string {
	return (data.errorMessage as string ?? data.message as string ?? '');
}

/**
 * Format location string from file, line, and column.
 * Returns undefined if file is missing.
 * Format: "file" or "file:line" or "file:line:column"
 */
export function formatLocation(
	file: string | undefined,
	line?: number,
	column?: number,
): string | undefined {
	if (!file) {
		return undefined;
	}
	if (line === undefined) {
		return file;
	}
	if (column === undefined) {
		return `${file}:${line}`;
	}
	return `${file}:${line}:${column}`;
}

/**
 * Get the error icon character.
 */
export function getErrorIcon(): string {
	return '\u2717'; // X mark
}
