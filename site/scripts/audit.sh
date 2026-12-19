#!/usr/bin/env bash
# Lighthouse and screenshots of a built site (run `npm run build` first). Needs a Chromium: CHROME_PATH, or
# the newest Playwright one in ~/.cache/ms-playwright. Writes audit/ (gitignored): lighthouse-*.json, a
# summary, and full-page screenshots at desktop and mobile widths.
#   bash scripts/audit.sh
set -euo pipefail
cd "$(dirname "$0")/.."
chrome="${CHROME_PATH:-}"
if [ -z "$chrome" ]; then
  chrome="$(ls -d "$HOME"/.cache/ms-playwright/chromium-*/chrome-linux*/chrome 2>/dev/null | sort -V | tail -1)"
fi
[ -x "$chrome" ] || { echo "no Chromium found; set CHROME_PATH" >&2; exit 2; }
export CHROME_PATH="$chrome"
mkdir -p audit
port=4399
npx astro preview --port "$port" --host 127.0.0.1 >audit/preview.log 2>&1 &
preview=$!
trap 'kill $preview 2>/dev/null || true' EXIT
for _ in $(seq 60); do curl -fsS "http://127.0.0.1:$port/beagle-term/" >/dev/null 2>&1 && break; sleep 0.5; done

pages=("beagle-term/" "beagle-term/docs/features/checks/" "beagle-term/guide/install/")
names=("landing" "docs-checks" "guide-install")
for i in "${!pages[@]}"; do
  url="http://127.0.0.1:$port/${pages[$i]}"
  for preset in mobile desktop; do
    flags=(--quiet --output=json --output-path="audit/lighthouse-${names[$i]}-$preset.json"
      --only-categories=performance,accessibility,best-practices,seo
      --chrome-flags="--headless=new --no-sandbox --disable-gpu")
    [ "$preset" = desktop ] && flags+=(--preset=desktop)
    npx -y lighthouse@12 "$url" "${flags[@]}" || echo "lighthouse failed: $url $preset"
  done
  "$chrome" --headless=new --no-sandbox --disable-gpu --hide-scrollbars --window-size=1440,900 \
    --screenshot="audit/${names[$i]}-desktop.png" "$url" >/dev/null 2>&1 || true
  "$chrome" --headless=new --no-sandbox --disable-gpu --hide-scrollbars --window-size=390,844 \
    --screenshot="audit/${names[$i]}-mobile.png" "$url" >/dev/null 2>&1 || true
done
# Full-length landing page captures, for review.
"$chrome" --headless=new --no-sandbox --disable-gpu --hide-scrollbars --window-size=1440,3000 \
  --screenshot="audit/landing-desktop-full.png" "http://127.0.0.1:$port/beagle-term/" >/dev/null 2>&1 || true
"$chrome" --headless=new --no-sandbox --disable-gpu --hide-scrollbars --window-size=390,5200 \
  --screenshot="audit/landing-mobile-full.png" "http://127.0.0.1:$port/beagle-term/" >/dev/null 2>&1 || true

node -e '
const fs = require("fs");
for (const f of fs.readdirSync("audit").filter((f) => f.startsWith("lighthouse-") && f.endsWith(".json")).sort()) {
  const r = JSON.parse(fs.readFileSync("audit/" + f, "utf8"));
  const s = Object.fromEntries(Object.entries(r.categories).map(([k, v]) => [k, Math.round(v.score * 100)]));
  const fails = Object.values(r.audits).filter((a) => a.score !== null && a.score < 0.9 && a.scoreDisplayMode !== "informative" && a.scoreDisplayMode !== "notApplicable").map((a) => a.id);
  console.log(f.replace(/^lighthouse-|\.json$/g, ""), JSON.stringify(s), fails.length ? "below 0.9: " + fails.join(",") : "");
}' | tee audit/summary.txt
