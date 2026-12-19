// A full-frame slate between beats ("the window is closed"): plain HTML in the take itself, so the
// engine's cuts and narration anchors treat it like any other footage.
export async function slate(page, title, sub = '') {
  await page.setContent(`<!doctype html><html><body style="margin:0;height:100vh;display:flex;
    align-items:center;justify-content:center;background:#0f1117;color:#e6e8ef;
    font-family:Inter,'Noto Sans',system-ui,sans-serif"><div style="text-align:center;max-width:900px">
    <div style="font-size:46px;font-weight:700;margin-bottom:18px">${title}</div>
    <div style="font-size:24px;color:#9aa1b2;line-height:1.5">${sub}</div></div></body></html>`);
}
