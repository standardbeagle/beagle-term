/*
 * BeagleTerm browser-panel bridge. The panel's reverse proxy injects this into every HTML page it
 * serves. It lets the BeagleTerm window (the parent frame) and, through it, an agent read and drive
 * the page: snapshot, click, type, evaluate, console and network capture.
 *
 * Protocol (window.postMessage, every message carries __bt: 1):
 *   parent -> page   { id, cmd, args }
 *   page   -> parent { id, ok: true, result } | { id, ok: false, error }     (the reply)
 *   page   -> parent { got: id, doc }                                        (this document has the command)
 *   page   -> parent { event: 'start', doc }                                 (a new document takes commands)
 *   page   -> parent { event: 'ready' | 'url' | 'navigate', ... }            (unsolicited)
 *   page   -> parent { event: 'telemetry', events: [...], dropped }        (batched, at most every 100ms)
 *   page   -> parent { event: 'clipboard', ask, pressed }                    (the page wants to read the clipboard)
 *   parent -> page   { clipboard: ask, text } | { clipboard: ask, refused: true }   (the window's answer)
 * Telemetry (console, uncaught errors, network, navigations) is what `bctl browser watch` streams; the
 * window forwards it only while the panel is watched. Headers and bodies are captured only after the
 * window sends `telemetry {bodies: true}`; cookies and form values are never read.
 * Only the page a window shows in a panel has a bridge, and it takes commands from that window alone: a page that another
 * page frames has none. The proxy writes the window's origin in below when it serves this.
 */
