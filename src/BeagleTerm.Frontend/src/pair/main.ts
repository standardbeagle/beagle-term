/**
 * `/pair` (docs/design/web-client/W3-contract.md §2.1): the page the desktop's QR code opens. The code is in the
 * fragment (`#c=<code>`), which a browser never sends to a server; it is read once and dropped from the address
 * bar and history before anything else happens. The page then makes this device's key, asks the host to pair,
 * shows the fingerprint the desktop's card also shows, and on approval signs in and goes to `/m/`.
 */
import './pair.css';
import { ensureDeviceSession, loadDevice, pairDevice, PairError } from '$lib/web/device-auth';

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;

const MESSAGES: Record<string, string> = {
  'bad-code': 'This pairing code is not valid any more. Make a new one in BeagleTerm on your computer.',
  busy: 'Another device is pairing with this code right now. Try again in a moment.',
  'rate-limited': 'Too many attempts. Wait a minute and try again.',
  'too-many-devices': 'BeagleTerm already has the most devices it allows. Remove one in Settings → Remote access.',
  denied: 'The pairing was declined on your computer.',
  expired: 'Nobody answered on your computer in time. Make a new code and try again.',
  'fingerprint-mismatch':
    "The code from your computer does not match this device's key. Pairing stopped. Make a new code and try again.",
  unavailable: 'BeagleTerm could not ask your computer. Is BeagleTerm running?',
  offline: 'Could not reach BeagleTerm. Check your connection and try again.',
};

function status(text: string, kind: 'info' | 'error' = 'info') {
  const el = $('pair-status');
  el.textContent = text;
  el.dataset.kind = kind;
}

function defaultLabel(): string {
  const ua = navigator.userAgent;
  if (/iPhone/.test(ua)) return 'iPhone';
  if (/iPad/.test(ua)) return 'iPad';
  if (/Android/.test(ua)) return 'Android phone';
  return 'Browser';
}

/** The code from `#c=…`, removed from the URL at once. */
function takeCode(): string | null {
  const match = /(?:^#|&)c=([0-9a-z]{26})(?:&|$)/.exec(location.hash);
  history.replaceState(null, '', location.pathname);
  return match ? match[1] : null;
}

async function main() {
  const code = takeCode();
  if (!code) {
    if ((await loadDevice()) && (await ensureDeviceSession()) === 'ok') {
      location.replace('/m/');
      return;
    }
    status('Open this page from the QR code in BeagleTerm → Settings → Remote access on your computer.', 'error');
    return;
  }

  const form = $<HTMLFormElement>('pair-form');
  const input = $<HTMLInputElement>('pair-label');
  input.value = defaultLabel();
  form.classList.remove('hidden');
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const label = input.value.trim();
    if (!label) return;
    $<HTMLButtonElement>('pair-go').disabled = true;
    status('Asking your computer…');
    try {
      await pairDevice(code, label, {
        onPending: (fingerprint) => {
          form.classList.add('hidden');
          $('pair-intro').classList.add('hidden');
          $('pair-fingerprint').textContent = fingerprint;
          $('pair-wait').classList.remove('hidden');
          status('Waiting for you to allow it on your computer…');
        },
      });
      status('Paired.');
      location.replace('/m/');
    } catch (err) {
      const code = err instanceof PairError ? err.code : 'offline';
      $('pair-wait').classList.add('hidden');
      status(MESSAGES[code] ?? 'Pairing did not work. Make a new code and try again.', 'error');
    }
  });
}

void main();
