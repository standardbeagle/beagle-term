/**
 * Approving a consent card from the phone (DESIGN.md "Approvals"; W3-contract.md §2.5).
 *
 * A consent card is the session server asking the user, at the computer, whether another client may act on a
 * terminal the window holds (`UserConsent`, `force:"user"`). From the phone it takes two things the computer gives
 * and one the phone proves each time:
 *  - the device's `approve` scope (the desktop window's approval card, or Settings › Remote access);
 *  - a platform credential registered here once (`register`, from the user's tap: Face ID / a fingerprint,
 *    `userVerification: "required"`, RP ID = the ts.net host the page came from);
 *  - a FRESH assertion for every answer (`answer`): the web host's challenge is bound to that one question and that
 *    one decision, single use and short-lived, and the web host verifies it before it relays the answer.
 *
 * Nothing secret is kept here: the private key never leaves the authenticator, and the page holds no challenge past
 * the call that used it. A remote host's consent card is never answered from the phone (`remote-host`).
 */

import { holdUpdates } from './update-holds';

/** What the page needs of the browser: a seam, so vitest runs it without one. */
export interface ApprovalsEnv {
  fetch: (url: string, init?: RequestInit) => Promise<Response>;
  /** `navigator.credentials`, or null when the browser has no WebAuthn. */
  credentials: Pick<CredentialsContainer, 'create' | 'get'> | null;
  /** Whether a user-verifying platform authenticator is there (Face ID, a fingerprint). */
  platformAuthenticator: () => Promise<boolean>;
}

/** A consent card as the phone shows it (the session server's `beagle-consent-<n>` surface on one terminal). */
export interface ConsentRef {
  id: string;
  ownerProcessId: string;
  /** The host's route id; null for this computer. A remote host's card is never answered here. */
  via: string | null;
}

/**
 * Where this device stands for approvals:
 * - `unsupported`: no WebAuthn, or no platform authenticator with user verification;
 * - `not-allowed`: the computer has not given this device the approve scope;
 * - `unregistered`: allowed, but Face ID / a fingerprint is not set up here yet;
 * - `ready`.
 */
export type ApprovalState = 'unsupported' | 'not-allowed' | 'unregistered' | 'ready';

export interface ApprovalStatus {
  state: ApprovalState;
  registered: boolean;
  approve: boolean;
}

export const APPROVAL_WORDS: Record<ApprovalState, string> = {
  unsupported: 'This browser cannot verify you with Face ID or a fingerprint, so consent cards are answered on your computer.',
  'not-allowed': 'Approving from this phone is off. Turn on “Approve” for this device in Settings › Remote access on your computer.',
  unregistered: 'Set up Face ID or your fingerprint to answer “allow another client” cards from this phone.',
  ready: 'Face ID / fingerprint is set up: each answer asks for it.'
};

/** The web host's refusals, in words the card shows. */
const ANSWER_WORDS: Record<string, string> = {
  forbidden: 'This phone may not do that. Turn it on in Settings › Remote access on your computer.',
  'remote-host': 'Answer this one on that computer.',
  'not-registered': 'Set up Face ID first (bottom of the inbox).',
  'not-consent': 'This card is answered on your computer.',
  expired: 'That took too long. Try again.',
  'bad-challenge': 'That did not match this card. Try again.',
  'no-user-verification': 'Face ID or your fingerprint is needed, not only a tap.',
  'sign-count': 'This phone’s key looks copied. Set up Face ID again.',
  gone: 'This card is no longer open.',
  answered: 'Already answered elsewhere.',
  invalid: 'That answer does not fit the question.',
  'not-grantable': 'That is turned on at your computer, in Settings › Remote access.',
  unavailable: 'Your computer did not take the answer. Try again.',
  'rate-limited': 'Too many tries. Wait a minute.',
  'no-session': 'Signed out. Reload the page.'
};

export function answerWords(error: string): string {
  return ANSWER_WORDS[error] ?? 'Not verified. Try again.';
}

// --- base64url <-> bytes ---------------------------------------------------------------------------------------

