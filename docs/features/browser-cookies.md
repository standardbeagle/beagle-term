# Cookies in a browser panel

The browser panel keeps each site's cookies apart. A site gets its own, and no others: in its requests, in its WebSocket
connections and in its pages' `document.cookie`.

- **Panels share a sign-in.** Sign in to a site in one panel and another panel on that site is signed in too.
- **Closing BeagleTerm signs you out.** Cookies are kept in memory only, also those a site wants to keep longer.
- **Sites are told apart as in any browser**, by the host of their real address. `localhost:3000` and `localhost:4000` are one
  host and share cookies. `localhost` and `127.0.0.1` are two and do not.
- **The usual rules hold:** `Domain`, `Path`, `Secure`, `HttpOnly`, `SameSite`, `Max-Age` and `Expires`, and the `__Host-` and
  `__Secure-` names. A page on `http://localhost` may set a `Secure` cookie, as in Chromium and Firefox.

## Limits

- `window.cookieStore` does not exist in a panel. Pages fall back to `document.cookie`.
- A frame in the page that comes from another site is loaded from that site directly, not through the panel. Its cookies are the
  web view's, by the web view's own rules for such frames.
- A `SameSite=Strict` cookie is not sent when a link on another site led to the page, nor on the redirects after it at the same
  address.
- On Linux, a script inside an `iframe srcdoc` sees no cookies while that frame loads. Once it has loaded, it does.
- `Partitioned` is ignored.

## How it works

Every page in a panel is served by a local proxy, one for each site. The proxies know the sites' real addresses, so they keep the
cookies, and the web view is given none. Should it send one all the same, the proxy has it cleared (`Clear-Site-Data`). In BeagleTerm's own
window a proxy also refuses what another panel's page asks of it, and its pages can be framed only by the window and by their own
site. `BrowserProxy` takes each `Set-Cookie` out of an answer and puts
it into `SiteCookies`, one store for all panels, under the site's real address. It drops the `Cookie` header the web view sends and
adds the site's own.

`cookies.js` is the first script in every page, frames of the same site included. It serves `document.cookie` by asking the proxy
and waiting for the answer, so a page that writes a cookie reads it at once. The proxy answers only a page of its own.

`SameSite` needs to know where a request comes from, which the web view cannot say about its panels. The window therefore tells the
proxy when a page led to another (`from` in `browser:proxy`), and the proxy reads the browser's `Sec-Fetch-Site` for the rest.

Public suffixes such as `co.uk` come from Mozilla's [Public Suffix List](https://publicsuffix.org/list/), which is part of the
program. To update it, replace `src/BeagleTerm/App/Browser/public_suffix_list.dat`.

On its first start BeagleTerm empties the web view's HTTP cache once (`WebViewLeftovers`). Settings and what pages store stay.
