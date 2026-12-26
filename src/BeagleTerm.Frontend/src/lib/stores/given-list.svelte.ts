/**
 * What the user gave for a computer that is away — an answer to a question, a desktop's new name, a project's pin
 * (docs/features/process-messaging.md, "Answers and settings"): this computer's daemon keeps it, hands it over when
 * the other computer is back, and that computer's daemon judges it. This is the page's copy of the daemon's list, and
 * the words for it. The window (`given.svelte.ts`) and the phone (`src/mobile`) each hold one over their own wire.
 *
 * Nothing is decided here. An item has the id the page gave it, so one that also went to the host itself counts once.
 */
import { flushSync } from 'svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { LINK_DOWN_CODE } from './late-delivery';
import type { Post, PostAnswerInput } from './post-model';
import type { RpcError, RpcOutcome } from './rpc';

/** What may wait for a computer that is away (the daemon's `DeliveryKinds`, which refuses any other). */
export type GivenKind = 'answer' | 'setting.desktop-name' | 'setting.project-pin';
const KINDS: ReadonlySet<string> = new Set<GivenKind>(['answer', 'setting.desktop-name', 'setting.project-pin']);

/**
 * `waiting`: no courier ever had it, so it can be taken back. `in-hand`: a courier has it now. `maybe`: one had it and did not
 * report, and it is offered again. The rest have ended.
 */
export type GivenState = 'waiting' | 'in-hand' | 'maybe' | 'delivered' | 'refused' | 'uncertain' | 'expired';
const STATES: ReadonlySet<string> = new Set<GivenState>(['waiting', 'in-hand', 'maybe', 'delivered', 'refused', 'uncertain', 'expired']);

export interface GivenItem {
  id: string;
  kind: GivenKind;
  /** The post, the desktop or the project it is for. */
  to: string;
  title: string | null;
  host: string;
  /** The connection keys and URIs its host goes by. */
  hostNames: string[];
  state: GivenState;
  /** It waits, and the BeagleTerm on its host was too old for it when a window last reached that host. */
  needsUpdate: boolean;
  /** Why it did not arrive, for the user. */
  note: string | null;
  at: string;
  /** What was answered, in words, or the value that was set. */
  said: string | null;
}

export interface Give {
  id: string;
  /** The connection key of the computer it is for. */
  host: string;
  kind: GivenKind;
  to: string;
  title?: string | null;
  data: Record<string, unknown>;
}

const str = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);

export function parseGiven(raw: unknown): GivenItem | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const [id, kind, to, state] = [str(r.id), str(r.kind), str(r.to), str(r.state)];
  if (!id || !to || !kind || !KINDS.has(kind) || !state || !STATES.has(state)) return null;
  const choices = Array.isArray(r.choices) ? r.choices.filter((c): c is string => typeof c === 'string') : [];
  const text = str(r.text);
  return {
    id,
    kind: kind as GivenKind,
    to,
    title: str(r.title),
    host: str(r.host) ?? '',
    hostNames: Array.isArray(r.hostNames) ? r.hostNames.filter((h): h is string => typeof h === 'string') : [],
    state: state as GivenState,
    needsUpdate: r.needsUpdate === true,
    note: str(r.note),
    at: str(r.at) ?? '',
    said: kind === 'answer'
      ? [str(r.label) ?? (choices.join(', ') || str(r.actionId)), text ? `“${text}”` : null].filter(Boolean).join(' — ') || null
      : str(r.value)
  };
}

const isFor = (i: GivenItem, kind: GivenKind, host: string, to: string): boolean =>
  i.kind === kind && i.to === to && (i.host === host || i.hostNames.includes(host));

/** It has not ended: it waits, or a courier has it. */
export const isUnderway = (i: Pick<GivenItem, 'state'>): boolean => i.state === 'waiting' || i.state === 'in-hand' || i.state === 'maybe';
/** Only what no courier ever had: anything else may be there already. */
export const canTakeBack = (i: Pick<GivenItem, 'state'>): boolean => i.state === 'waiting';

