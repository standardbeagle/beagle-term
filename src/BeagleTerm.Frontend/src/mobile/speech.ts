/**
 * Dictation for a reply: the Web Speech API's recognizer where the browser has one (Chrome on Android, Safari), and
 * nothing where it does not — the mic button is then not shown and the keyboard (with its own dictation key) is the
 * way in. Text is only ever put in the compose box for the user to read and send; nothing is sent by speaking.
 */

interface RecognitionResultLike {
  isFinal: boolean;
  0: { transcript: string };
}

export interface RecognitionLike {
  lang: string;
  interimResults: boolean;
  continuous: boolean;
  onresult: ((e: { resultIndex: number; results: ArrayLike<RecognitionResultLike> }) => void) | null;
  onerror: ((e: { error?: string }) => void) | null;
  onend: (() => void) | null;
  start(): void;
  stop(): void;
}

type RecognitionCtor = new () => RecognitionLike;

export function recognitionCtor(w: unknown = typeof window === 'undefined' ? undefined : window): RecognitionCtor | null {
  const g = w as { SpeechRecognition?: RecognitionCtor; webkitSpeechRecognition?: RecognitionCtor } | undefined;
  return g?.SpeechRecognition ?? g?.webkitSpeechRecognition ?? null;
}

export interface DictationHooks {
  /** The words so far: `final` is settled, `interim` may still change. */
  onText(final: string, interim: string): void;
  onEnd(error: string | null): void;
}

export interface Dictation {
  stop(): void;
}

/** What the user is told when the recognizer fails; null for an ordinary end (silence, a stop). */
export function dictationError(code: string | undefined): string | null {
  switch (code) {
    case undefined:
    case 'no-speech':
    case 'aborted':
      return null;
    case 'not-allowed':
    case 'service-not-allowed':
      return 'The microphone is not allowed for this page. Use the keyboard’s dictation instead.';
    case 'network':
      return 'Dictation needs a network connection.';
    default:
      return 'Dictation stopped.';
  }
}

/** Starts dictation; null when this browser has no recognizer. */
export function startDictation(hooks: DictationHooks, ctor: RecognitionCtor | null = recognitionCtor(), lang?: string): Dictation | null {
  if (!ctor) return null;
  const rec = new ctor();
  rec.lang = lang ?? (typeof navigator !== 'undefined' ? navigator.language : 'en-US');
  rec.interimResults = true;
  rec.continuous = false;
  let finalText = '';
  let error: string | null = null;
  rec.onresult = (e) => {
    let interim = '';
    for (let i = e.resultIndex; i < e.results.length; i++) {
      const r = e.results[i];
      if (r.isFinal) finalText += r[0].transcript;
      else interim += r[0].transcript;
    }
    hooks.onText(finalText.trim(), interim.trim());
  };
  rec.onerror = (e) => {
    error = dictationError(e.error);
  };
  rec.onend = () => hooks.onEnd(error);
  try {
    rec.start();
  } catch {
    return null;
  }
  return { stop: () => rec.stop() };
}

/** The compose text with dictated words appended (a space between, never doubled). */
export function appendDictated(before: string, words: string): string {
  if (!words) return before;
  if (!before.trim()) return words;
  return /\s$/.test(before) ? before + words : `${before} ${words}`;
}
