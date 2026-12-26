/** Opens a link in a page read on the phone: in the phone's own browser, or the app for a mail address or a number. */
import type { OpenPageLink } from '$lib/components/surfaces/page-links';
import { loopbackPort } from '$lib/stores/browser-open';

/** `ask`: shows the link sheet for an address on `host` itself, which this phone cannot reach. */
export function openOnPhone(host: string, ask?: (url: string) => void): OpenPageLink {
  return async ({ kind, url }) => {
    if (loopbackPort(url) !== null) {
      if (!ask) return `It is an address on ${host} itself, which this phone cannot reach.`;
      ask(url);
      return false;
    }
    if (kind === 'app') location.href = url;
    else window.open(url, '_blank', 'noopener,noreferrer');
    return null;
  };
}
