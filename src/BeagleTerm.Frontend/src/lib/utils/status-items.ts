/**
 * Status-bar items (docs/features/status-items.md) — the pure half: reading what a daemon sends, the configured
 * commands the user keeps in Settings, and how the bar fits them. The daemon decides everything about an item (its
 * text, tone, owner and what a click does); this only reads it and lays it out.
 */

export type StatusTone = 'ok' | 'warn' | 'bad' | 'info';
/** What a click does, as the daemon decided: run `click` in a new terminal, bring the owner forward, or re-run. */
/** `addons` opens Settings → Add-ons: the daemon's mark of an add-on that is not running as it should. */
export type StatusClickAction = 'run' | 'focus' | 'rerun' | 'addons';

export interface StatusItem {
  id: string;
  source: 'pushed' | 'configured' | 'addon';
  key: string | null;
  label: string | null;
  text: string;
  title: string | null;
  tone: StatusTone | null;
  click: string | null;
  clickAction: StatusClickAction;
  ownerProcessId: string | null;
  running: boolean;
  /** What a rich item carries beyond its text (status.items.rich); absent for a plain one. */
  rich?: StatusRich;
}

/** A value out of a maximum, drawn as a small bar. */
export interface StatusMeter { value: number; max: number }

/** One part of a segmented item: its own tone, tooltip and click. */
export interface StatusSegment {
  text: string;
  tone: StatusTone | null;
  title: string | null;
  click: string | null;
  icon: string | null;
  meter: StatusMeter | null;
}

export interface StatusTooltipRow { label: string; value: string | null; tone: StatusTone | null; meter: StatusMeter | null }
export interface StatusTooltipSection { heading: string | null; rows: StatusTooltipRow[]; note: string | null }

/** The rich parts of an item (docs/features/status-items.md, "Rich items"); the daemon checked and bounded each. */
export interface StatusRich {
  icon?: string | null;
  short?: string | null;
  long?: string | null;
  meter?: StatusMeter | null;
  segments: StatusSegment[];
  tooltip: StatusTooltipSection[];
}

/** An item as the bar shows it: which host it is on, and a key unique across hosts. */
export interface HostedStatusItem extends StatusItem {
  uid: string;
  sessionManagerId: string;
  hostKey: string;
  hostLabel: string;
}

const TONES = new Set<string>(['ok', 'warn', 'bad', 'info']);
const CLICKS = new Set<string>(['run', 'focus', 'rerun', 'addons']);
/** What the window keeps of one daemon's list: the daemon already bounds it, this guards a misbehaving one. */
export const MAX_ITEMS_PER_HOST = 100;

const str = (v: unknown, max: number): string | null =>
  typeof v === 'string' && v.length > 0 ? v.slice(0, max) : null;

const toneOf = (v: unknown): StatusTone | null => (typeof v === 'string' && TONES.has(v) ? (v as StatusTone) : null);
const objectOf = (v: unknown): Record<string, unknown> | null =>
  v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : null;

function meterOf(v: unknown): StatusMeter | null {
  const m = objectOf(v);
  if (!m || typeof m.value !== 'number' || !Number.isFinite(m.value)) return null;
  const max = typeof m.max === 'number' && Number.isFinite(m.max) && m.max > 0 ? m.max : 1;
  return { value: m.value, max };
}

/** How full a meter is, 0..1, whatever the daemon sent. */
export function meterFraction(m: StatusMeter): number {
  if (!(m.max > 0) || !Number.isFinite(m.value)) return 0;
  return Math.min(1, Math.max(0, m.value / m.max));
}

/** The rich parts the daemon sent, read defensively (it bounds them; this guards a misbehaving one). */
function parseRich(r: Record<string, unknown>): StatusRich | undefined {
  const segments: StatusSegment[] = [];
  if (Array.isArray(r.segments)) {
    for (const raw of r.segments.slice(0, 6)) {
      const s = objectOf(raw);
      const text = s ? str(s.text, 80) : null;
      if (!s || !text) continue;
      segments.push({ text, tone: toneOf(s.tone), title: str(s.title, 1000), click: str(s.click, 1000), icon: str(s.icon, 16), meter: meterOf(s.meter) });
    }
  }
  const tooltip: StatusTooltipSection[] = [];
  if (Array.isArray(r.tooltip)) {
    for (const raw of r.tooltip.slice(0, 8)) {
      const t = objectOf(raw);
      if (!t) continue;
      const rows: StatusTooltipRow[] = [];
      if (Array.isArray(t.rows)) {
        for (const rr of t.rows.slice(0, 12)) {
          const row = objectOf(rr);
          const label = row ? str(row.label, 80) : null;
          if (!row || !label) continue;
          rows.push({ label, value: str(row.value, 200), tone: toneOf(row.tone), meter: meterOf(row.meter) });
        }
      }
      const heading = str(t.heading, 160);
      const note = str(t.note, 400);
      if (heading || note || rows.length > 0) tooltip.push({ heading, rows, note });
    }
  }
  const rich: StatusRich = { segments, tooltip };
  const icon = str(r.icon, 16);
  const short = str(r.short, 48);
  const long = str(r.long, 200);
  const meter = meterOf(r.meter);
  if (icon) rich.icon = icon;
  if (short) rich.short = short;
  if (long) rich.long = long;
  if (meter) rich.meter = meter;
  return icon || short || long || meter || segments.length > 0 || tooltip.length > 0 ? rich : undefined;
}

