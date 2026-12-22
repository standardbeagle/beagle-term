/*
 * Keeps a page whose start-up files did not all arrive from staying blank (docs/features/page-load.md).
 *
 * The browser gives up every request in flight when the computer's network changes (Wi-Fi moves to another access
 * point, a laptop is docked), and one missing module stops the whole page from starting. This asks again for what
 * failed, a few times, then reloads the page once, and then says so with a button. Never an endless loop.
 *
 * A file of its own, plain and first in the page: it must work when nothing else loaded, and the web host's policy
 * forbids scripts written into the page. Its model is tests/Statewalk/models/checked/page-load.kdl.
 */
(function () {
  'use strict';
  var PAUSES = [300, 1000, 3000];
  /** Reloads made without the user: one after the retries, one when the browser is online again. */
  var MAX_RELOADS = 2;
  var KEY = 'beagle.load-guard.reloads';
  var started = false;
  var stopped = false;

  function reloads() {
    // Where nothing can be kept, a reload could not be counted: make none.
    try { return Number(sessionStorage.getItem(KEY)) || 0; } catch (e) { return MAX_RELOADS; }
  }

  function reloadOnce(limit) {
    var n = reloads();
    if (n >= limit) return false;
    try { sessionStorage.setItem(KEY, String(n + 1)); } catch (e) { return false; }
    if (Number(sessionStorage.getItem(KEY)) !== n + 1) return false;
    location.reload();
    return true;
  }

  function onStarted() {
    started = true;
    if (stopped) return;
    try { sessionStorage.removeItem(KEY); } catch (e) { /* nothing was kept */ }
  }

  function say() {
    var box = document.createElement('div');
    box.setAttribute('role', 'alert');
    box.id = 'load-guard';
    box.style.cssText = 'max-width:26rem;margin:20vh auto 0;padding:0 1rem;font:16px/1.5 system-ui,sans-serif;color:CanvasText;text-align:center';
    var text = document.createElement('p');
    text.textContent = 'BeagleTerm could not load all of this page. Check the connection, then reload.';
    var button = document.createElement('button');
    button.type = 'button';
    button.textContent = 'Reload';
    button.style.cssText = 'font:inherit;min-height:44px;padding:0 1.25rem';
    button.addEventListener('click', function () {
      try { sessionStorage.removeItem(KEY); } catch (e) { /* nothing was kept */ }
      location.reload();
    });
    box.append(text, button);
    document.body.prepend(box);
  }

  function giveUp() {
    if (stopped) return;
    stopped = true;
    if (reloadOnce(1)) return;
    say();
    addEventListener('online', function () { reloadOnce(MAX_RELOADS); }, { once: true });
  }

  function isLoadFailure(error) {
    return /dynamically imported module|importing a module script failed/i.test(String(error && error.message));
  }

  function retryScript(src, attempt) {
    if (stopped) return;
    if (attempt >= PAUSES.length) { giveUp(); return; }
    setTimeout(function () {
      // Modules that did arrive are kept by the browser: this asks only for the missing ones.
      import(src).then(onStarted, function (error) {
        if (isLoadFailure(error)) { retryScript(src, attempt + 1); return; }
        // It arrived and broke while starting: not ours to repeat.
        reportError(error);
      });
    }, PAUSES[attempt]);
  }

  function retryStyles(link, attempt) {
    if (stopped) return;
    // Never take a running page away for its looks.
    if (attempt >= PAUSES.length) { if (!started) giveUp(); return; }
    setTimeout(function () {
      var again = link.cloneNode();
      again.addEventListener('error', function (event) {
        event.stopImmediatePropagation();
        retryStyles(again, attempt + 1);
      });
      again.dataset.guarded = '1';
      link.replaceWith(again);
    }, PAUSES[attempt]);
  }

  // Capture: a failed element's events do not bubble.
  addEventListener('error', function (event) {
    var el = event.target;
    if (started || !(el instanceof Element)) return;
    if (el instanceof HTMLScriptElement && el.type === 'module' && el.src) retryScript(el.src, 0);
    else if (el instanceof HTMLLinkElement && el.rel === 'stylesheet' && !el.dataset.guarded) retryStyles(el, 0);
  }, true);
  addEventListener('load', function (event) {
    var el = event.target;
    if (el instanceof HTMLScriptElement && el.type === 'module' && el.src) onStarted();
  }, true);
})();
