/** Extract a human-readable summary from tool arguments. */
export function summarizeToolArgs(args: string | object | undefined): string {
  if (!args) return '';
  try {
    const parsed = typeof args === 'string' ? JSON.parse(args) : args;
    const value = parsed.pattern ?? parsed.file_path ?? parsed.command
      ?? parsed.query ?? parsed.url ?? parsed.content?.slice?.(0, 60)
      ?? Object.values(parsed).find(v => typeof v === 'string');
    const summary = String(value || '');
    return summary.length > 60 ? summary.slice(0, 57) + '...' : summary;
  } catch {
    const raw = String(args);
    return raw.length > 60 ? raw.slice(0, 57) + '...' : raw;
  }
}