export function parseStatusItem(raw: unknown): StatusItem | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const id = str(r.id, 200);
  if (!id) return null;
  const source = r.source === 'configured' || r.source === 'pushed' || r.source === 'addon' ? r.source : null;
  if (!source) return null;
  const clickAction = typeof r.clickAction === 'string' && CLICKS.has(r.clickAction)
    ? (r.clickAction as StatusClickAction)
    : source === 'configured' ? 'rerun' : 'focus';
  const rich = source === 'pushed' ? parseRich(r) : undefined;
  return {
    id,
    source,
    key: str(r.key, 64),
    label: str(r.label, 40),
    text: typeof r.text === 'string' ? r.text.slice(0, 200) : '',
    title: str(r.title, 1000),
    tone: typeof r.tone === 'string' && TONES.has(r.tone) ? (r.tone as StatusTone) : null,
    click: str(r.click, 1000),
    clickAction,
    ownerProcessId: str(r.ownerProcessId, 100),
    running: r.running === true,
    ...(rich ? { rich } : {})
  };
}

export function parseStatusItems(raw: unknown): StatusItem[] {
  if (!Array.isArray(raw)) return [];
  const out: StatusItem[] = [];
  for (const r of raw) {
    const item = parseStatusItem(r);
    if (item) out.push(item);
    if (out.length >= MAX_ITEMS_PER_HOST) break;
  }
  return out;
}

/** Roughly how wide a character of the bar's text is, and what an item takes besides its text (padding, dot, icon). */
export const CHAR_PX = 6.5;
const ITEM_CHROME_PX = 24;
const ICON_PX = 14;

/** What a structured tooltip shows: the item's own line, its sections, and what a click does. */
export interface StatusCard {
  lead: string;
  sections: StatusTooltipSection[];
  running: boolean;
  click: string;
}

export interface StatusItemDisplay {
  /** The line the bar shows. */
  text: string;
  /** The native tooltip; empty when the item has a structured one (`card`). */
  title: string;
  /** What a screen reader says: the whole text, the detail and what a click does, always. */
  label: string;
  /** What goes before a segmented item's segments: "<host> · " when items come from several hosts (the same prefix
   * `text` carries for a plain item, named by the store through the host-name rule), else empty. */
  prefix: string;
  card?: StatusCard;
}

function clickText(item: Pick<StatusItem, 'clickAction' | 'click'>): string {
  return item.clickAction === 'rerun'
    ? 'Click to run it again'
    : item.clickAction === 'addons'
      ? 'Click to open Settings → Add-ons'
    : item.clickAction === 'run' && item.click
      ? `Click to run in a new terminal: ${item.click}`
      : 'Click to show the terminal that set it';
}

/** The text a rich item shows in `roomPx`: its long variant if that fits, else its text, else its short one. */
function variantFor(item: HostedStatusItem, roomPx: number | undefined): string {
  const rich = item.rich;
  if (!rich || roomPx === undefined || !Number.isFinite(roomPx) || roomPx <= 0) return item.text;
  const chrome = ITEM_CHROME_PX + (rich.icon ? ICON_PX : 0) + (rich.meter ? 28 : 0);
  const fits = (t: string) => t.length * CHAR_PX + chrome <= roomPx;
  if (rich.long && fits(rich.long)) return rich.long;
  if (fits(item.text) || !rich.short) return item.text;
  return rich.short;
}

/**
 * The line the bar shows, and its tooltip (which always holds the whole text). `roomPx` is the room the item has, so
 * a rich item can show its long or short variant; without it, the normal text.
 */
export function itemDisplay(item: HostedStatusItem, withHost: boolean, roomPx?: number): StatusItemDisplay {
  const shown = variantFor(item, roomPx);
  const body = item.label ? (shown ? `${item.label}: ${shown}` : item.label) : shown;
  const whole = item.label ? (item.text ? `${item.label}: ${item.text}` : item.label) : item.text;
  const host = withHost ? `${item.hostLabel} · ` : '';
  const what = clickText(item);
  const lines = [`${host}${(item.rich?.long ?? whole) || item.key || ''}`];
  if (item.title) lines.push(item.title);
  if (item.running) lines.push('Running…');
  lines.push(what);
  const label = lines.join('\n');
  const text = `${host}${body || item.key || ''}`;
  if (item.rich && item.rich.tooltip.length > 0) {
    return { text, title: '', label, prefix: host, card: { lead: lines[0], sections: item.rich.tooltip, running: item.running, click: what } };
  }
  return { text, title: label, label, prefix: host };
}

