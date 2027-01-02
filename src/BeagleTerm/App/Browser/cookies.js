/*
 * The page's end of SiteCookies.cs. The browser panel's proxy puts this first into every HTML page it serves, frames in a page
 * included. It gives the page document.cookie from the proxy, which keeps each site's cookies by the site's real address; the
 * web view itself holds none of them. The calls wait for their answer because document.cookie does: what a page writes, it
 * reads at once.
 *
 * window.cookieStore is taken away: a page then uses document.cookie, as it does in a browser that never had it.
 */
(function () {
  'use strict';
  if (window.origin === 'null') return; // a sandboxed page has no cookies: the web view's own refusal stands
  // HTML that a page fetches has this script too, and some libraries run the scripts in what they insert.
  var here = Symbol.for('beagleterm.cookies');
  if (window[here]) return;
  Object.defineProperty(window, here, { value: true });

  // Taken now: a page may replace them later, and its own count of requests is not to show these.
  var Request = window.XMLHttpRequest;
  var open = Request.prototype.open;
  var send = Request.prototype.send;
  var status = Object.getOwnPropertyDescriptor(Request.prototype, 'status').get;
  var text = Object.getOwnPropertyDescriptor(Request.prototype, 'responseText').get;
  var beacon = navigator.sendBeacon;
  var last = '';

  /** The cookies for a page at `path`, after writing `cookie` if there is one. */
  function ask(path, cookie) {
    var url = location.origin + '/__beagle/cookies?path=' + encodeURIComponent(path);
    try {
      var request = new Request();
      open.call(request, 'POST', url, false);
      send.call(request, cookie || null);
      if (status.call(request) === 200) last = text.call(request);
    } catch (e) {
      // A page that is being left may not wait for an answer. What it writes still goes out.
      if (cookie && beacon) beacon.call(navigator, url, cookie);
    }
    return last;
  }

  var covered = new WeakSet();

  /** Gives `win`, this window or a frame a script of it made (about:blank, srcdoc), its cookies from here. */
  function cover(win) {
    var proto;
    try {
      proto = win.Document.prototype;
      if (covered.has(proto) || win.origin !== location.origin) return;
    } catch (e) { return; } // another site's frame
    covered.add(proto);

    // A frame without an address of its own has that of the page that made it.
    var path = function () { return win.location.origin === location.origin ? win.location.pathname : location.pathname; };
    Object.defineProperty(proto, 'cookie', {
      configurable: true,
      enumerable: true,
      get: function () { return this.defaultView ? ask(path()) : ''; },
      set: function (cookie) { if (this.defaultView) ask(path(), String(cookie)); }
    });
    ['cookieStore', 'CookieStore', 'CookieStoreManager', 'CookieChangeEvent'].forEach(function (name) { delete win[name]; });

    // A script can reach into a frame in the moment it adds it, before anything is told about it.
    [['HTMLIFrameElement', 'contentWindow'], ['HTMLIFrameElement', 'contentDocument'], ['HTMLFrameElement', 'contentWindow'],
      ['HTMLFrameElement', 'contentDocument'], ['HTMLObjectElement', 'contentWindow'], ['HTMLObjectElement', 'contentDocument']
    ].forEach(function (of) {
      var element = win[of[0]] && win[of[0]].prototype;
      var own = element && Object.getOwnPropertyDescriptor(element, of[1]);
      if (!own || !own.get) return;
      var get = own.get;
      own.get = function () {
        var found = get.call(this);
        var frame = of[1] === 'contentDocument' ? found && found.defaultView : found;
        if (frame) cover(frame);
        return found;
      };
      Object.defineProperty(element, of[1], own);
    });
    var coverFrames = function () { for (var i = 0; i < win.length; i++) cover(win[i]); };
    new win.MutationObserver(coverFrames).observe(win.document, { childList: true, subtree: true });
    win.document.addEventListener('load', coverFrames, true); // a frame's load does not reach the window
  }

  cover(window);
})();
