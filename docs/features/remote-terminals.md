# Terminals over PowerShell remoting: what happens on the other computer

For administrators. The window does not offer these terminals yet; this describes the part that will carry them.

A terminal over WinRM runs in a PowerShell remoting session of the user who signed in, with that user's rights. BeagleTerm installs
nothing there: no service, no scheduled task, no program. Closing the last terminal ends the session and every program in it.

## The helper

PowerShell remoting carries objects, not keystrokes, so the session needs a small helper that starts a Windows pseudoconsole. BeagleTerm
sends it as C# source, and PowerShell compiles it with `Add-Type`:

| On the other computer | What is used | Files |
| --- | --- | --- |
| PowerShell 7 with its remoting endpoint `PowerShell.7` | taken first | none expected: it compiles in memory |
| Only Windows PowerShell 5.1 | after the user has said yes for that computer | for a moment, see below |

Windows PowerShell 5.1 runs Windows' own compiler (`csc.exe`), which works with files, a DLL among them. They are in one folder in the
temp folder of the signed-in user, `BeagleTerm-remote-terminal-<process id>-<number>`, and are removed as soon as the helper is
compiled. If the session crashes in that moment, the next connection of the same user removes them. BeagleTerm removes only files with
the compiler's own kinds of names in folders with that name, and leaves a folder that holds anything else.

A security program may report `wsmprovhost.exe` starting `csc.exe`. That is this step.

## When a rule forbids it

BeagleTerm shows the reason, opens no terminal and tries no other way. Ordinary commands go on working. This is the case for:

- an endpoint that runs only listed commands (JEA);
- PowerShell in ConstrainedLanguage mode, for example under AppLocker or App Control for Business;
- a rule for libraries, or virus protection, that stops the helper.

To have terminals run in PowerShell 7, run `Enable-PSRemoting` in PowerShell 7 on that computer, as an administrator.
