// A full-frame slate between beats ("the window is closed"): plain HTML in the take itself, so the
// engine's cuts and narration anchors treat it like any other footage. With `live` ({label, read}) it carries a
// line whose number `read` fetches again and again; resolves to a function that ends that.
export async function slate(page, title, sub = '', live = null) {
  await page.setContent(`<!doctype html><html><body style="margin:0;height:100vh;display:flex;
    align-items:center;justify-content:center;background:#0f1117;color:#e6e8ef;
    font-family:Inter,'Noto Sans',system-ui,sans-serif"><div style="text-align:center;max-width:900px">
    <div style="font-size:46px;font-weight:700;margin-bottom:18px">${title}</div>
    <div style="font-size:24px;color:#9aa1b2;line-height:1.5">${sub}</div>
    <div id="live" style="font-size:34px;font-weight:700;color:#ffcc33;margin-top:44px;min-height:44px;font-variant-numeric:tabular-nums"></div></div></body></html>`);
  if (!live) return async () => {};
  let on = true, failed = null;
  const loop = (async () => {
    while (on) {
      const n = await live.read();
      if (on) await page.evaluate((t) => { document.getElementById('live').textContent = t; }, `${live.label} ${n}`);
      await new Promise((r) => setTimeout(r, 150));
    }
  })().catch((e) => { failed = e; });
  return async () => { on = false; await loop; if (failed) throw failed; };
}

/**
 * A line of text over the window, by default at its top edge, to hold a number beside a live one: with `live` (a selector whose text
 * counts "[ n/total]") it goes on with "· now n", read from the screen. Resolves to a function that takes it away.
 */
export async function note(page, text, {live, left = '50%', top = '64px'} = {}) {
  await page.evaluate(({text, live, left, top}) => {
    const n = document.createElement('div');
    n.id = '__demo_note';
    Object.assign(n.style, {position: 'fixed', top, left, transform: 'translateX(-50%)', zIndex: 2147483645,
      padding: '10px 22px', borderRadius: '8px', background: '#ffcc33', color: '#14161c', pointerEvents: 'none', whiteSpace: 'nowrap',
      font: "700 26px Inter,'Noto Sans',system-ui,sans-serif", fontVariantNumeric: 'tabular-nums', boxShadow: '0 6px 24px rgba(0,0,0,.5)'});
    const write = () => {
      const seen = live ? [...document.querySelectorAll(live)].flatMap((e) => [...e.textContent.matchAll(/\[\s*(\d+)\/\d+\]/g)].map((m) => +m[1])) : [];
      n.textContent = seen.length ? `${text} · now ${Math.max(...seen)}` : text;
      if (n.isConnected) setTimeout(write, 200);
    };
    document.body.appendChild(n);
    write();
  }, {text, live, left, top});
  return () => page.evaluate(() => document.getElementById('__demo_note')?.remove());
}
