# Tmux 之架

BeagleTerm 效 tmux。諸會話之態皆居會話伺。不居 GUI。

## 律

- 會話伺為真源。藏：PTY 會話、AI 談、桌布局、執行史、命令史。
- GUI 乃薄客。附離之器。GUI 死。VPN 斷。伺上不失。
- 遠程 `/commands` — 必用遠源。於 WSL workspace 呼 `/claude`。Claude CLI 跑於 WSL 主。非 Windows GUI 機。
- 每連接各有其態。然跨重連而存。
- 管道（session bridge）即態之藏。
- 加新特性時先問：此態須越 GUI 重啟而存否。是則居伺。否則居 GUI。

## 遷狀

- 成：PTY 會話居伺。附離之。
- 進：LocalSessionBridge — 使本地用同橋。
- 阻：AI 談、桌布局、執行史（候 LocalSessionBridge）。
