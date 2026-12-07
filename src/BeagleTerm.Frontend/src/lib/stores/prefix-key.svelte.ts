/**
 * The prefix key — tmux's model: press the prefix (Ctrl+B by default), then one command key.
 *
 * It exists because a focused terminal owns the keyboard (terminal-focus.ts): the app's chords
 * stand down there, so a user inside a TUI or an agent had no way to reach the app without first
 * ejecting. The prefix is the one chord that is read everywhere, terminals included; the key after
 * it is the app's, and everything else passes through untouched while the prefix is not armed.
 *
 * The prefix pressed twice sends the prefix itself to the program, as tmux does: Ctrl+B is
 * readline's backward-char and real tmux's own prefix, so a tmux running inside a terminal is
 * reached with Ctrl+B Ctrl+B. A tmux user can move the prefix instead (Settings → Terminal →
 * Prefix key: Ctrl+A, Ctrl+Space, Ctrl+], or off).
 *
 * Armed, it disarms on the next key (whatever it is), on Esc, or after PREFIX_TIMEOUT_MS. The
 * bindings themselves are keybindings.svelte.ts's `prefix` context; App.svelte dispatches them
 * through the same handler the direct chords use.
 */
import { flushSync } from 'svelte';
import { contributePreference } from '$lib/stores/preferences.svelte';
import { keybindingsStore, type KeyBinding, type PrefixAction } from '$lib/stores/keybindings.svelte';

export const PREFIX_TIMEOUT_MS = 2000;

export type PrefixChord = 'ctrl+b' | 'ctrl+a' | 'ctrl+space' | 'ctrl+]' | 'off';

export const prefixKeyPreference = contributePreference({
  id: 'keyboard.prefix',
  section: 'Terminal',
  title: 'Prefix key',
  description:
    'Press it, then one key, to reach the app from anywhere — inside a running program too ' +
    '(d: send to dock, e: into the dock, arrows: panes, n/p: desktops, ? lists them all). Pressed ' +
    'twice it sends itself to the program, so a tmux inside a terminal still gets its prefix. ' +
    'Pick another if a program you use needs this one.',
  type: 'enum',
  default: 'ctrl+b',
  values: [
    { value: 'ctrl+b', label: 'Ctrl+B', description: 'The tmux default' },
    { value: 'ctrl+a', label: 'Ctrl+A', description: 'The screen default' },
    { value: 'ctrl+space', label: 'Ctrl+Space' },
    { value: 'ctrl+]', label: 'Ctrl+]' },
    { value: 'off', label: 'Off', description: 'No prefix key' },
  ],
});

/** How the prefix chord is written for people (help, hints). */
export function prefixLabel(chord: PrefixChord): string {
  switch (chord) {
    case 'ctrl+a': return 'Ctrl+A';
    case 'ctrl+space': return 'Ctrl+Space';
    case 'ctrl+]': return 'Ctrl+]';
    case 'off': return 'Off';
    default: return 'Ctrl+B';
  }
}

/** True when `event` is `chord` (exactly Ctrl and the key; CapsLock does not matter). */
export function isPrefixChord(event: KeyboardEvent, chord: PrefixChord): boolean {
  if (chord === 'off' || !event.ctrlKey || event.shiftKey || event.altKey || event.metaKey) return false;
  const key = event.key.length === 1 ? event.key.toLowerCase() : event.key;
  switch (chord) {
    case 'ctrl+a': return key === 'a';
    case 'ctrl+space': return key === ' ' || event.code === 'Space';
    case 'ctrl+]': return key === ']';
    default: return key === 'b';
  }
}

/** What a key did to the prefix. `pass`: nothing — the key goes on as if there were no prefix. */
export type PrefixOutcome =
  | { kind: 'pass' }
  | { kind: 'armed' }
  | { kind: 'cancelled' }
  /** The prefix twice: let this keydown through, so the program receives the prefix itself. */
  | { kind: 'literal' }
  | { kind: 'command'; binding: KeyBinding<PrefixAction> }
  | { kind: 'unknown'; key: string };

const LONE_MODIFIERS = new Set(['Shift', 'Control', 'Alt', 'Meta', 'AltGraph', 'CapsLock', 'OS']);

export function createPrefixKey(chordOf: () => PrefixChord = () => prefixKeyPreference.value as PrefixChord) {
  let armed = $state(false);
  let timer: ReturnType<typeof setTimeout> | null = null;

  function setArmed(next: boolean): void {
    if (timer) { clearTimeout(timer); timer = null; }
    armed = next;
    flushSync();
    if (next) timer = setTimeout(() => setArmed(false), PREFIX_TIMEOUT_MS);
  }

  /** Feed every keydown here first (App.svelte's capture listener). */
  function handle(event: KeyboardEvent): PrefixOutcome {
    // A modifier on its own (Shift on the way to `?`) and IME composition neither arm nor disarm.
    if (event.isComposing || LONE_MODIFIERS.has(event.key)) return { kind: 'pass' };
    const chord = chordOf();
    if (!armed) {
      if (!isPrefixChord(event, chord)) return { kind: 'pass' };
      setArmed(true);
      return { kind: 'armed' };
    }
    setArmed(false);
    if (event.key === 'Escape') return { kind: 'cancelled' };
    if (isPrefixChord(event, chord)) return { kind: 'literal' };
    const binding = keybindingsStore.matchPrefixBinding(event);
    return binding ? { kind: 'command', binding } : { kind: 'unknown', key: event.key };
  }

  return {
    /** The prefix was pressed and waits for its command key (the indicator shows this). */
    get armed() { return armed; },
    /** The prefix as it is written right now (`Ctrl+B`), for the indicator and hints. */
    get label() { return prefixLabel(chordOf()); },
    handle,
    /** Disarm (window blur, a dialog taking over). */
    reset(): void { if (armed || timer) setArmed(false); },
  };
}

export const prefixKey = createPrefixKey();