(function () {
  'use strict';
  var windowOrigin = '__BEAGLE_WINDOW_ORIGIN__';
  if (window.__beagleBridge || window.parent === window) return;
  if (!location.ancestorOrigins || location.ancestorOrigins[0] !== windowOrigin) return;
  window.__beagleBridge = true;

  var parentWin = window.parent;
  function post(msg) {
    msg.__bt = 1;
    try { parentWin.postMessage(msg, '*'); } catch (e) { /* parent gone */ }
  }

  /** Names this document: a command an earlier one had is not answered here. */
  var doc = Math.random().toString(36).slice(2) + Date.now().toString(36);

  // ---- serialising --------------------------------------------------------------------------
  var MAX_RESULT = 100000;
  function fmt(v) {
    if (typeof v === 'string') return v;
    if (v instanceof Error) return v.stack || String(v);
    try { return safeJson(v); } catch (e) { return String(v); }
  }
  function safeJson(v) {
    var seen = new WeakSet();
    var out = JSON.stringify(v, function (k, val) {
      if (typeof val === 'function') return '[Function]';
      if (typeof val === 'bigint') return String(val) + 'n';
      if (val instanceof Node) return val.nodeType === 1 ? val.outerHTML.slice(0, 500) : String(val.nodeName);
      if (val instanceof Error) return { name: val.name, message: val.message };
      if (val && typeof val === 'object') {
        if (seen.has(val)) return '[Circular]';
        seen.add(val);
      }
      return val;
    });
    if (out === undefined) return undefined;
    return out.length > MAX_RESULT ? out.slice(0, MAX_RESULT) + '…[truncated]' : out;
  }

  // ---- telemetry: what `browser watch` streams, pushed to the panel in bounded batches -------------
  var TELE_MAX = 300;        // events held between flushes; past it they are counted, not kept
  var TELE_FLUSH_MS = 100;
  var BODY_MAX = 8192;
  var tele = [];
  var teleDropped = 0;
  var teleTimer = null;
  var captureBodies = false; // set by the window (telemetry {bodies}); headers and bodies only then
  var reqSeq = 0;
  function emit(ev) {
    try {
      ev.at = Date.now();
      if (tele.length >= TELE_MAX) { teleDropped++; return; }
      tele.push(ev);
      if (!teleTimer) teleTimer = setTimeout(flushTele, TELE_FLUSH_MS);
    } catch (e) { /* never break the page */ }
  }
  function flushTele() {
    if (teleTimer) { clearTimeout(teleTimer); teleTimer = null; }
    if (!tele.length && !teleDropped) return;
    var batch = tele, dropped = teleDropped;
    tele = []; teleDropped = 0;
    post({ event: 'telemetry', events: batch, dropped: dropped });
  }
  function absUrl(u) { try { return new URL(String(u), location.href).href; } catch (e) { return String(u); } }
  function ownUrl(u) { try { return new URL(String(u), location.href).pathname.indexOf('/__beagle/') === 0; } catch (e) { return false; } }
  function clip(s) {
    s = String(s);
    return s.length > BODY_MAX ? { text: s.slice(0, BODY_MAX), cut: true } : { text: s, cut: false };
  }
  function textual(mime) { return !mime || /^(text\/|application\/(json|xml|javascript|x-www-form-urlencoded|[a-z.+-]*\+(json|xml)))/i.test(mime); }
  function headerObject(h) {
    var o = {};
    try {
      if (!h) return o;
      if (typeof Headers !== 'undefined' && h instanceof Headers) h.forEach(function (v, k) { o[k] = v; });
      else if (Array.isArray(h)) h.forEach(function (p) { if (p && p.length === 2) o[String(p[0])] = String(p[1]); });
      else if (typeof h === 'object') Object.keys(h).forEach(function (k) { o[k] = String(h[k]); });
    } catch (e) { /* unreadable headers are left out */ }
    return o;
  }
  function requestBody(b) {
    if (b == null) return undefined;
    if (typeof b === 'string') return b;
    if (typeof URLSearchParams !== 'undefined' && b instanceof URLSearchParams) return b.toString();
    return '[' + (b.constructor && b.constructor.name || typeof b) + ' body]';
  }

  // ---- console and network capture -------------------------------------------------------------
  var MAX_LOG = 500;
  var logs = [];
  function pushLog(level, text) {
    logs.push({ level: level, text: String(text).slice(0, 2000), t: Date.now() });
    if (logs.length > MAX_LOG) logs.shift();
  }
  ['log', 'info', 'warn', 'error', 'debug'].forEach(function (level) {
    var orig = console[level];
    console[level] = function () {
      try {
        var text = Array.prototype.map.call(arguments, fmt).join(' ');
        pushLog(level, text);
        emit({ type: 'console', level: level, text: String(text).slice(0, 4000) });
      } catch (e) { /* never break the page */ }
      return orig.apply(this, arguments);
    };
  });
  window.addEventListener('error', function (e) {
    pushLog('error', e.message + (e.filename ? ' (' + e.filename + ':' + e.lineno + ')' : ''));
    emit({ type: 'error', kind: 'error', message: String(e.message || 'Script error'),
      source: e.filename ? { url: absUrl(e.filename), line: e.lineno, col: e.colno } : undefined,
      stack: e.error && e.error.stack ? String(e.error.stack).slice(0, 8000) : undefined });
  });
  window.addEventListener('unhandledrejection', function (e) {
    pushLog('error', 'Unhandled rejection: ' + fmt(e.reason));
    emit({ type: 'error', kind: 'unhandledrejection', message: String(fmt(e.reason)).slice(0, 4000),
      stack: e.reason && e.reason.stack ? String(e.reason.stack).slice(0, 8000) : undefined });
  });

  var MAX_NET = 300;
  var requests = [];
  function pushReq(r) { requests.push(r); if (requests.length > MAX_NET) requests.shift(); return r; }
  if (window.fetch) {
    var origFetch = window.fetch;
    window.fetch = function (input, init) {
      var url = typeof input === 'string' ? input : (input && input.url) || String(input);
      var method = (init && init.method) || (input && input.method) || 'GET';
      var rec = pushReq({ kind: 'fetch', method: String(method).toUpperCase(), url: url, t: Date.now(), status: null });
      var id = null, full = absUrl(url), mine = ownUrl(url);
      try {
        if (!mine) {
          id = 'r' + (++reqSeq);
          var req = { type: 'request', id: id, method: rec.method, url: full, initiator: 'fetch' };
          if (captureBodies) {
            req.headers = headerObject((init && init.headers) || (input && input.headers));
            var rb = requestBody(init && init.body);
            if (rb !== undefined) { var c = clip(rb); req.body = c.text; if (c.cut) req.bodyTruncated = true; }
          }
          emit(req);
        }
      } catch (e) { /* never break the page */ }
      return origFetch.apply(this, arguments).then(function (res) {
        rec.status = res.status; rec.ms = Date.now() - rec.t;
        if (id) {
          try {
            var mime = res.headers.get('content-type') || undefined;
            var len = res.headers.get('content-length');
            var out = { type: 'response', id: id, method: rec.method, url: full, initiator: 'fetch', status: res.status,
              durationMs: rec.ms, size: len ? Number(len) : undefined, mimeType: mime };
            if (captureBodies) {
              out.headers = headerObject(res.headers);
              if (textual(mime)) {
                res.clone().text().then(function (t) {
                  var c = clip(t); out.body = c.text; if (c.cut) out.bodyTruncated = true; emit(out);
                }, function () { emit(out); });
                return res;
              }
            }
            emit(out);
          } catch (e) { /* never break the page */ }
        }
        return res;
      }, function (err) {
        rec.status = 0; rec.error = String(err); rec.ms = Date.now() - rec.t;
        if (id) emit({ type: 'response', id: id, method: rec.method, url: full, initiator: 'fetch', status: 0,
          durationMs: rec.ms, error: String(err).slice(0, 500) });
        throw err;
      });
    };
  }
  if (window.XMLHttpRequest) {
    var origOpen = XMLHttpRequest.prototype.open;
    var origSend = XMLHttpRequest.prototype.send;
    var origSetHeader = XMLHttpRequest.prototype.setRequestHeader;
    XMLHttpRequest.prototype.open = function (method, url) {
      this.__btRec = { kind: 'xhr', method: String(method).toUpperCase(), url: String(url), t: 0, status: null };
      this.__btHeaders = {};
      return origOpen.apply(this, arguments);
    };
    XMLHttpRequest.prototype.setRequestHeader = function (name, value) {
      try { if (captureBodies && this.__btHeaders) this.__btHeaders[String(name)] = String(value); } catch (e) { /* ignore */ }
      return origSetHeader.apply(this, arguments);
    };
    XMLHttpRequest.prototype.send = function (body) {
      var rec = this.__btRec;
      if (rec) {
        rec.t = Date.now(); pushReq(rec);
        var xhr = this, id = null, full = absUrl(rec.url);
        try {
          if (!ownUrl(rec.url)) {
            id = 'r' + (++reqSeq);
            var req = { type: 'request', id: id, method: rec.method, url: full, initiator: 'xhr' };
            if (captureBodies) {
              req.headers = xhr.__btHeaders || {};
              var rb = requestBody(body);
              if (rb !== undefined) { var c = clip(rb); req.body = c.text; if (c.cut) req.bodyTruncated = true; }
            }
            emit(req);
          }
        } catch (e) { /* never break the page */ }
        this.addEventListener('loadend', function () {
          rec.status = this.status; rec.ms = Date.now() - rec.t;
          if (!id) return;
          try {
            var mime = xhr.getResponseHeader('content-type') || undefined;
            var len = xhr.getResponseHeader('content-length');
            var out = { type: 'response', id: id, method: rec.method, url: full, initiator: 'xhr', status: xhr.status,
              durationMs: rec.ms, size: len ? Number(len) : undefined, mimeType: mime };
            if (xhr.status === 0) out.error = 'network error';
            if (captureBodies) {
              var hs = {};
              String(xhr.getAllResponseHeaders() || '').split(/\r?\n/).forEach(function (line) {
                var i = line.indexOf(':'); if (i > 0) hs[line.slice(0, i).trim()] = line.slice(i + 1).trim();
              });
              out.headers = hs;
              if (textual(mime) && (xhr.responseType === '' || xhr.responseType === 'text' || xhr.responseType === 'json')) {
                var t = xhr.responseType === 'json' ? JSON.stringify(xhr.response) : xhr.responseText;
                if (t != null) { var c2 = clip(t); out.body = c2.text; if (c2.cut) out.bodyTruncated = true; }
              }
            }
            emit(out);
          } catch (e) { /* never break the page */ }
        });
      }
      return origSend.apply(this, arguments);
    };
  }
  // Everything else the page loads (scripts, styles, images, frames): one response line each, from the
  // resource timing the browser keeps anyway. fetch and XHR are reported above, with their methods.
  try {
    if (typeof PerformanceObserver !== 'undefined') {
      new PerformanceObserver(function (list) {
        list.getEntries().forEach(function (e) {
          if (e.initiatorType === 'fetch' || e.initiatorType === 'xmlhttprequest' || ownUrl(e.name)) return;
          emit({ type: 'response', id: 'r' + (++reqSeq), method: 'GET', url: e.name, initiator: e.initiatorType || 'other',
            status: e.responseStatus || undefined, durationMs: Math.round(e.duration * 10) / 10,
            size: e.transferSize || e.encodedBodySize || undefined });
        });
      }).observe({ type: 'resource', buffered: true });
    }
  } catch (e) { /* no resource timing here */ }

  // ---- the accessibility-style snapshot --------------------------------------------------------
  var refs = new Map();
  var refSeq = 0;

  function visible(el) {
    if (el.hidden || el.getAttribute('aria-hidden') === 'true') return false;
    var cs = getComputedStyle(el);
    if (cs.display === 'none' || cs.visibility === 'hidden') return false;
    return true;
  }

  function textOf(el, limit) {
    return (el.textContent || '').replace(/\s+/g, ' ').trim().slice(0, limit || 80);
  }

  function accessibleName(el) {
    var label = el.getAttribute('aria-label');
    if (label) return label.trim();
    var by = el.getAttribute('aria-labelledby');
    if (by) {
      var t = by.split(/\s+/).map(function (id) { var n = document.getElementById(id); return n ? textOf(n) : ''; }).join(' ').trim();
      if (t) return t;
    }
    if (el.labels && el.labels.length) return textOf(el.labels[0]);
    var alt = el.getAttribute('alt'); if (alt) return alt;
    var title = el.getAttribute('title'); if (title) return title;
    var ph = el.getAttribute('placeholder'); if (ph) return ph;
    if (el.tagName === 'INPUT' && /^(submit|button|reset)$/.test(el.type)) return el.value;
    return textOf(el);
  }

  function roleOf(el) {
    var explicit = el.getAttribute('role');
    if (explicit) return explicit;
    switch (el.tagName) {
      case 'A': return el.hasAttribute('href') ? 'link' : null;
      case 'BUTTON': return 'button';
      case 'SELECT': return 'combobox';
      case 'TEXTAREA': return 'textbox';
      case 'SUMMARY': return 'button';
      case 'IMG': return el.getAttribute('alt') ? 'img' : null;
      case 'NAV': return 'navigation';
      case 'MAIN': return 'main';
      case 'H1': case 'H2': case 'H3': case 'H4': case 'H5': case 'H6': return 'heading';
      case 'INPUT':
        if (el.type === 'hidden') return null;
        if (el.type === 'checkbox') return 'checkbox';
        if (el.type === 'radio') return 'radio';
        if (/^(submit|button|reset|image)$/.test(el.type)) return 'button';
        return 'textbox';
      default:
        if (el.isContentEditable && el.getAttribute('contenteditable') !== null) return 'textbox';
        if (el.tabIndex >= 0 && (el.onclick || el.hasAttribute('onclick'))) return 'button';
        return null;
    }
  }

  var INTERACTIVE = { link: 1, button: 1, textbox: 1, checkbox: 1, radio: 1, combobox: 1, tab: 1, menuitem: 1, switch: 1, option: 1 };

  function snapshot(args) {
    refs.clear(); refSeq = 0;
    var lines = [];
    var MAX_LINES = (args && args.maxLines) || 1500;
    var truncated = false;
    function walk(node, depth) {
      if (lines.length >= MAX_LINES) { truncated = true; return; }
      if (node.nodeType === 3) {
        var t = node.nodeValue.replace(/\s+/g, ' ').trim();
        if (t) lines.push(pad(depth) + 'text "' + t.slice(0, 200) + '"');
        return;
      }
      if (node.nodeType !== 1) return;
      var tag = node.tagName;
      if (/^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|HEAD|META|LINK|SVG)$/i.test(tag)) return;
      if (!visible(node)) return;
      var role = roleOf(node);
      var next = depth;
      if (role) {
        var line = pad(depth) + role;
        if (role === 'heading') line += ' level=' + tag.charAt(1);
        var name = accessibleName(node);
        if (name && role !== 'navigation' && role !== 'main') line += ' "' + name.slice(0, 120) + '"';
        if (INTERACTIVE[role]) {
          var ref = 'e' + (++refSeq);
          refs.set(ref, node);
          line += ' [ref=' + ref + ']';
          if (role === 'link' && node.href) line += ' -> ' + node.getAttribute('href');
          if (role === 'checkbox' || role === 'radio') line += node.checked ? ' [checked]' : '';
          if (role === 'textbox' && node.value) line += ' value="' + String(node.value).slice(0, 80) + '"';
          if (node.disabled) line += ' [disabled]';
        }
        lines.push(line);
        next = depth + 1;
        // A leaf control's own text is its name; do not repeat it as child text.
        if (INTERACTIVE[role] || role === 'heading' || role === 'img') return;
      }
      for (var c = node.firstChild; c; c = c.nextSibling) walk(c, next);
    }
    walk(document.body || document.documentElement, 0);
    if (truncated) lines.push('… (snapshot truncated at ' + MAX_LINES + ' lines)');
    return { url: location.href, title: document.title, refs: refSeq, snapshot: lines.join('\n') };
  }
  function pad(n) { return new Array(n + 1).join('  '); }

  // ---- finding elements ------------------------------------------------------------------------
  function find(args) {
    if (args && args.ref) {
      var el = refs.get(args.ref);
      if (!el || !el.isConnected) throw new Error('ref ' + args.ref + ' is stale: take a new snapshot');
      return el;
    }
    if (args && args.selector) {
      var found = document.querySelector(args.selector);
      if (!found) throw new Error('no element matches ' + args.selector);
      return found;
    }
    throw new Error('give a ref (from snapshot) or a selector');
  }

  function setValue(el, value) {
    var proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype
      : el.tagName === 'SELECT' ? HTMLSelectElement.prototype : HTMLInputElement.prototype;
    var desc = Object.getOwnPropertyDescriptor(proto, 'value');
    if (desc && desc.set) desc.set.call(el, value); else el.value = value;
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function key(el, k) {
    var init = { key: k, bubbles: true, cancelable: true };
    el.dispatchEvent(new KeyboardEvent('keydown', init));
    el.dispatchEvent(new KeyboardEvent('keypress', init));
    el.dispatchEvent(new KeyboardEvent('keyup', init));
  }

  // ---- commands --------------------------------------------------------------------------------
  var commands = {
    info: function () {
      return { url: location.href, title: document.title, readyState: document.readyState,
        viewport: { width: innerWidth, height: innerHeight }, scroll: { x: scrollX, y: scrollY } };
    },
    snapshot: snapshot,
    click: function (a) {
      var el = find(a);
      el.scrollIntoView({ block: 'center', inline: 'center' });
      if (el.focus) el.focus();
      el.click();
      return { clicked: a.ref || a.selector };
    },
    type: function (a) {
      var el = find(a);
      if (typeof a.text !== 'string') throw new Error('text is required');
      el.scrollIntoView({ block: 'center' });
      el.focus();
      if (el.isContentEditable) {
        el.textContent = (a.append ? el.textContent : '') + a.text;
        el.dispatchEvent(new Event('input', { bubbles: true }));
      } else {
        setValue(el, (a.append ? el.value : '') + a.text);
      }
      if (a.submit) {
        key(el, 'Enter');
        if (el.form && el.form.requestSubmit) el.form.requestSubmit();
      }
      return { typed: a.text.length };
    },
    select: function (a) {
      var el = find(a);
      if (el.tagName !== 'SELECT') throw new Error('not a <select>');
      setValue(el, a.value);
      return { value: el.value };
    },
    press: function (a) {
      key(document.activeElement || document.body, a.key);
      return { pressed: a.key };
    },
    eval: function (a) {
      if (typeof a.expression !== 'string') throw new Error('expression is required');
      // Indirect eval: global scope, expression value. Promises are awaited by the caller.
      return Promise.resolve((0, eval)(a.expression)).then(function (v) {
        return v === undefined ? { value: null, undefined: true } : { value: JSON.parse(safeJson(v)) };
      });
    },
    text: function (a) {
      var el = (a && (a.ref || a.selector)) ? find(a) : document.body;
      var t = el.innerText || el.textContent || '';
      return { text: t.length > MAX_RESULT ? t.slice(0, MAX_RESULT) + '…[truncated]' : t };
    },
    html: function (a) {
      var el = (a && (a.ref || a.selector)) ? find(a) : document.documentElement;
      var h = el.outerHTML;
      return { html: h.length > MAX_RESULT ? h.slice(0, MAX_RESULT) + '…[truncated]' : h };
    },
    scroll: function (a) {
      if (a.ref || a.selector) { find(a).scrollIntoView({ block: 'center' }); }
      else if (a.to === 'top') scrollTo(0, 0);
      else if (a.to === 'bottom') scrollTo(0, document.documentElement.scrollHeight);
      else scrollBy(a.x || 0, a.y || 0);
      return { scroll: { x: scrollX, y: scrollY } };
    },
    console: function (a) {
      var out = logs.slice(-((a && a.limit) || 100));
      if (a && a.level) out = out.filter(function (l) { return l.level === a.level; });
      if (a && a.clear) logs.length = 0;
      return { messages: out };
    },
    network: function (a) {
      var out = requests.slice(-((a && a.limit) || 100));
      if (a && a.clear) requests.length = 0;
      return { requests: out };
    },
    wait_for: function (a) {
      var deadline = Date.now() + ((a && a.timeoutMs) || 10000);
      return new Promise(function (resolve, reject) {
        (function poll() {
          var ok = false;
          if (a.selector) ok = !!document.querySelector(a.selector);
          else if (a.text) ok = (document.body.innerText || '').indexOf(a.text) !== -1;
          else return reject(new Error('give a selector or text to wait for'));
          if (ok) return resolve({ found: true });
          if (Date.now() > deadline) return reject(new Error('timed out waiting for ' + (a.selector || a.text)));
          setTimeout(poll, 100);
        })();
      });
    },
    telemetry: function (a) {
      captureBodies = !!(a && a.bodies);
      return { bodies: captureBodies, readyState: document.readyState };
    },
    back: function () { setTimeout(function () { history.back(); }, 0); return { ok: true }; },
    forward: function () { setTimeout(function () { history.forward(); }, 0); return { ok: true }; },
    hello: function () { return { ok: true }; },
    reload: function () { setTimeout(function () { location.reload(); }, 0); return { ok: true }; }
  };

  window.addEventListener('message', function (e) {
    var m = e.data;
    if (e.source !== parentWin || !m || m.__bt !== 1 || m.id === undefined || !m.cmd) return;
    post({ got: m.id, doc: doc });
    var fn = commands[m.cmd];
    if (!fn) { post({ id: m.id, ok: false, error: 'unknown command ' + m.cmd }); return; }
    try {
      Promise.resolve(fn(m.args || {})).then(
        function (result) { post({ id: m.id, ok: true, result: result }); },
        function (err) { post({ id: m.id, ok: false, error: String(err && err.message || err) }); });
    } catch (err) {
      post({ id: m.id, ok: false, error: String(err && err.message || err) });
    }
  });

  // ---- reading the clipboard ---------------------------------------------------------------------
  // The web view refuses it to every page here. This asks the window, which answers for a site the user allowed
  // (browser-clipboard.svelte.ts). A frame inside the page has no bridge: there the web view's refusal stands.
  // The text goes to the caller alone: never into the log or the telemetry above.
  if (typeof Clipboard !== 'undefined' && navigator.clipboard) {
    var reads = new Map();
    var readSeq = 0;
    var readText = function () {
      return new Promise(function (resolve, reject) {
        var ask = ++readSeq;
        reads.set(ask, { resolve: resolve, reject: reject });
        var press = navigator.userActivation;
        post({ event: 'clipboard', ask: ask, pressed: !!(press && press.isActive) });
      });
    };
    window.addEventListener('message', function (e) {
      var m = e.data;
      if (e.source !== parentWin || !m || m.__bt !== 1 || !reads.has(m.clipboard)) return;
      var read = reads.get(m.clipboard);
      reads.delete(m.clipboard);
      if (typeof m.text === 'string') read.resolve(m.text);
      else read.reject(new DOMException('Read permission denied.', 'NotAllowedError'));
    });
    Clipboard.prototype.readText = function () { return readText(); };
    Clipboard.prototype.read = function () {
      return readText().then(function (text) {
        return [new ClipboardItem({ 'text/plain': new Blob([text], { type: 'text/plain' }) })];
      });
    };
    // A page that looks first would hear "denied" and never try. Here the answer comes with the try.
    if (navigator.permissions && navigator.permissions.query) {
      var origQuery = navigator.permissions.query;
      navigator.permissions.query = function (what) {
        var answer = origQuery.apply(navigator.permissions, arguments);
        if (!what || what.name !== 'clipboard-read') return answer;
        return answer.then(function (status) {
          Object.defineProperty(status, 'state', { value: 'prompt' });
          return status;
        });
      };
    }
  }

  post({ event: 'start', doc: doc });

  // ---- keeping the panel's address bar honest and leaving the proxied origin ------------------
  function announce(event) { post({ event: event, url: location.href, title: document.title }); }
  function navTele(kind) { emit({ type: 'nav', kind: kind, url: location.href, title: document.title }); }
  function loadTele(state) {
    var ev = { type: 'load', state: state, url: location.href, title: document.title };
    try {
      var nav = performance.getEntriesByType && performance.getEntriesByType('navigation')[0];
      if (nav && nav.responseStatus) ev.status = nav.responseStatus;
    } catch (e) { /* no navigation timing */ }
    emit(ev);
  }
  navTele('load');
  loadTele(document.readyState);
  ['pushState', 'replaceState'].forEach(function (name) {
    var orig = history[name];
    history[name] = function () {
      var r = orig.apply(this, arguments);
      announce('url');
      navTele(name === 'pushState' ? 'push' : 'replace');
      return r;
    };
  });
  window.addEventListener('popstate', function () { announce('url'); navTele('pop'); });
  window.addEventListener('hashchange', function () { announce('url'); navTele('hash'); });
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', function () { announce('ready'); loadTele('interactive'); });
  else announce('ready');
  window.addEventListener('load', function () { announce('ready'); loadTele('complete'); });
  // The document is going: what is batched goes now, or it goes with the page.
  window.addEventListener('pagehide', function () { navTele('leave'); flushTele(); });

  // The proxy serves ONE origin. A link to another origin would load directly and usually be refused
  // inside a frame, so hand it to the panel, which opens a proxy for that origin.
  function leaves(href) {
    try { var u = new URL(href, location.href); return /^https?:$/.test(u.protocol) && u.origin !== location.origin; }
    catch (e) { return false; }
  }
  document.addEventListener('click', function (e) {
    var a = e.target && e.target.closest && e.target.closest('a[href]');
    if (!a || e.defaultPrevented) return;
    if (leaves(a.href)) { e.preventDefault(); post({ event: 'navigate', url: new URL(a.href, location.href).href }); }
    else if (a.target === '_blank') { e.preventDefault(); location.href = a.href; }
  }, true);
  // A page gets no window of its own from a panel: one it opens empty, to fill it later, the panel tells the user about.
  window.open = function (url) {
    if (url && String(url) !== 'about:blank') post({ event: 'navigate', url: new URL(url, location.href).href });
    else post({ event: 'window' });
    return null;
  };
})();
