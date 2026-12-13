/**
 * AI command registry and prompt templates.
 *
 * Each AiCommand defines a slash command that sends user input to an AI backend
 * (Claude or Copilot) with a tailored system prompt, streaming the response
 * inline in the terminal output area.
 */

/** Definition of an AI-powered slash command. */
export interface AiCommand {
	/** Slash command name without the leading slash (e.g. 'summarize'). */
	name: string;
	/** Short description shown in completion dropdown. */
	description: string;
	/** Build the system prompt sent to the AI backend. */
	buildSystemPrompt: () => string;
	/** Build the user message from the raw input text. */
	buildUserMessage: (input: string) => string;
}

const commands = new Map<string, AiCommand>();

/** Register an AI command in the global registry. */
export function registerAiCommand(command: AiCommand): void {
	commands.set(command.name, command);
}

/** Remove an AI command from the global registry. Useful for isolated tests. */
export function unregisterAiCommand(name: string): void {
	commands.delete(name);
}

/** Look up a registered AI command by name (without leading slash). */
export function getAiCommand(name: string): AiCommand | undefined {
	return commands.get(name);
}

/** Get all registered AI command names (without leading slash). */
export function getAiCommandNames(): string[] {
	return Array.from(commands.keys());
}

/**
 * Parse a command string to extract the AI command and its input text.
 * Returns null if the input does not match a registered AI command.
 */
export function parseAiCommand(input: string): { command: AiCommand; text: string } | null {
	const trimmed = input.trim();
	if (!trimmed.startsWith('/')) return null;

	const spaceIdx = trimmed.indexOf(' ');
	const name = spaceIdx >= 0 ? trimmed.slice(1, spaceIdx) : trimmed.slice(1);
	const text = spaceIdx >= 0 ? trimmed.slice(spaceIdx + 1).trim() : '';

	const command = commands.get(name);
	if (!command) return null;

	return { command, text };
}

/**
 * Built-in (non-AI) slash commands. The single source of truth for both
 * completion and unknown-command detection — every command dispatched in
 * Terminal.svelte (handlePtySlashCommand / executeSessionCommand) must appear
 * here so it is offered in completions and never reported as "unknown".
 */
const BUILTIN_SLASH_COMMANDS: { name: string; usage?: string; description: string }[] = [
	{ name: '/x', usage: '[cmd]', description: 'Open shell (PTY) session' },
	{ name: '/tile', usage: '[cmd]', description: 'Open a command in its own desktop tab (survives reload)' },
	{ name: '/claude', usage: '[--cwd <dir>] [prompt]', description: 'Open Claude CLI chat' },
	{ name: '/pilot', usage: '[prompt]', description: 'Open Copilot chat' },
	{ name: '/acp', usage: '[--cwd <dir>] [agent]', description: 'Open an ACP agent chat (default: BEAGLE_ACP_COMMAND)' },
	{ name: '/edit', usage: '<file>', description: 'Edit file in terminal editor' },
	{ name: '/view', usage: '<file>', description: 'View file inline (text, image, media, PDF)' },
	{ name: '/db', usage: '<file>', description: 'Browse a SQLite database (read-only)' },
	{ name: '/browser', usage: '<url>', description: 'Open a web page in a panel (localhost dev servers work)' },
	{ name: '/ssh', usage: '<host>', description: 'SSH into remote host' },
	{ name: '/docker', usage: '<ctr>', description: 'Exec into Docker container' },
	{ name: '/wsl', usage: '[distro]', description: 'Open WSL session' },
	{ name: '/workspace', usage: '<uri>', description: 'Connect to workspace' },
	{ name: '/sessions', description: 'List PTY sessions' },
	{ name: '/ls', description: 'List PTY sessions' },
	{ name: '/attach', usage: '<id>', description: 'Reattach to session' },
	{ name: '/detach', description: 'Detach current session' },
	{ name: '/bg', description: 'Background current session' },
	{ name: '/fg', usage: '<id>', description: 'Foreground a session' },
	{ name: '/kill', usage: '<id>', description: 'Kill a session' },
	{ name: '/rename', usage: '<name>', description: 'Rename current session' },
	{ name: '/download', usage: '<path>', description: 'Download file from remote' },
	{ name: '/upload', usage: '[path]', description: 'Upload a file to the remote (no path: choose files)' },
	{ name: '/sync', usage: 'up [dir]', description: 'Upload a local folder to the remote CWD (no path: choose folders)' },
	{ name: '/doctor', description: 'Run connection diagnostics' },
	{ name: '/report', description: 'Report a problem (local, nothing is sent)' },
	{ name: '/feedback', description: 'Send feedback (you review it first; GitHub issue or BeagleTerm)' },
	{ name: '/help', description: 'Show this help' },
];