/** What a click on one segment does: its own command in a new terminal, or (without one) what the item does. */
export function segmentClick(item: HostedStatusItem, segment: StatusSegment): HostedStatusItem {
  return segment.click ? { ...item, clickAction: 'run', click: segment.click } : item;
}

/** A segment's native tooltip: its own title, and what clicking it does. */
export function segmentTitle(item: HostedStatusItem, segment: StatusSegment): string {
  return [segment.title, clickText(segmentClick(item, segment))].filter(Boolean).join('\n');
}

/** How many items fit in `width` pixels, each needing at least `minItem`, leaving room for the "+N" button. */
export function itemsThatFit(count: number, width: number, minItem = 90, overflowButton = 36): number {
  if (count <= 0) return 0;
  // Not measured yet: show them all (the bar clips) rather than hide them behind +N.
  if (!Number.isFinite(width) || width <= 0) return count;
  if (count * minItem <= width) return count;
  return Math.max(0, Math.min(count - 1, Math.floor((width - overflowButton) / minItem)));
}

// ---- configured commands (Settings → Add-ons) -------------------------------------------------

/** A status-bar command the user configured: run on `host` (a connection key; `local` for this computer). */
export interface StatusCommandSetting {
  id: string;
  label: string;
  command: string;
  host: string;
  /** Seconds between runs; null runs it only on a click. */
  intervalSeconds: number | null;
  timeoutSeconds?: number;
}

export const MIN_INTERVAL_SECONDS = 2;
export const MAX_INTERVAL_SECONDS = 24 * 60 * 60;
export const MAX_TIMEOUT_SECONDS = 120;
export const MAX_STATUS_COMMANDS = 16;
const ID_RE = /^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$/;

export function parseStatusCommands(json: string): StatusCommandSetting[] {
  let raw: unknown;
  try { raw = JSON.parse(json); } catch { return []; }
  if (!Array.isArray(raw)) return [];
  const out: StatusCommandSetting[] = [];
  for (const r of raw) {
    if (!r || typeof r !== 'object') continue;
    const o = r as Record<string, unknown>;
    const s: StatusCommandSetting = {
      id: typeof o.id === 'string' ? o.id : '',
      label: typeof o.label === 'string' ? o.label : '',
      command: typeof o.command === 'string' ? o.command : '',
      host: typeof o.host === 'string' && o.host ? o.host : 'local',
      intervalSeconds: typeof o.intervalSeconds === 'number' ? o.intervalSeconds : null,
      ...(typeof o.timeoutSeconds === 'number' ? { timeoutSeconds: o.timeoutSeconds } : {})
    };
    if (validateStatusCommand(s, out) === null) out.push(s);
    if (out.length >= MAX_STATUS_COMMANDS) break;
  }
  return out;
}

/** What is wrong with `s` (beside `others`), in words for the Settings form; null when nothing is. */
export function validateStatusCommand(s: StatusCommandSetting, others: readonly StatusCommandSetting[]): string | null {
  if (!ID_RE.test(s.id)) return 'Internal id is not valid';
  if (others.some((o) => o.id === s.id)) return 'Internal id is taken';
  if (s.label.trim().length > 40) return 'Label is at most 40 characters';
  const command = s.command.trim();
  if (!command) return 'Enter the command to run';
  if (command.length > 1000 || /[\r\n\0]/.test(command)) return 'The command is one line of at most 1000 characters';
  if (!s.host) return 'Choose the host it runs on';
  if (s.intervalSeconds !== null) {
    if (!Number.isInteger(s.intervalSeconds) || s.intervalSeconds < MIN_INTERVAL_SECONDS || s.intervalSeconds > MAX_INTERVAL_SECONDS)
      return `Refresh every ${MIN_INTERVAL_SECONDS} seconds to 24 hours`;
  }
  if (s.timeoutSeconds !== undefined && (!Number.isInteger(s.timeoutSeconds) || s.timeoutSeconds < 1 || s.timeoutSeconds > MAX_TIMEOUT_SECONDS))
    return `Timeout is 1-${MAX_TIMEOUT_SECONDS} seconds`;
  return null;
}

/** What `status:configure` sends one host: the commands configured for it, as the daemon reads them. */
export function configureItemsFor(list: readonly StatusCommandSetting[], hostKey: string): object[] {
  return list.filter((s) => s.host === hostKey).map((s) => ({
    id: s.id,
    label: s.label.trim(),
    command: s.command.trim(),
    intervalSeconds: s.intervalSeconds,
    ...(s.timeoutSeconds !== undefined ? { timeoutSeconds: s.timeoutSeconds } : {})
  }));
}

/** A fresh id for a new configured command. */
export function newStatusCommandId(taken: readonly StatusCommandSetting[], random: () => string = () => Math.random().toString(36).slice(2, 10)): string {
  for (;;) {
    const id = `cmd-${random()}`;
    if (ID_RE.test(id) && !taken.some((s) => s.id === id)) return id;
  }
}
