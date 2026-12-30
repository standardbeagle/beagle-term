---
name: add-e2e-test
description: Write a new Playwright E2E test. Use when adding E2E tests, testing new features end-to-end, or understanding the E2E test patterns.
paths:
  - "tests/playwright/**"
---

# 書 E2E 試

E2E 試用 Playwright。居 `tests/playwright/tests/`。驗全棧 — 前後同跑。

## 模板

立 `tests/playwright/tests/my-feature.spec.ts`：

```typescript
import { test, expect } from '@playwright/test';
import {
  runCommand,
  textarea,
  addDesktop,
  switchTo,
  closeAllSessions,
} from '../fixtures';

test.beforeEach(async ({ page }) => {
  await closeAllSessions();
  await page.goto('/');
  // Wait for app to be ready
  await expect(page.locator('.command-input')).toBeVisible({ timeout: 10_000 });
});

test('my feature works', async ({ page }) => {
  await runCommand(page, 'my-command');
  // Assert on output
  await expect(page.locator('.execution-block').last()).toContainText('expected output');
});
```

## 要式

### 執命

```typescript
// Rich mode (PowerShell commands that produce .execution-block elements)
await runCommand(page, 'Get-Process | Select-Object -First 3');

// PTY mode (native commands — NO .execution-block created)
// Must interact with xterm terminal directly
await textarea(page).fill('wsl ls');
await textarea(page).press('Enter');
// Wait for PTY content using innerText (not textContent — includes CSS)
await expect(page.locator('.xterm')).toContainText('expected', { timeout: 15_000 });
```

### 多桌試（會話特性之必）

```typescript
test('output is isolated per desktop', async ({ page }) => {
  // Desktop 0 is already active
  await runCommand(page, 'Write-Output "desktop-0-marker"');

  // Create desktop 1
  await addDesktop(page, 'local');
  await runCommand(page, 'Write-Output "desktop-1-marker"');

  // Switch back to desktop 0
  await switchTo(page, 0);

  // Verify isolation
  const terminal = page.locator('.terminal-output');
  await expect(terminal).toContainText('desktop-0-marker');
  await expect(terminal).not.toContainText('desktop-1-marker');
});
```

### PTY 終端之交

```typescript
// Wait for shell prompt before typing
await expect(page.locator('.xterm')).toContainText('$', { timeout: 15_000 });

// Type into PTY (don't use runCommand — PTY doesn't create .execution-block)
await textarea(page).fill('echo hello');
await textarea(page).press('Enter');

// Use toContainText (innerText), NOT textContent (includes xterm CSS)
await expect(page.locator('.xterm')).toContainText('hello');

// Tab completion: use core cmdlets (Get-Lo → Get-Location), NOT Get-Com (triggers slow module scan)
```

### Docker PTY 試

```typescript
// docker.exe is NOT on Windows PATH — use wsl docker
await textarea(page).fill('wsl docker exec -it container-name bash');
await textarea(page).press('Enter');
await expect(page.locator('.xterm')).toContainText('$', { timeout: 15_000 });

// Each Docker PTY test should use its own browser context
// the shell's end is not reported for Docker+ConPTY
```

## 選擇器之典

| 元 | 正 | 誤 |
|---------|-----------------|----------------|
| 右欄（dock，含背景） | `aside.dock-sidebar` | `aside.sidebar`（已除）|
| 執行塊 | `.execution-block` | `.execution` |
| 新頁鈕 | `.tab-new` | — |
| 命令入 | `.command-input textarea` | — |
| PTY 終端 | `.xterm` | — |

## 常陷

- **後端重啟** — 試七十餘則 PS runspace 枯。
- **closeAllSessions()** — 用 `ws://127.0.0.1:5174`（IPv4 明。非 localhost）。
- **PTY textContent()** — 含 xterm CSS。恒用 `toContainText()`（innerText）。
- **候提示** — PTY 輸前。避與初始化競。
- **補全中 Ctrl+C** — 候 2000ms 再輸 `exit`。
- **Claude 仿** — 設 `BEAGLE_CLAUDE_PATH` 於後端。AI 試定也。

## SSH 治具試

SSH Docker 須跑（`tests/playwright/fixtures/ssh/setup.sh`）。
埠：2222（RSA）、2223（密碼）、2224（多認）、2225（無伺）、2226（ED25519）、2227（ECDSA）、2228（passphrase）。