/**
 * All known slash commands (built-in + registered AI commands), each with the
 * leading slash. Used by both completion and unknown-command detection so the
 * two never disagree about what counts as a valid command.
 */
export function getAllSlashCommands(): { name: string; usage?: string; description: string }[] {
	const aiCommands = getAiCommandNames().map(name => {
		const cmd = commands.get(name)!;
		return { name: `/${name}`, description: cmd.description };
	});
	return [...BUILTIN_SLASH_COMMANDS, ...aiCommands];
}

/**
 * All known slash command names (with leading slash), lower-cased for matching.
 */
export function getAllSlashCommandNames(): string[] {
	return getAllSlashCommands().map(c => c.name);
}

/**
 * All known slash commands (AI + built-in) for frontend completion.
 * AI commands are pulled from the registry; built-in commands are static.
 */
export function getSlashCommandCompletions(prefix: string): { name: string; description: string }[] {
	const lowerPrefix = prefix.toLowerCase();
	return getAllSlashCommands().filter(c => c.name.toLowerCase().startsWith(lowerPrefix));
}

/** Levenshtein edit distance between two strings (for "did you mean" ranking). */
function editDistance(a: string, b: string): number {
	const m = a.length;
	const n = b.length;
	if (m === 0) return n;
	if (n === 0) return m;
	let prev = Array.from({ length: n + 1 }, (_, i) => i);
	let curr = new Array<number>(n + 1);
	for (let i = 1; i <= m; i++) {
		curr[0] = i;
		for (let j = 1; j <= n; j++) {
			const cost = a[i - 1] === b[j - 1] ? 0 : 1;
			curr[j] = Math.min(curr[j - 1] + 1, prev[j] + 1, prev[j - 1] + cost);
		}
		[prev, curr] = [curr, prev];
	}
	return prev[n];
}

/**
 * True when `input` looks like a slash-command invocation (a bare `/word` first
 * token, e.g. `/ai`, `/claude foo`) rather than an absolute path (`/usr/bin/ls`)
 * or a lone slash. Only such shapes are candidates for "unknown command".
 */
export function isSlashCommandShape(input: string): boolean {
	const first = input.trim().split(/\s+/)[0] ?? '';
	return /^\/[a-zA-Z][\w-]*$/.test(first);
}

/**
 * Classify a slash-shaped command that no dispatcher handled. Returns the
 * offending command name plus the closest known commands ("did you mean"),
 * or `null` when the input is not slash-shaped or is actually a known command
 * (in which case the caller should not report it as unknown).
 */
export function classifyUnknownSlashCommand(
	input: string,
): { name: string; suggestions: string[] } | null {
	if (!isSlashCommandShape(input)) return null;
	const name = input.trim().split(/\s+/)[0];
	const lower = name.toLowerCase();

	const known = getAllSlashCommandNames();
	if (known.some(k => k.toLowerCase() === lower)) return null;

	// Only surface high-confidence suggestions so we never mislead: a prefix
	// completion (typed a valid start), or a near-exact typo. The distance
	// budget scales down for very short names (e.g. "/ai") where any two known
	// commands look equally close — there, only a real prefix/1-edit match counts.
	const bare = lower.slice(1);
	const budget = bare.length <= 3 ? 1 : 2;
	const suggestions = known
		.map(k => {
			const kbare = k.slice(1).toLowerCase();
			const isPrefix = kbare.startsWith(bare) || bare.startsWith(kbare);
			return { k, d: editDistance(bare, kbare), isPrefix };
		})
		.filter(({ d, isPrefix }) => isPrefix || d <= budget)
		// Prefix matches first, then by edit distance, then alphabetically for stability.
		.sort((a, b) => Number(b.isPrefix) - Number(a.isPrefix) || a.d - b.d || a.k.localeCompare(b.k))
		.slice(0, 3)
		.map(({ k }) => k);

	return { name, suggestions };
}

