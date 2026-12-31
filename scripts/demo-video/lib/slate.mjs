// A full-frame slate between beats ("the window is closed"): plain HTML in the take itself, so the
// engine's cuts and narration anchors treat it like any other footage.
export async function slate(page, title, sub = '') {
  await page.setContent(`<!doctype html><html><body style="margin:0;height:100vh;display:flex;
    align-items:center;justify-content:center;background:#0f1117;color:#e6e8ef;
    font-family:Inter,'Noto Sans',system-ui,sans-serif"><div style="text-align:center;max-width:900px">
    <div style="font-size:46px;font-weight:700;margin-bottom:18px">${title}</div>
    <div style="font-size:24px;color:#9aa1b2;line-height:1.5">${sub}</div></div></body></html>`);
}

/** A line of text over the window's top edge for `ms`, to hold a number beside the live one ("Window gone at step 83"). */
export async function note(page, text, ms = 4000) {
  await page.evaluate(({text, ms}) => {
    const n = document.createElement('div');
    n.textContent = text;
    Object.assign(n.style, {position: 'fixed', top: '64px', left: '50%', transform: 'translateX(-50%)', zIndex: 2147483645,
      padding: '10px 22px', borderRadius: '8px', background: '#ffcc33', color: '#14161c', pointerEvents: 'none',
      font: "700 24px Inter,'Noto Sans',system-ui,sans-serif", boxShadow: '0 6px 24px rgba(0,0,0,.5)'});
    document.body.appendChild(n);
    setTimeout(() => n.remove(), ms);
  }, {text, ms});
}
