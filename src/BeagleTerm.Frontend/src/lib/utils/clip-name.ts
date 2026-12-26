/** The longest name a desktop's owner keeps (DesktopRpcHandler.MaxNameChars): over it the whole process was refused. */
export const MAX_PROCESS_NAME = 256;

/** `name` cut to `max` characters with "…", never through the middle of a character. */
export function clipName(name: string, max = MAX_PROCESS_NAME): string {
  return name.length <= max ? name : name.slice(0, max - 1).replace(/[\uD800-\uDBFF]$/, '').trimEnd() + '…';
}
