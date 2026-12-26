/** Opens a link in a page read on the phone: in the phone's own browser, or the app for a mail address or a number. */
import type { OpenPageLink } from '$lib/components/surfaces/page-links';
import { loopbackPort } from '$lib/stores/browser-open';

/** `ask`: shows the link sheet for an address on `host` itself, which this phone cannot reach. */
export function openOnPhone(host: string, ask?: (url: string) => void): OpenPageLink {
  return async ({ kind, url }) => {
    if (ask && loopbackPort(url) !== null) {
      ask(url);
      return false;
    }
    if (kind === 'web' || loopbackPort(url) !== null) return openUrlOnPhone(host, url);
    location.href = url;
    return null;
  };
}

/** Opens a web address in the phone's own browser. Resolves to why it cannot, or null. */
export async function openUrlOnPhone(host: string, url: string): Promise<string | null> {
  if (loopbackPort(url) !== null) return `It is an address on ${host} itself, which this phone cannot reach.`;
  window.open(url, '_blank', 'noopener,noreferrer');
  return null;
}
