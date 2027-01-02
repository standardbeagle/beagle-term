---
title: BeagleTerm on a computer managed by your company
description: Which publishers to allow in AppLocker for BeagleTerm and how script rules affect PowerShell.
---

In v1.2.0-beta.4, all Windows files made by Standard Beagle, including `BeagleTerm.exe` and `Setup.exe`, are unsigned. AppLocker rules that allow programs by publisher block the current release.

The rules below work only for a signed release. When one is available, use the publisher name shown on the **Digital Signatures** tab of `BeagleTerm.exe`.

## What to allow

Allow every publisher whose files are in the BeagleTerm folder, whether or not you use rules for libraries (DLL rules).

Microsoft Corporation signed the .NET files now included in the BeagleTerm folder. The digital signatures on files in the v1.2.0-beta.4 package identify these publishers:

```
O=MICROSOFT CORPORATION, L=REDMOND, S=WASHINGTON, C=US
O=HUMANIZER (.NET FOUNDATION), L=REDMOND, S=WA, C=US
O=JSON.NET (.NET FOUNDATION), L=REDMOND, S=WASHINGTON, C=US
O=LEGION OF THE BOUNCY CASTLE INC., S=VICTORIA, C=AU
O=REACTIVE EXTENSIONS FOR .NET (.NET FOUNDATION), L=REDMOND, S=WASHINGTON, C=US
```

Files whose certificate says ".NET" need no separate rule. AppLocker lists them under Microsoft Corporation.

Allow Microsoft's WebView2 Runtime, which draws BeagleTerm's window. In an earlier test of 1.2.0-beta.2, Windows blocked `msedgewebview2.exe` because it was installed for one user outside Program Files and only BeagleTerm's publisher was allowed.

The publisher list can change between versions. To list the publishers for an installed version, run this in PowerShell:

```powershell
(Get-AppLockerFileInformation -Directory "$env:LOCALAPPDATA\BeagleTerm\current" -Recurse -FileType Exe, Dll).Publisher.PublisherName | Sort-Object -Unique
```

## Install paths

BeagleTerm installs for one user into `%LOCALAPPDATA%\BeagleTerm` without administrator rights. It also runs copies of its own files from `%LOCALAPPDATA%\beagle-term\programs`. In the test, those copies kept their signatures.

## Test results

In December 2026, we tested a build from the development version after 1.2.0-beta.2 in a Windows Server 2025 virtual machine. A test certificate stood in for Standard Beagle. .NET 10 was already installed and was not yet inside the package. Path rules allowed the Windows and Program Files folders. v1.2.0-beta.4 itself has not been tested under AppLocker.

| Rules covered | Publishers allowed | Result |
|---|---|---|
| Programs and scripts, not libraries | Test publisher only | The session server started. A PowerShell session opened in limited mode. Terminals did not open because Windows blocked `OpenConsole.exe`, signed by Microsoft. |
| Programs, scripts and libraries | Test publisher only | The session server did not start. The first blocked library was `Microsoft.Data.Sqlite.dll`. |
| Programs, scripts and libraries | Test publisher, the five publishers above, and Docker.DotNet (no longer in v1.2.0-beta.4) | The session server started. A PowerShell session opened in limited mode. A terminal opened and ran commands. Windows blocked no BeagleTerm file. |

## PowerShell under script rules

PowerShell sessions follow the computer's script policy. With script rules on, PowerShell runs in limited mode (Constrained Language Mode) in BeagleTerm as in `pwsh`.

Programs and ordinary commands work. .NET method calls, `Add-Type`, BeagleTerm's bash commands and its own PowerShell functions do not. The session reports these limits.

## Where to find blocked files

In Event Viewer, open **Applications and Services Logs > Microsoft > Windows > AppLocker**. In the tests, Windows recorded blocked programs and libraries as event 8004 and blocked scripts as event 8007.

## Not tested yet

- Whether BeagleTerm's window opens under these rules
- Rules for programs and scripts without DLL rules, with all publishers allowed
- App Control for Business (WDAC)
- A release signed by Standard Beagle
- v1.2.0-beta.4 itself
