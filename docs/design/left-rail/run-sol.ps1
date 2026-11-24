param([Parameter(Mandatory)][string]$Round, [Parameter(Mandatory)][string[]]$Personas)
$ErrorActionPreference = 'Stop'
Set-Location 'C:\Users\dev\work\beagle-term'
$lenses = @{
  ux = "PERSPECTIVE: senior UX designer - information architecture, task flows (triage what needs me, find/switch a session, navigate by project, recover a lost host), discoverability, learnability, keyboard and screen-reader accessibility, empty/error/overflow states, cognitive load, consistency with the rest of the app."
  developer = "PERSPECTIVE: senior frontend developer on this codebase - implementability with the existing Svelte 5 rune stores and the repo rules (.claude/rules: god-objects, single-source-of-truth, no-dom-state, flush-sync, svelte-component-patterns, test-multi-desktop), data actually available vs claimed (verify in source), reactivity/performance with many desktops and processes, testability, backend changes, risk to existing Playwright E2E selectors, phasing."
  appearance = "PERSPECTIVE: senior visual/appearance designer - visual hierarchy, typography, colour and contrast in light and dark, spacing and density, iconography, motion, polish and 'pizzazz' without gimmicks, fit with the app's existing visual language. Look closely at the PNG renders and the mockup HTML/CSS."
}
$base = Get-Content -Raw 'test-results\sidebar-design\review-prompt.txt'
foreach ($p in $Personas) {
  $out = "test-results\sidebar-design\reviews\r$Round-sol-$p.md"
  $prompt = $base + "`n`n" + $lenses[$p]
  $promptFile = "test-results\sidebar-design\.prompt-$p.txt"
  Set-Content -Path $promptFile -Value $prompt -Encoding utf8
  $text = & opencode run -m openai/gpt-6.1-sol-fast --agent plan "$(Get-Content -Raw $promptFile)" 2>&1 | Out-String
  Set-Content -Path $out -Value $text -Encoding utf8
  "$p -> $out : $((Get-Item $out).Length) bytes, exit $LASTEXITCODE, $(($text -split "`n" | Select-String -Pattern '^SCORE' | Select-Object -First 1))"
}
