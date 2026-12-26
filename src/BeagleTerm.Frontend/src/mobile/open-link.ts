/** Opens a link in a page read on the phone: in the phone's own browser, or the app for a mail address or a number. */
import type { OpenPageLink } from '$lib/components/surfaces/page-links';
import { loopbackPort } from '$lib/stores/browser-open';

export function openOnPhone(host: string): OpenPageLink {
  return async ({ kind, url }) => {
    if (loopbackPort(url) !== null) return `It is an address on ${host} itself, which this phone cannot reach.`;
    if (kind === 'app') location.href = url;
    else window.open(url, '_blank', 'noopener,noreferrer');
    return null;
  };
}
