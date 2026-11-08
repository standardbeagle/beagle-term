/*
 * BeagleTerm browser-panel bridge. The panel's reverse proxy injects this into every HTML page it
 * serves. It lets the BeagleTerm window (the parent frame) and, through it, an agent read and drive
 * the page: snapshot, click, type, evaluate, console and network capture.
 *
 * Protocol (window.postMessage, every message carries __bt: 1):
 *   parent -> page   { id, cmd, args }
 *   page   -> parent { id, ok: true, result } | { id, ok: false, error }     (the reply)
 *   page   -> parent { event: 'ready' | 'url' | 'navigate', ... }            (unsolicited)
 * The page only accepts commands whose source is its parent frame.
 */
(function () {
  'use strict';
  if (window.__beagleBridge || window.parent === window) return;
  window.__beagleBridge = true;

  var parentWin = window.parent;
  function post(msg) {
    msg.__bt = 1;
    try { parentWin.postMessage(msg, '*'); } catch (e) { /* parent gone */ }
  }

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
      try { pushLog(level, Array.prototype.map.call(arguments, fmt).join(' ')); } catch (e) { /* never break the page */ }
      return orig.apply(this, arguments);
    };
  });
  window.addEventListener('error', function (e) {
    pushLog('error', e.message + (e.filename ? ' (' + e.filename + ':' + e.lineno + ')' : ''));
  });
  window.addEventListener('unhandledrejection', function (e) {
    pushLog('error', 'Unhandled rejection: ' + fmt(e.reason));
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
      return origFetch.apply(this, arguments).then(function (res) {
        rec.status = res.status; rec.ms = Date.now() - rec.t; return res;
      }, function (err) {
        rec.status = 0; rec.error = String(err); rec.ms = Date.now() - rec.t; throw err;
      });
    };
  }
  if (window.XMLHttpRequest) {
    var origOpen = XMLHttpRequest.prototype.open;
    var origSend = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function (method, url) {
      this.__btRec = { kind: 'xhr', method: String(method).toUpperCase(), url: String(url), t: 0, status: null };
      return origOpen.apply(this, arguments);
    };
    XMLHttpRequest.prototype.send = function () {
      var rec = this.__btRec;
      if (rec) {
        rec.t = Date.now(); pushReq(rec);
        this.addEventListener('loadend', function () { rec.status = this.status; rec.ms = Date.now() - rec.t; });
      }
      return origSend.apply(this, arguments);
    };
  }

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
    back: function () { setTimeout(function () { history.back(); }, 0); return { ok: true }; },
    forward: function () { setTimeout(function () { history.forward(); }, 0); return { ok: true }; },
    reload: function () { setTimeout(function () { location.reload(); }, 0); return { ok: true }; }
  };

  window.addEventListener('message', function (e) {
    var m = e.data;
    if (e.source !== parentWin || !m || m.__bt !== 1 || m.id === undefined || !m.cmd) return;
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

  // ---- keeping the panel's address bar honest and leaving the proxied origin ------------------
  function announce(event) { post({ event: event, url: location.href, title: document.title }); }
  ['pushState', 'replaceState'].forEach(function (name) {
    var orig = history[name];
    history[name] = function () { var r = orig.apply(this, arguments); announce('url'); return r; };
  });
  window.addEventListener('popstate', function () { announce('url'); });
  window.addEventListener('hashchange', function () { announce('url'); });
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', function () { announce('ready'); });
  else announce('ready');
  window.addEventListener('load', function () { announce('ready'); });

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
  var origOpenWin = window.open;
  window.open = function (url) {
    if (url) { post({ event: 'navigate', url: new URL(url, location.href).href }); return null; }
    return origOpenWin.apply(this, arguments);
  };
})();