/** Where it stands, in one line. `host` as the page names it. */
export function givenWord(i: GivenItem, host: string = hostLabelOf(i.host)): string {
  const what = i.kind === 'answer' ? 'Answered' : 'Saved';
  const it = i.kind === 'answer' ? 'Your answer' : 'Your change';
  const why = i.note ? `: ${i.note.charAt(0).toLowerCase()}${i.note.slice(1)}` : '';
  switch (i.state) {
    case 'waiting': return `${what}. Waiting for ${i.needsUpdate ? `BeagleTerm on ${host} to be updated` : `${host} to connect`}.`;
    case 'in-hand': return `${what}. It is being handed to ${host} now.`;
    case 'maybe': return `${what}. It was handed to ${host}, which has not confirmed it yet.`;
    case 'delivered': return `Delivered to ${host}.`;
    case 'refused': return `${i.kind === 'answer' ? `${it} came too late` : `${it} was not made`}${why}.`;
    case 'uncertain': return `${it} may not have arrived${why}.`;
    case 'expired': return `${it} was not delivered${why}.`;
  }
}

/** What a thing the user gave is about, where it is listed on its own. */
export function givenHeadline(i: GivenItem): string {
  if (i.kind === 'setting.desktop-name') return `Rename the desktop${i.title ? ` “${i.title}”` : ''} to “${i.said ?? ''}”`;
  if (i.kind === 'setting.project-pin') return `${i.said === 'true' ? 'Pin' : 'Unpin'} the project${i.title ? ` “${i.title}”` : ''}`;
  return i.title ?? 'A question';
}

/** For everything that is not kept for later: what was typed or chosen stays on screen. */
export const notSentAway = (host: string): string => `Not sent: ${host} is away. Send it again when it is connected`;

/** For what was tried and got no reply: it may be there, so it is not called unsent. */
export const notConfirmed = (host: string): string => `${host} has not confirmed it, so it may or may not have arrived`;
/** For a part of an answer (an interview's upload) that got no reply: the answer it belongs to has not been sent. */
export const partNotSent = (host: string): string => `Not sent: ${host} did not reply. Send it again`;
/** Whether a refusal only says that nobody knows: what goes before it then must not deny that it was done. */
export const isUnconfirmed = (refused: string): boolean => refused.endsWith(notConfirmed(''));
/** Whether a refusal itself says what became of the answer, so that no "Not sent to …" goes before it. */
export const saysWhetherSent = (refused: string): boolean => refused.startsWith('Not sent') || isUnconfirmed(refused);

/** What a question card says when its answer did not land: nothing was sent, or it is not known. */
export const notDeliveredWord = (why: string): string => (why.startsWith('Not sent') ? `${why}.` : `Your answer was not delivered: ${why}`);

/** A fresh id for one thing the user gives: the same for the live try and for what is kept (`DeliveryStore.IsItemId`). */
export const mintGivenId = (): string => `d-${crypto.randomUUID().replaceAll('-', '')}`;

/** The link of this page was down, and the request was dropped before it went (`rpc.ts`). */
export const neverLeft = (e: RpcError): boolean => (e.payload as { code?: unknown } | null | undefined)?.code === LINK_DOWN_CODE;

/**
 * Nobody knows whether the host has it: its bridge is gone, or it stayed silent. A link that dropped between this page
 * and its own computer is not this: nothing can be kept then either.
 */
export function hostDidNotAnswer(e: RpcError): boolean {
  if (neverLeft(e)) return false;
  if (e.code === 'timeout') return true;
  const p = e.payload as { code?: unknown; payload?: { code?: unknown } } | null | undefined;
  return e.code === 'backend' && (p?.code ?? p?.payload?.code) === 'unreachable';
}

/** Sent, and nothing came back: it may have arrived. Wider than `hostDidNotAnswer`, which decides what can be kept: here the link of this page counts too. */
export const gotNoReply = (e: RpcError): boolean =>
  hostDidNotAnswer(e) || (e.code === 'disconnected' && !neverLeft(e));

/** Whether an answer to this post may be kept for later: never a program's own question or edit offer, or a page a program drew. */
export const keepsAnswerTo = (p: Post): boolean => !p.round && p.surface?.kind !== 'frame' && !!p.updatedAt;