// --- Built-in AI commands ---

registerAiCommand({
	name: 'summarize',
	description: 'Summarize text using AI',
	buildSystemPrompt: () =>
		'You are a concise summarizer. Produce a clear, well-structured summary of the provided text. ' +
		'Use bullet points for key takeaways when appropriate. Keep the summary significantly shorter than the original.',
	buildUserMessage: (input: string) =>
		`Please summarize the following:\n\n${input}`,
});

registerAiCommand({
	name: 'explain',
	description: 'Explain code, errors, or technical concepts',
	buildSystemPrompt: () =>
		'You are a clear technical explainer. Break down the provided code, error message, or concept ' +
		'into plain language. Use short paragraphs and examples where helpful. ' +
		'Assume the reader is a developer who needs context, not a beginner tutorial.',
	buildUserMessage: (input: string) =>
		`Please explain the following:\n\n${input}`,
});

registerAiCommand({
	name: 'fix',
	description: 'Suggest fixes for errors or broken code',
	buildSystemPrompt: () =>
		'You are a precise code fixer. Analyze the provided code or error and suggest a concrete fix. ' +
		'Show the corrected code with a brief explanation of what was wrong and why the fix works. ' +
		'If multiple fixes are possible, present the simplest one first.',
	buildUserMessage: (input: string) =>
		`Please suggest a fix for the following:\n\n${input}`,
});

registerAiCommand({
	name: 'translate',
	description: 'Translate between programming or natural languages',
	buildSystemPrompt: () =>
		'You are a language translator. If the input is code, translate it to the target programming language ' +
		'preserving logic and idioms. If the input is natural language, translate it to the target language. ' +
		'The user will specify the target language in their input (e.g. "to Python:" or "to Spanish:"). ' +
		'Produce only the translated output without commentary unless clarification is needed.',
	buildUserMessage: (input: string) =>
		`Please translate the following:\n\n${input}`,
});

registerAiCommand({
	name: 'rewrite',
	description: 'Rewrite or refactor code and text',
	buildSystemPrompt: () =>
		'You are a skilled editor and refactorer. Rewrite the provided code or text according to any ' +
		'instructions the user includes (e.g. "make it shorter", "use async/await", "more formal tone"). ' +
		'If no specific instructions are given, improve clarity and readability while preserving meaning.',
	buildUserMessage: (input: string) =>
		`Please rewrite the following:\n\n${input}`,
});

registerAiCommand({
	name: 'extract',
	description: 'Extract structured data from text, logs, or JSON',
	buildSystemPrompt: () =>
		'You are a data extraction specialist. Parse the provided text, log output, JSON, or table and ' +
		'extract structured data from it. Output the result as clean, well-formatted structured data ' +
		'(JSON, CSV, or a markdown table depending on what fits best). ' +
		'If the user specifies a format, use that format.',
	buildUserMessage: (input: string) =>
		`Please extract structured data from the following:\n\n${input}`,
});

/**
 * The text `/help` prints, built from the same list completion uses — it was a second hand-kept
 * list, and the two had drifted (`/help` lacked /acp, /report and /ls; completion lacked /browser).
 */
export function slashHelpText(): string {
	const rows = getAllSlashCommands().map((c) => [c.usage ? `${c.name} ${c.usage}` : c.name, c.description]);
	const width = Math.max(...rows.map(([u]) => u.length)) + 2;
	return ['Commands:', ...rows.map(([u, d]) => `  ${u.padEnd(width)}${d}`)].join('\n');
}