export function b64url(bytes: ArrayBuffer | Uint8Array): string {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  let s = '';
  for (const b of u8) s += String.fromCharCode(b);
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export function fromB64url(s: string): Uint8Array<ArrayBuffer> {
  const b = s.replace(/-/g, '+').replace(/_/g, '/');
  const bin = atob(b + '==='.slice((b.length + 3) % 4));
  const out = new Uint8Array(new ArrayBuffer(bin.length));
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

/** An `/api/*` call: `{ ok, status, body }`, never a throw for an HTTP refusal. */
async function api(env: ApprovalsEnv, path: string, body?: unknown): Promise<{ ok: boolean; status: number; body: Record<string, unknown> }> {
  const res = await env.fetch(path, {
    method: body === undefined ? 'GET' : 'POST',
    credentials: 'same-origin',
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  let parsed: Record<string, unknown> = {};
  try {
    parsed = (await res.json()) as Record<string, unknown>;
  } catch {
    /* an empty or non-JSON body is just its status */
  }
  return { ok: res.ok, status: res.status, body: parsed };
}

const errorOf = (r: { body: Record<string, unknown>; status: number }) =>
  typeof r.body.error === 'string' ? r.body.error : `http-${r.status}`;

/** A user who cancelled the sheet, or a device that had nothing to offer: said plainly, not as a failure. */
function credentialError(e: unknown): string {
  const name = e && typeof e === 'object' && 'name' in e ? String((e as { name: unknown }).name) : '';
  if (name === 'NotAllowedError' || name === 'AbortError') return 'Cancelled.';
  if (name === 'InvalidStateError') return 'This phone is already set up.';
  return 'Face ID / fingerprint did not work. Try again.';
}

export interface Approvals {
  status(): Promise<ApprovalStatus>;
  /** Registers this phone's platform authenticator. Must be called straight from a tap. Resolves to an error in words, or null. */
  register(): Promise<string | null>;
  /** Forgets this phone's credential (the user turns it off here). */
  forget(): Promise<void>;
  /**
   * Answers one consent card one way, with a fresh assertion. Must be called straight from the tap (iOS refuses a
   * WebAuthn sheet that is not). Resolves to an error in words, or null when the computer took the answer.
   */
  answer(card: ConsentRef, allow: boolean): Promise<string | null>;
  /**
   * Answers one console prompt whose answer is a secret (a masked field, `Get-Credential`), with a fresh assertion
   * bound to that prompt; needs the Full terminal scope. Must be called straight from the tap. Resolves to an error in
   * words, or null when the computer took the answer.
   */
  answerPrompt(ref: PromptRef, answer: { values: Record<string, string> } | { choices: number[] }): Promise<string | null>;
  /**
   * Turns one of this device's scopes on, with a fresh assertion bound to that scope; needs the approve scope, and the
   * computer takes only `chats`. Must be called straight from the tap. Resolves to an error in words, or null once it is on.
   */
  turnOn(scope: string): Promise<string | null>;
}

/** A console prompt as the phone answers it: its id, and the host's route id (null for this computer). */
export interface PromptRef {
  promptId: string;
  via: string | null;
}

export function createApprovals(env: ApprovalsEnv = browserApprovalsEnv()): Approvals {
  async function supported(): Promise<boolean> {
    if (!env.credentials) return false;
    try {
      return await env.platformAuthenticator();
    } catch {
      return false;
    }
  }

  const approvals: Approvals = {
    async status() {
      const r = await api(env, '/api/webauthn');
      const registered = r.ok && r.body.registered === true;
      const approve = r.ok && r.body.approve === true;
      const state: ApprovalState = !(await supported())
        ? 'unsupported'
        : !approve
          ? 'not-allowed'
          : !registered
            ? 'unregistered'
            : 'ready';
      return { state, registered, approve };
    },

    async register() {
      if (!env.credentials) return APPROVAL_WORDS.unsupported;
      const options = await api(env, '/api/webauthn/register/options', {});
      if (!options.ok) return answerWords(errorOf(options));
      const o = options.body as {
        challenge: string;
        rp: { id: string; name: string };
        user: { id: string; name: string; displayName: string };
        pubKeyCredParams: PublicKeyCredentialParameters[];
        timeout: number;
        attestation: AttestationConveyancePreference;
        authenticatorSelection: AuthenticatorSelectionCriteria;
      };
      let credential: Credential | null;
      try {
        credential = await env.credentials.create({
          publicKey: {
            challenge: fromB64url(o.challenge),
            rp: o.rp,
            user: { ...o.user, id: fromB64url(o.user.id) },
            pubKeyCredParams: o.pubKeyCredParams,
            timeout: o.timeout,
            attestation: o.attestation,
            authenticatorSelection: o.authenticatorSelection
          }
        });
      } catch (e) {
        return credentialError(e);
      }
      const response = (credential as PublicKeyCredential | null)?.response as AuthenticatorAttestationResponse | undefined;
      if (!response?.attestationObject) return 'Face ID / fingerprint did not work. Try again.';
      const done = await api(env, '/api/webauthn/register', {
        clientDataJSON: b64url(response.clientDataJSON),
        attestationObject: b64url(response.attestationObject)
      });
      return done.ok ? null : answerWords(errorOf(done));
    },

    async forget() {
      await api(env, '/api/webauthn/forget', {});
    },

    async answer(card, allow) {
      if (card.via) return answerWords('remote-host');
      const decision = allow ? 'allow' : 'deny';
      const ask = { ownerProcessId: card.ownerProcessId, id: card.id, decision };
      return verified('/api/consent/challenge', ask, '/api/consent/answer', ask);
    },

    async answerPrompt(ref, answer) {
      if (ref.via) return answerWords('remote-host');
      const ask = { promptId: ref.promptId };
      // The secret rides only in the last request, beside the assertion that lets it through; nothing here keeps it.
      return verified('/api/prompt/challenge', ask, '/api/prompt/answer', { ...ask, ...answer });
    },

    async turnOn(scope) {
      return verified('/api/scope/challenge', { scope }, '/api/scope/grant', { scope });
    }
  };

  /** A challenge for `ask`, one Face ID / fingerprint assertion over it, and `body` sent with the assertion. */
  async function verified(challengePath: string, ask: Record<string, unknown>, answerPath: string,
    body: Record<string, unknown>): Promise<string | null> {
    if (!env.credentials) return APPROVAL_WORDS.unsupported;
    const challenge = await api(env, challengePath, ask);
    if (!challenge.ok) return answerWords(errorOf(challenge));
    const c = challenge.body as {
      challenge: string;
      rpId: string;
      allowCredentials: Array<{ type: 'public-key'; id: string }>;
      timeout: number;
    };
    let credential: Credential | null;
    try {
      credential = await env.credentials.get({
        publicKey: {
          challenge: fromB64url(c.challenge),
          rpId: c.rpId,
          allowCredentials: c.allowCredentials.map((x) => ({ type: x.type, id: fromB64url(x.id) })),
          userVerification: 'required',
          timeout: c.timeout
        }
      });
    } catch (e) {
      return credentialError(e);
    }
    const pk = credential as PublicKeyCredential | null;
    const response = pk?.response as AuthenticatorAssertionResponse | undefined;
    if (!pk || !response?.signature) return 'Face ID / fingerprint did not work. Try again.';
    const done = await api(env, answerPath, {
      ...body,
      credentialId: b64url(pk.rawId),
      clientDataJSON: b64url(response.clientDataJSON),
      authenticatorData: b64url(response.authenticatorData),
      signature: b64url(response.signature)
    });
    return done.ok ? null : answerWords(errorOf(done));
  }

  // A Face ID / fingerprint sheet in flight holds an automatic update off (`app-update.ts`).
  return { ...approvals, register: held(approvals.register), answer: held(approvals.answer), answerPrompt: held(approvals.answerPrompt), turnOn: held(approvals.turnOn) };
}

function held<A extends unknown[], R>(fn: (...args: A) => Promise<R>): (...args: A) => Promise<R> {
  return async (...args) => {
    const release = holdUpdates();
    try {
      return await fn(...args);
    } finally {
      release();
    }
  };
}

export function browserApprovalsEnv(): ApprovalsEnv {
  const hasWebAuthn = typeof navigator !== 'undefined' && !!navigator.credentials && typeof PublicKeyCredential !== 'undefined';
  return {
    fetch: (url, init) => fetch(url, init),
    credentials: hasWebAuthn ? navigator.credentials : null,
    platformAuthenticator: () =>
      hasWebAuthn ? PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable() : Promise.resolve(false)
  };
}