/** An answer as it is kept: with the version of the question the user read, which its host checks. */
export function answerToGive(p: Post, input: PostAnswerInput, id: string, title: string): Give {
  const label = input.actionId
    ? p.surface?.actions.find((a) => a.id === input.actionId)?.label
    : input.choices?.map((c) => p.question?.options.find((o) => o.id === c)?.label ?? c).join(', ');
  return {
    id, host: p.hostKey, kind: 'answer', to: p.id, title,
    data: {
      seen: p.updatedAt,
      ...(input.choices?.length ? { choices: [...input.choices] } : {}),
      ...(input.text?.trim() ? { text: input.text.trim() } : {}),
      ...(input.actionId ? { actionId: input.actionId } : {}),
      ...(input.values ? { values: input.values } : {}),
      ...(label ? { label: label.slice(0, 200) } : {})
    }
  };
}

type Request = <T>(method: string, payload: Record<string, unknown>) => Promise<RpcOutcome<T>>;
interface Listed { daemonInstanceId?: unknown; rev?: unknown; items?: unknown }

export function createGivenList(request: Request) {
  let items = $state<GivenItem[]>([]);
  let at: { instance: unknown; rev: number } | null = null;
  /** What to undo in this page when something is taken back, by id. */
  const undo = new Map<string, () => void>();

  /** Every frame is the whole list, so a lost one needs no repair and an older one is dropped. */
  function apply(p: Listed): void {
    if (typeof p.rev !== 'number' || !Array.isArray(p.items)) return;
    if (at && at.instance === p.daemonInstanceId && p.rev < at.rev) return;
    at = { instance: p.daemonInstanceId, rev: p.rev };
    items = p.items.flatMap((raw) => parseGiven(raw) ?? []);
    for (const id of [...undo.keys()]) if (!items.some((i) => i.id === id && isUnderway(i))) undo.delete(id);
    flushSync();
  }

  function note(raw: unknown): void {
    const item = parseGiven(raw);
    if (!item) return;
    items = [item, ...items.filter((i) => i.id !== item.id)];
    flushSync();
  }

  return {
    /** What has not ended yet, newest first. */
    get underway(): GivenItem[] {
      return items.filter(isUnderway).sort((a, b) => b.at.localeCompare(a.at));
    },
    /** The latest thing given for this, one under way before one that ended. */
    find(kind: GivenKind, host: string, to: string): GivenItem | undefined {
      const mine = items.filter((i) => isFor(i, kind, host, to)).sort((a, b) => b.at.localeCompare(a.at));
      return mine.find(isUnderway) ?? mine[0];
    },
    /** Saves it on this computer. Resolves to why it was not, or null once it is on disk. */
    async give(g: Give, onTakenBack?: () => void): Promise<string | null> {
      const { title, ...rest } = g;
      // A newer value takes the place of one that waits: taking it back goes back to what was shown before the first.
      const before = items.find((i) => isUnderway(i) && isFor(i, g.kind, g.host, g.to));
      const back = (before && undo.get(before.id)) ?? onTakenBack;
      const outcome = await request<{ item?: unknown }>('delivery:give', { ...rest, ...(title ? { title: title.slice(0, 1000) } : {}) });
      if (outcome.ok) {
        if (back) undo.set(g.id, back);
        note(outcome.value.item);
        return null;
      }
      // Answered on the phone or in another window: this page shows that answer now.
      note((outcome.error.payload as { item?: unknown } | undefined)?.item);
      // This computer may have kept it all the same, and hands it over then.
      return gotNoReply(outcome.error) ? notConfirmed(hostLabelOf(g.host)) : outcome.error.message;
    },
    /** Takes it back. Resolves to why it could not be (a courier has it, or it has ended), or null when it will never arrive. */
    async takeBack(i: GivenItem): Promise<string | null> {
      const outcome = await request('delivery:takeBack', { id: i.id });
      if (!outcome.ok) return outcome.error.message;
      items = items.filter((x) => x.id !== i.id);
      undo.get(i.id)?.();
      undo.delete(i.id);
      flushSync();
      return null;
    },
    /** Asks for the list, which also subscribes this page to its changes. */
    async refresh(): Promise<void> {
      const outcome = await request<Listed>('delivery:given', {});
      if (outcome.ok) apply(outcome.value);
    },
    apply
  };
}

/** A post as the page shows it: one with an answer under way takes no second answer, and no longer needs the user. */
export function withGiven(p: Post, list: Pick<GivenList, 'underway'>): Post {
  return list.underway.some((i) => isFor(i, 'answer', p.hostKey, p.id)) ? { ...p, answerable: false, waits: 'none', answerWaits: true } : p;
}

export type GivenList = ReturnType<typeof createGivenList>;
