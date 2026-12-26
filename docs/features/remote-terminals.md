# Terminals over PowerShell remoting: what happens on the other computer

For administrators, and for users who want to know what a remote terminal does.

In a PowerShell remoting tab, a program that needs a terminal opens in one on the other computer: type `vim notes.txt`, or start any
program with `/x`. A line with a variable, a pipeline or a redirection runs in the session, which has no terminal. A connection
over SSH has none either: use an SSH tab there.

A terminal over WinRM runs in a PowerShell remoting session of the user who signed in, with that user's rights. BeagleTerm installs
nothing there: no service, no scheduled task, no program. Closing a terminal ends its program. The session ends when it has had no
terminal and no BeagleTerm session server for a minute.

When the other computer does not answer, the terminal says so and since when, and BeagleTerm keeps trying. A break of up to a minute
is bridged; after a longer one the terminal may be lost. It then says why, and how much output did not arrive.

If BeagleTerm is killed or uninstalled, or the user's own computer restarts, nothing tells the other computer. Programs in open
terminals then run on there until the session's idle limit, for which BeagleTerm asks 24 hours; a lower limit set there applies.

A sign-in that is refused, for example after a password change, is not tried again until the user connects again.
A password given while the present one still works is kept aside, and used once the present one is refused.

Nothing of the user's own computer goes along with a program that is started: no environment variables, secrets or folder. It gets
the environment of the session there.

## The helper

PowerShell remoting carries objects, not keystrokes, so the session needs a small helper that starts a Windows pseudoconsole. BeagleTerm
sends it as C# source, and PowerShell compiles it with `Add-Type`:

| On the other computer | What is used | Files |
| --- | --- | --- |
| PowerShell 7 with its remoting endpoint `PowerShell.7` | taken first | none expected: it compiles in memory |
| Only Windows PowerShell 5.1 | after the user has said yes for that computer | for a moment, see below |

Windows PowerShell 5.1 runs Windows' own compiler (`csc.exe`), which works with files, a DLL among them. They are in one folder in the
temp folder of the signed-in user, `BeagleTerm-remote-terminal-<process id>-<number>`, and are removed as soon as the helper is
compiled. If the session crashes in that moment, the next connection of the same user removes them. BeagleTerm clears only
folders with that name that hold nothing but files with the compiler's own kinds of names, and leaves any other as it is.

A security program may report `wsmprovhost.exe` starting `csc.exe`. That is this step.

BeagleTerm asks before it does this, with **Allow and start** under the question. The yes is kept for that computer, in
`remote-terminals.json` in BeagleTerm's state folder on the user's own computer; delete the file to be asked again. A name with a
port of its own (`localhost:15985`) counts as a computer of its own.

## When a rule forbids it

BeagleTerm shows the reason, opens no terminal and tries no other way. Ordinary commands go on working. This is the case for:

- an endpoint that runs only listed commands (JEA);
- PowerShell in ConstrainedLanguage mode, for example under AppLocker or App Control for Business;
- a rule for libraries, or virus protection, that stops the helper.

To have terminals run in PowerShell 7, run `Enable-PSRemoting` in PowerShell 7 on that computer, as an administrator.
