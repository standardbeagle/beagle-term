import { flushSync } from 'svelte';
import { on, onConnectionChange, send } from './messages';
import { correlationOf, tryRequest } from './rpc';
import { LIST_NOT_LOADED } from './ui-prefs';
import { isThreadMode, type ThreadMode } from './chat-queue';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { themeStore } from '$lib/theme/theme.svelte';
import { typographyStore } from '$lib/theme/typography.svelte';
import { mergeRules, type ResumeRule } from '$lib/utils/process-resume';
import { isClipboardPolicy, type ClipboardPolicy } from '$lib/utils/osc52';
import { autoContinueSetting } from '$lib/stores/auto-continue.svelte';
import { motion, isMotionPreference, type MotionPreference } from '$lib/stores/motion.svelte';
import { acpPermissionDefault, parseAcpPermission, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
import {
  DEFAULT_SHELL_TITLE, DEFAULT_TERMINAL_TITLE, normalizeTileTitleTemplate
} from '$lib/utils/tile-title';
import {
  DEFAULT_TYPOGRAPHY, clampFontSize, clampLineHeight, parseStoredNumber, type Typography
} from '$lib/theme/typography';

/**
 * Global user settings — the backing state for the Settings screen.
 *
 * Persisted through the existing `ui:pref:*` key-value channel (SessionStore on the
 * backend), NOT browser localStorage (per the no-local-storage rule). This store is a
 * singleton: settings are app-global, not per-desktop, so it survives desktop switches.
 *
 * Designed to grow: add a key constant + a typed field + a getter/setter and it shows up
 * for any consumer. The Settings screen is just one such consumer.
 */

export type InputPosition = 'top' | 'bottom';

/** A stored rule list that is not valid JSON, or has malformed entries, loses only those entries. */
export function parseResumeRules(value: string | null): ResumeRule[] {
  if (!value) return [];
  try {
    const parsed: unknown = JSON.parse(value);
    if (!Array.isArray(parsed)) return [];
    return parsed.filter((r): r is ResumeRule =>
      !!r && typeof r.id === 'string' && r.id.length > 0
      && typeof r.match === 'string' && typeof r.resume === 'string');
  } catch {
    return [];
  }
}

/**
 * Where the default `~/.psbashrc` comes from when you open a session on a machine that
 * does not have its own:
 * - `none`: do nothing (only the target machine's own ~/.psbashrc is used, if present).
 * - `home`: use the GUI host's own ~/.psbashrc as the default to apply.
 * - `path`: use the file at {@link psbashrcPath} on the GUI host.
 */
export type PsbashrcMode = 'none' | 'home' | 'path';

/**
 * Which renderer Claude Code starts on in a terminal (the daemon applies it:
 * ClaudeRendererEnvironment):
 * - `fullscreen` (default): the alternate-screen renderer, which a reattach repaints exactly;
 * - `classic`: the main-screen renderer, history in the terminal's scrollback;
 * - `off`: set nothing, Claude Code decides from its own `tui` setting.
 * A `CLAUDE_CODE_NO_FLICKER` / `CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN` or `BEAGLE_CLAUDE_TUI` in the
 * terminal's environment wins over this. Sent on `sm:connect`, so it reaches terminals opened after
 * the session next connects (a new desktop or a reload).
 */
export type ClaudeTui = 'fullscreen' | 'classic' | 'off';

export function isClaudeTui(value: string | null | undefined): value is ClaudeTui {
  return value === 'fullscreen' || value === 'classic' || value === 'off';
}

const KEY_APPEARANCE = 'settings.appearance.mode';
/** Settings → Appearance → Motion: auto (the host decides from the machine) / always / never. The host is told it. */
const KEY_MOTION = 'settings.appearance.motion';
const KEY_UI_FAMILY = 'settings.font.uiFamily';
const KEY_MONO_FAMILY = 'settings.font.monoFamily';
const KEY_UI_SIZE = 'settings.font.uiSize';
const KEY_TERM_SIZE = 'settings.font.terminalSize';
const KEY_TERM_LINE_HEIGHT = 'settings.font.terminalLineHeight';

/**
 * Diagnostics the app shows about ITSELF rather than about your work — currently the agent
 * silence reporting ("No output from the agent for 42s"). Off by default: it answers "is this
 * thinking or wedged?", which is a question you only ask when something looks wrong, and the
 * rest of the time it is a clock ticking at you mid-conversation.
 *
 * A user setting rather than a dev-build flag, because the moment you need it is when an agent
 * has gone quiet in the INSTALLED app, and a diagnostic that only exists in a dev build is not
 * available then.
 */
const KEY_DEBUG_DIAGNOSTICS = 'settings.debug.diagnostics';

/** Play a short chime when a terminal or agent starts waiting on you while you are not looking. */
const KEY_ATTENTION_SOUND = 'settings.attention.sound';

/**
 * What a program in a terminal may do to the clipboard through OSC 52, after Ghostty: writing
 * defaults to allow (it is how tmux/vim copy over SSH), reading defaults to ask (it would hand
 * your clipboard to whatever is printing to the terminal).
 */
const KEY_CLIPBOARD_WRITE = 'settings.clipboard.write';
const KEY_CLIPBOARD_READ = 'settings.clipboard.read';

/**
 * The smart `cd` (docs/features/smart-cd.md), which the daemon on each host applies (SmartCdEngine):
 * - `on` (default): zoxide where the host has it, else BeagleTerm's own frecency record;
 * - `zoxide`: zoxide only where it is installed, plain `cd` elsewhere;
 * - `off`: plain `cd`, nothing recorded.
 * Sent on `sm:connect`, so it reaches a host when a session next connects to it.
 */
export type SmartCdMode = 'on' | 'zoxide' | 'off';

export function isSmartCdMode(value: string | null | undefined): value is SmartCdMode {
  return value === 'on' || value === 'zoxide' || value === 'off';
}

const KEY_INPUT_POSITION = 'settings.inputPosition';
const KEY_PSBASHRC_MODE = 'settings.psbashrc.mode';
const KEY_PSBASHRC_PATH = 'settings.psbashrc.path';
/** Read by the GUI backend too (SmConnectHandler.ClaudeTuiKey). */
const KEY_CLAUDE_TUI = 'settings.claude.tui';
/** Read by the GUI backend too (SmConnectHandler.ClaudeThreadsKey). */
const KEY_CLAUDE_THREADS = 'settings.claude.threads';
/** Sends text to a model before the user sends it, so it is off until the user switches it on. */
const KEY_CLAUDE_THREAD_HINT = 'settings.claude.threadHint';
/** Read by the GUI backend too (SmConnectHandler.SmartCdKey). */
const KEY_SMART_CD = 'settings.console.smartCd';
/** Read by the GUI backend too (CompressedOutputWish.PreferenceKey). */
const KEY_COMPRESS_OUTPUT = 'settings.console.compressOutput';

/** Continue a chat or terminal an upgrade cut off mid-turn once it is back ('0' off; on by default). See auto-continue.svelte.ts. */
const KEY_AUTO_CONTINUE = 'settings.agents.autoContinue';

/** The permission level a new /acp chat starts at when nothing more specific applies. See acp-permission.svelte.ts. */
const KEY_ACP_PERMISSION = 'settings.agents.acpPermission';

/**
 * Tile header title templates (tile-title.ts): one for a terminal's own header (an xterm block, a terminal tile), one
 * for a console pane's header (the CLI wrapper). Empty or missing means the default.
 */
const KEY_TILE_TITLE_TERMINAL = 'settings.tileTitle.terminal';
const KEY_TILE_TITLE_SHELL = 'settings.tileTitle.shell';

/** Which header a title template is for. */
export type TileTitleKind = 'terminal' | 'shell';

/** User resume rules (JSON array of {@link ResumeRule}); layered over the built-ins. */
const KEY_RESUME_RULES = 'settings.resume.rules';

/**
 * Enhanced-command rules, as text only the session's host reads (docs/features/enhanced-commands.md). The backend sends
 * it with a typed command (StoredEnhancedRules.cs names this key too).
 */
const KEY_ENHANCED_COMMANDS = 'settings.console.enhancedCommands';

const ALL_KEYS = [
  KEY_ENHANCED_COMMANDS,
  KEY_RESUME_RULES, KEY_AUTO_CONTINUE, KEY_ACP_PERMISSION,
  KEY_DEBUG_DIAGNOSTICS, KEY_ATTENTION_SOUND, KEY_CLIPBOARD_WRITE, KEY_CLIPBOARD_READ,
  KEY_INPUT_POSITION, KEY_PSBASHRC_MODE, KEY_PSBASHRC_PATH, KEY_CLAUDE_TUI, KEY_CLAUDE_THREADS, KEY_CLAUDE_THREAD_HINT, KEY_SMART_CD, KEY_COMPRESS_OUTPUT,
  KEY_APPEARANCE, KEY_MOTION, KEY_UI_FAMILY, KEY_MONO_FAMILY,
  KEY_UI_SIZE, KEY_TERM_SIZE, KEY_TERM_LINE_HEIGHT,
  KEY_TILE_TITLE_TERMINAL, KEY_TILE_TITLE_SHELL
] as const;

function createSettingsStore() {
  let enhancedCommands = $state<string | null>(null);
  let inputPosition = $state<InputPosition>('bottom');
  let debugDiagnostics = $state(false);
  let attentionSound = $state(false);
  let clipboardWrite = $state<ClipboardPolicy>('allow');
  let clipboardRead = $state<ClipboardPolicy>('ask');
  /**
   * Appearance and typography are STORED here and APPLIED by themeStore/typographyStore.
   * One owner of the `ui:pref:*` channel, one owner of the DOM side — so a settings screen can
   * preview a font by calling the applier directly without writing anything, and a stored value
   * can be replayed at startup without the appliers knowing persistence exists.
   */
  let appearanceMode = $state<string>('system');
  let motionPreference = $state<MotionPreference>('auto');
  let typography = $state<Typography>({ ...DEFAULT_TYPOGRAPHY });
  let psbashrcMode = $state<PsbashrcMode>('none');
  let psbashrcPath = $state('');
  let claudeTui = $state<ClaudeTui>('fullscreen');
  let claudeThreads = $state<ThreadMode>('ask');
  let claudeThreadHint = $state(false);
  let smartCd = $state<SmartCdMode>('on');
  let compressOutput = $state(true);
  let resumeRules = $state<ResumeRule[]>([]);
  let tileTitleTerminal = $state(DEFAULT_TERMINAL_TITLE);
  let tileTitleShell = $state(DEFAULT_SHELL_TITLE);

  let initialized = false;
  let loaded = $state(false);
  let unsubs: Array<() => void> = [];
  let abort: AbortController | null = null;
  /** Keys whose stored value (or its absence) is known. A key whose load failed is not among them. */
  const known = new Set<string>();
  /** What the user chose while a key's stored value was still on its way: it wins over that value, and is saved then. */
  const chosen = new Map<string, string>();

  /**
   * Apply a stored typography value WITHOUT persisting it. The load path must never write back:
   * `persist` is gated on `loaded`, but a stored value echoing straight out again is a write
   * loop waiting for the gate to open, and it would also stamp defaults over values that had not
   * arrived yet.
   */
  function applyTypography(patch: Partial<Typography>) {
    typography = { ...typography, ...patch };
    typographyStore.apply(typography);
  }

  /** Apply one stored value to in-memory state. Never persists (see applyTypography). */
  function applyStored(key: string, value: string | null) {
    switch (key) {
      case KEY_ENHANCED_COMMANDS:
        enhancedCommands = value || null;
        break;
      case KEY_RESUME_RULES:
        resumeRules = parseResumeRules(value);
        break;
      case KEY_TILE_TITLE_TERMINAL:
        tileTitleTerminal = normalizeTileTitleTemplate(value, DEFAULT_TERMINAL_TITLE);
        break;
      case KEY_TILE_TITLE_SHELL:
        tileTitleShell = normalizeTileTitleTemplate(value, DEFAULT_SHELL_TITLE);
        break;
      case KEY_AUTO_CONTINUE:
        autoContinueSetting.apply(value !== '0');
        break;
      case KEY_ACP_PERMISSION:
        acpPermissionDefault.apply(parseAcpPermission(value) ?? 'ask');
        break;
      case KEY_DEBUG_DIAGNOSTICS:
        debugDiagnostics = value === '1';
        break;
      case KEY_ATTENTION_SOUND:
        attentionSound = value === '1';
        break;
      case KEY_CLIPBOARD_WRITE:
        if (isClipboardPolicy(value)) clipboardWrite = value;
        break;
      case KEY_CLIPBOARD_READ:
        if (isClipboardPolicy(value)) clipboardRead = value;
        break;
      case KEY_INPUT_POSITION:
        if (value === 'top' || value === 'bottom') inputPosition = value;
        break;
      case KEY_PSBASHRC_MODE:
        if (value === 'none' || value === 'home' || value === 'path') psbashrcMode = value;
        break;
      case KEY_PSBASHRC_PATH:
        if (value != null) psbashrcPath = value;
        break;
      case KEY_CLAUDE_TUI:
        if (isClaudeTui(value)) claudeTui = value;
        break;
      case KEY_CLAUDE_THREADS:
        if (isThreadMode(value)) claudeThreads = value;
        break;
      case KEY_CLAUDE_THREAD_HINT:
        claudeThreadHint = value === '1';
        break;
      case KEY_SMART_CD:
        if (isSmartCdMode(value)) smartCd = value;
        break;
      case KEY_COMPRESS_OUTPUT:
        compressOutput = value !== '0';
        break;
      case KEY_APPEARANCE:
        if (value) { appearanceMode = value; themeStore.setMode(value); }
        break;
      case KEY_MOTION:
        if (isMotionPreference(value)) { motionPreference = value; motion.setPreference(value); }
        break;
      case KEY_UI_FAMILY:
        if (value) applyTypography({ uiFamily: value });
        break;
      case KEY_MONO_FAMILY:
        if (value) applyTypography({ monoFamily: value });
        break;
      case KEY_UI_SIZE:
        applyTypography({ uiSize: clampFontSize(parseStoredNumber(value, DEFAULT_TYPOGRAPHY.uiSize)) });
        break;
      case KEY_TERM_SIZE:
        applyTypography({ terminalSize: clampFontSize(parseStoredNumber(value, DEFAULT_TYPOGRAPHY.terminalSize)) });
        break;
      case KEY_TERM_LINE_HEIGHT:
        applyTypography({
          terminalLineHeight: clampLineHeight(parseStoredNumber(value, DEFAULT_TYPOGRAPHY.terminalLineHeight))
        });
        break;
    }
  }

  /**
   * Saves a choice of the user's. Until the key has settled it is held: the stored value is about to be applied, and
   * must neither replace the choice on screen nor be left standing in the store.
   */
  function persist(key: string, value: string) {
    if (!initialized) return;
    if (!settled.has(key)) {
      chosen.set(key, value);
      return;
    }
    // Saved is known: a later retry of a load that failed has nothing to add.
    known.add(key);
    send('ui:pref:set', { key, value });
  }

  /** Keys that have an answer or have given up waiting for one. */
  const settled = new Set<string>();
  /** Asks for one key's stored value again; null outside initialize … cleanup. */
  let reload: ((key: string) => void) | null = null;

  /**
   * Whether a value that is edited as a whole (a list, a text) may be written: only over one that was read. Written over
   * one that never arrived, it would delete what is stored.
   */
  function mayReplace(key: string): boolean {
    if (known.has(key) || !initialized) return true;
    // "Try again in a moment" has to come true: a load that failed with the link up is not asked again by itself.
    if (settled.has(key)) reload?.(key);
    notificationStore.showToast(
      'Not changed', LIST_NOT_LOADED, 'warning',
      { groupKey: 'settings:not-loaded' }
    );
    return false;
  }

  return {
    get inputPosition() { return inputPosition; },
    get debugDiagnostics() { return debugDiagnostics; },
    get attentionSound() { return attentionSound; },
    get agentAutoContinue() { return autoContinueSetting.enabled; },
    get acpPermissionDefault(): AcpPermissionLevel { return acpPermissionDefault.level; },
    get clipboardWrite() { return clipboardWrite; },
    get clipboardRead() { return clipboardRead; },
    get appearanceMode() { return appearanceMode; },
    get motionPreference() { return motionPreference; },
    setMotionPreference(value: MotionPreference) {
      motionPreference = value;
      motion.setPreference(value);
      persist(KEY_MOTION, value);
    },
    get typography() { return typography; },
    get psbashrcMode() { return psbashrcMode; },
    get psbashrcPath() { return psbashrcPath; },
    get claudeTui() { return claudeTui; },
    get claudeThreads() { return claudeThreads; },
    get claudeThreadHint() { return claudeThreadHint; },
    get smartCd() { return smartCd; },
    get compressOutput() { return compressOutput; },
    /** A terminal's own header title (an xterm block, a terminal tile): `DEFAULT_TERMINAL_TITLE` by default. */
    get tileTitleTerminal() { return tileTitleTerminal; },
    /** A console pane's header title (the CLI wrapper): `{name} {host}` by default. */
    get tileTitleShell() { return tileTitleShell; },
    /** Set a header's title template; empty restores the default. */
    setTileTitle(kind: TileTitleKind, value: string) {
      if (kind === 'terminal') {
        tileTitleTerminal = normalizeTileTitleTemplate(value, DEFAULT_TERMINAL_TITLE);
        persist(KEY_TILE_TITLE_TERMINAL, tileTitleTerminal);
      } else {
        tileTitleShell = normalizeTileTitleTemplate(value, DEFAULT_SHELL_TITLE);
        persist(KEY_TILE_TITLE_SHELL, tileTitleShell);
      }
    },
    /** The user's own resume rules (the built-ins are not in this list). */
    /** The stored enhanced-command rules, unread; null for the built-ins alone. Edited through enhanced-commands.ts. */
    get enhancedCommands() { return enhancedCommands; },
    setEnhancedCommands(text: string | null) {
      if (!mayReplace(KEY_ENHANCED_COMMANDS)) return;
      enhancedCommands = text;
      persist(KEY_ENHANCED_COMMANDS, text ?? '');
    },
    get resumeRules() { return resumeRules; },
    /** Built-ins with the user's rules layered on top: what a restart actually consults. */
    get effectiveResumeRules(): ResumeRule[] { return mergeRules(resumeRules); },
    setResumeRules(rules: ResumeRule[]) {
      if (!mayReplace(KEY_RESUME_RULES)) return;
      resumeRules = rules;
      persist(KEY_RESUME_RULES, JSON.stringify(rules));
    },
    /** True once stored values have been loaded from the backend. */
    get loaded() { return loaded; },

    /** Pick the colour scheme: 'system' to follow the OS, or a theme id to pin it. */
    setAppearanceMode(value: string) {
      appearanceMode = value;
      themeStore.setMode(value);
      persist(KEY_APPEARANCE, value);
    },

    /**
     * Change one or more typography fields. Applied immediately and then persisted, so the
     * Settings screen needs no separate "preview" path — what you see is already what is saved.
     */
    setTypography(patch: Partial<Typography>) {
      const next: Typography = {
        ...typography,
        ...patch,
        ...(patch.uiSize !== undefined ? { uiSize: clampFontSize(patch.uiSize) } : {}),
        ...(patch.terminalSize !== undefined ? { terminalSize: clampFontSize(patch.terminalSize) } : {}),
        ...(patch.terminalLineHeight !== undefined
          ? { terminalLineHeight: clampLineHeight(patch.terminalLineHeight) } : {})
      };
      typography = next;
      typographyStore.apply(next);
      if (patch.uiFamily !== undefined) persist(KEY_UI_FAMILY, next.uiFamily);
      if (patch.monoFamily !== undefined) persist(KEY_MONO_FAMILY, next.monoFamily);
      if (patch.uiSize !== undefined) persist(KEY_UI_SIZE, String(next.uiSize));
      if (patch.terminalSize !== undefined) persist(KEY_TERM_SIZE, String(next.terminalSize));
      if (patch.terminalLineHeight !== undefined) {
        persist(KEY_TERM_LINE_HEIGHT, String(next.terminalLineHeight));
      }
    },

    /** Back to the shipped defaults, appearance included. */
    resetAppearance() {
      this.setAppearanceMode('system');
      this.setTypography({ ...DEFAULT_TYPOGRAPHY });
    },

    setDebugDiagnostics(value: boolean) {
      debugDiagnostics = value;
      persist(KEY_DEBUG_DIAGNOSTICS, value ? '1' : '0');
    },

    setAgentAutoContinue(value: boolean) {
      autoContinueSetting.apply(value);
      persist(KEY_AUTO_CONTINUE, value ? '1' : '0');
    },

    setAcpPermissionDefault(value: AcpPermissionLevel) {
      acpPermissionDefault.apply(value);
      persist(KEY_ACP_PERMISSION, value);
    },

    setAttentionSound(value: boolean) {
      attentionSound = value;
      persist(KEY_ATTENTION_SOUND, value ? '1' : '0');
    },

    setClipboardWrite(value: ClipboardPolicy) {
      clipboardWrite = value;
      persist(KEY_CLIPBOARD_WRITE, value);
    },
    setClipboardRead(value: ClipboardPolicy) {
      clipboardRead = value;
      persist(KEY_CLIPBOARD_READ, value);
    },

    setInputPosition(value: InputPosition) {
      inputPosition = value;
      persist(KEY_INPUT_POSITION, value);
    },
    setClaudeTui(value: ClaudeTui) {
      claudeTui = value;
      persist(KEY_CLAUDE_TUI, value);
    },
    setClaudeThreads(value: ThreadMode) {
      claudeThreads = value;
      persist(KEY_CLAUDE_THREADS, value);
    },
    setClaudeThreadHint(value: boolean) {
      claudeThreadHint = value;
      persist(KEY_CLAUDE_THREAD_HINT, value ? '1' : '0');
    },
    /** Whether SSH hosts are asked for compressed terminal output. Counts when a host next connects. */
    setCompressOutput(value: boolean) {
      compressOutput = value;
      persist(KEY_COMPRESS_OUTPUT, value ? '1' : '0');
    },

    setSmartCd(value: SmartCdMode) {
      smartCd = value;
      persist(KEY_SMART_CD, value);
    },
    setPsbashrcMode(value: PsbashrcMode) {
      psbashrcMode = value;
      persist(KEY_PSBASHRC_MODE, value);
    },
    setPsbashrcPath(value: string) {
      psbashrcPath = value;
      persist(KEY_PSBASHRC_PATH, value);
    },

    /** Subscribe to stored values and request them. Idempotent; call once from App. */
    initialize() {
      if (initialized) return;
      initialized = true;
      loaded = false;
      known.clear();
      settled.clear();
      chosen.clear();
      abort = new AbortController();
      const signal = abort.signal;

      // The backend answers a rejected set with `ui:pref:error` and no correlation id (a set has
      // no reply to match). Failed GETs arrive correlated and are handled where they settle, so
      // only uncorrelated errors toast here — otherwise one failure would report twice.
      unsubs.push(on<{ error?: string }>('ui:pref:error', (p) => {
        if (correlationOf(p) !== null) return;
        const detail = p?.error ?? 'unknown error';
        console.error(`[settings] preference store error: ${detail}`);
        notificationStore.showToast(
          'Setting not saved',
          `${detail} — the value shown will not survive a restart`,
          'error',
          { demand: 'Outcome', groupKey: 'settings:save-failed' }
        );
      }));

      // One correlated get per key. A reply is matched to ITS key by correlation id, and a key
      // that fails (error, timeout, dropped link) is settled with its default rather than left
      // pending, so that changes to it are saved, and is asked for again on the next connection.
      const settleKey = (key: string, value: string | null, failure?: string) => {
        if (signal.aborted) return;
        const first = !settled.has(key);
        settled.add(key);
        const choice = chosen.get(key);
        chosen.delete(key);
        // Outside Svelte's event context (promise continuation), so $state mutations need
        // flushSync or the `loaded` gate won't update. See .claude/rules/flush-sync.md.
        if (choice !== undefined) {
          persist(key, choice);
        } else if (failure === undefined && !known.has(key)) {
          known.add(key);
          applyStored(key, value);
        }
        if (settled.size >= ALL_KEYS.length) loaded = true;
        flushSync();
        // Said once: a load that is tried again on the next connection does not report again.
        if (failure !== undefined && first) {
          console.error(`[settings] could not load ${key}: ${failure}`);
          notificationStore.showToast(
            'Setting not loaded',
            `${failure} — using the default for now`,
            'warning',
            { groupKey: 'settings:load-failed' }
          );
        }
      };

      const asking = new Set<string>();
      const load = (key: string) => {
        if (asking.has(key)) return;
        asking.add(key);
        void tryRequest<{ key: string; value: string | null }>(
          'ui:pref:get', { key },
          { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
        ).then((outcome) => {
          asking.delete(key);
          if (outcome.ok) settleKey(key, outcome.value.value ?? null);
          else if (outcome.error.code !== 'aborted') settleKey(key, null, outcome.error.message);
        });
      };
      reload = load;
      for (const key of ALL_KEYS) load(key);
      // A link that dropped during the load left defaults on screen for the life of the page, over what is stored.
      unsubs.push(onConnectionChange((change) => {
        if (change.status !== 'connected') return;
        for (const key of ALL_KEYS) if (settled.has(key) && !known.has(key)) load(key);
      }));
    },
    cleanup() {
      abort?.abort();
      abort = null;
      reload = null;
      for (const unsub of unsubs.splice(0)) unsub();
      initialized = false;
    },
  };
}

export const settingsStore = createSettingsStore();
