#!/usr/bin/env bash
# usage: run-sol.sh <round> <persona>
cd /c/Users/dev/work/beagle-term
round="$1"; persona="$2"
case "$persona" in
  ux) lens="PERSPECTIVE: senior UX designer — information architecture, task flows (triage what needs me, find/switch a session, navigate by project, recover a lost host), discoverability, learnability, keyboard and screen-reader accessibility, empty/error/overflow states, cognitive load, consistency with the rest of the app.";;
  developer) lens="PERSPECTIVE: senior frontend developer on this codebase — implementability with the existing Svelte 5 rune stores and the repo rules (.claude/rules: god-objects, single-source-of-truth, no-dom-state, flush-sync, svelte-component-patterns, test-multi-desktop), data actually available vs claimed (verify in source), reactivity/performance with many desktops and processes, testability, backend changes, risk to existing Playwright E2E selectors, phasing.";;
  appearance) lens="PERSPECTIVE: senior visual/appearance designer — visual hierarchy, typography, colour and contrast in light and dark, spacing and density, iconography, motion, polish and 'pizzazz' without gimmicks, fit with the app's existing visual language. Look closely at the PNG renders and the mockup HTML/CSS.";;
  *) echo "bad persona"; exit 2;;
esac
out="test-results/sidebar-design/reviews/r${round}-sol-${persona}.md"
P="$(cat test-results/sidebar-design/review-prompt.txt)"
timeout 1500 opencode run -m openai/gpt-6.1-sol-fast --agent plan "$P

$lens" < /dev/null > "$out" 2>&1
echo "exit=$?" >> "$out"
