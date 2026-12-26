/**
 * Shows a file from a terminal's computer without saving it (DESIGN.md "Files"): a picture of any size, a video, a sound, an
 * HTML page. The page asks the web host for the file and gets a link on the web host's own address, which it gives to an
 * element; the element reads what it needs of it, in parts. The link works on this signed-in device only, until it is closed.
 * The web host sends every such file as a sandbox without scripts that can load nothing, so what is in it cannot reach the app.
 */
import { TransferError } from '$lib/utils/host-file-transfer';
import { refusedFile } from './device-download';

const API = '/api/files/view/';

/** What draws it: `<img>`, `<video>`, `<audio>`, or a frame without scripts. */
export type ShownAs = 'image' | 'video' | 'audio' | 'page';

export interface ShownFile {
  as: ShownAs;
  url: string;
  name: string;
  size: number;
  /** The page is done with it: its link is dead. */
  close(): void;
}

export type ShowFile = (file: { path: string; processId?: string | null; sessionManagerId?: string | null }) => Promise<ShownFile>;

const NAMES = /\.(?:svg|png|apng|jpe?g|gif|webp|avif|bmp|ico|mp4|m4v|mov|webm|mkv|ogv|avi|wmv|mp3|m4a|aac|wav|ogg|opus|flac|weba|wma|html?)$/i;

/** Whether a file of this name is asked for to be shown. The host says what it is; one it does not show is read as text. */
export const mayShow = (name: string): boolean => NAMES.test(name);

/** What draws a file of the host's type. */
export function shownAs(type: string): ShownAs {
  const kind = type.split('/')[0];
  return kind === 'image' || kind === 'video' || kind === 'audio' ? kind : 'page';
}

export async function showOnDevice(
  file: Parameters<ShowFile>[0],
  send: (path: string, init: RequestInit) => Promise<Response> = (path, init) => fetch(path, init)
): ReturnType<ShowFile> {
  const post = (verb: string, body: unknown) =>
    send(API + verb, {
      method: 'POST',
      credentials: 'same-origin',
      cache: 'no-store',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    });
  let begun: Response;
  try {
    begun = await post('begin', {
      path: file.path,
      ...(file.processId ? { processId: file.processId } : {}),
      ...(file.sessionManagerId ? { sessionManagerId: file.sessionManagerId } : {})
    });
  } catch {
    throw new TransferError('Your computer could not be reached.', 'disconnected');
  }
  const answer = (await begun.json().catch(() => ({}))) as Record<string, unknown>;
  if (!begun.ok) throw refusedFile(answer);
  const id = String(answer.id);
  let closed = false;
  return {
    as: shownAs(String(answer.type)),
    url: `${API}file/${String(answer.link)}`,
    name: String(answer.name),
    size: Number(answer.size),
    close() {
      if (closed) return;
      closed = true;
      void post('close', { id }).catch(() => undefined);
    }
  };
}
