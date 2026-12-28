/**
 * The slash-command list: completion, `/help`, and unknown-command detection ("did you mean").
 *
 * Agent chats are `/claude` and `/acp <agent>` (copilot, agy, opencode, codex, cursor, or any ACP
 * CLI). There is no `/pilot` or `/copilot`: typing either is an unknown command, and the
 * did-you-mean path may point at `/acp`.
 */

/**
 * Built-in slash commands. The single source of truth for both
 * completion and unknown-command detection — every command dispatched in
 * Terminal.svelte (handlePtySlashCommand / executeSessionCommand) must appear
 * here so it is offered in completions and never reported as "unknown".
 */
const BUILTIN_SLASH_COMMANDS: { name: string; usage?: string; description: string }[] = [
	{ name: '/x', usage: '[cmd]', description: 'Open shell (PTY) session' },
	{ name: '/tile', usage: '[cmd]', description: 'Open a command in its own desktop tab (survives reload)' },
	{ name: '/claude', usage: '[<dir> | --cwd <dir>] [prompt]', description: 'Open Claude CLI chat (in <dir> when given: ./x, ../x, ~/x, /abs/x, x/)' },
	{ name: '/acp', usage: '[--cwd <dir>] [agent]', description: 'Open an ACP agent chat (copilot, agy, opencode, codex, cursor, or any ACP CLI); bare /acp opens a picker' },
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
	{ name: '/bg', description: 'Say how to minimize an inline terminal' },
	{ name: '/fg', usage: '<id>', description: 'Foreground a session' },
	{ name: '/kill', usage: '<id>', description: 'Kill a session' },
	{ name: '/rename', usage: '<name>', description: 'Rename current session' },
	{ name: '/download', usage: '<path>', description: 'Download file from remote' },
	{ name: '/upload', usage: '[path]', description: 'Upload a file to the remote (no path: choose files)' },
	{ name: '/sync', usage: 'up [folder] [remote-dir] | down <remote-dir> [local-dir]', description: 'Copy a folder to the host (up; no path: choose folders) or from it to this computer (down)' },
	{ name: '/doctor', usage: '[host]', description: 'Run connection diagnostics' },
	{ name: '/report', description: 'Report a problem (local, nothing is sent)' },
	{ name: '/feedback', description: 'Send feedback (you review it first; GitHub issue or BeagleTerm)' },
	{ name: '/help', description: 'Show this help' },
];

/**
 * All known slash commands, each with the leading slash. Used by completion, `/help` and
 * unknown-command detection so they never disagree about what counts as a valid command.
 */
export function getAllSlashCommands(): { name: string; usage?: string; description: string }[] {
	return [...BUILTIN_SLASH_COMMANDS];
}

/**
 * All known slash command names (with leading slash), lower-cased for matching.
 */
export function getAllSlashCommandNames(): string[] {
	return getAllSlashCommands().map(c => c.name);
}

/** All known slash commands matching `prefix`, for frontend completion. */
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

/** The slash commands that start something, or read or write a file, where the prompt is. The rest are the window's own. */
const AT_PROMPT = new Set(['/x', '/claude', '/acp', '/edit', '/tile', '/task', '/ssh', '/docker', '/view', '/db',
	'/upload', '/download', '/sync']);

/** Whether `input` is a slash command that acts on the machine and folder the prompt names. */
export function runsAtPrompt(input: string): boolean {
	return AT_PROMPT.has(input.trim().split(/\s+/)[0]?.toLowerCase() ?? '');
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

/**
 * The text `/help` prints, built from the same list completion uses — it was a second hand-kept
 * list, and the two had drifted (`/help` lacked /acp, /report and /ls; completion lacked /browser).
 */
export function slashHelpText(): string {
	const rows = getAllSlashCommands().map((c) => [c.usage ? `${c.name} ${c.usage}` : c.name, c.description]);
	const width = Math.max(...rows.map(([u]) => u.length)) + 2;
	return ['Commands:', ...rows.map(([u, d]) => `  ${u.padEnd(width)}${d}`)].join('\n');
}
